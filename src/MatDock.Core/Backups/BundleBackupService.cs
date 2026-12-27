using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using MatDock.Core.Containers;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Stacks;
using MatDock.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatDock.Core.Backups;

/// <summary>Outcome of a stack bundle backup: success, a summary and the id of its <see cref="StackBackup"/> record
/// (null when the request was rejected before a record existed).</summary>
public sealed record StackBackupResult(bool Ok, string Message, long? BackupId)
{
    /// <summary>What was stopped for the backup and does not run again yet, or null: to be said even when the backup is good.</summary>
    public string? AppDown { get; init; }
}

/// <summary>A full stack/app backup manifest (stored as a .mdbundle.json file next to its volume archives).</summary>
public sealed class BundleManifest
{
    public string Kind { get; set; } = "stack";
    public string Name { get; set; } = string.Empty;
    public long SourceEnvironmentId { get; set; }
    public string SourceEnvironmentName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    /// <summary>"managed" (real stored compose) or "generated" (best-effort reconstruction from running containers).</summary>
    public string ComposeSource { get; set; } = "generated";
    public string Compose { get; set; } = string.Empty;

    /// <summary>The <c>.env</c> of a managed inline stack ("" = it had none); null when unknown (generated compose,
    /// Git stack, or a bundle from an older MatDock) — a restore then keeps the stack's current <c>.env</c>.</summary>
    public string? EnvContent { get; set; }

    /// <summary>The image overrides of a managed inline stack as JSON ("" = none); null when unknown (generated compose, Git stack, or a bundle from an
    /// older MatDock) - a restore then keeps what the stack has now.</summary>
    public string? ImageOverrides { get; set; }

    /// <summary>The secret variables of the managed stack (JSON, encrypted like the <c>.env</c>); null when it had none or the bundle is older.</summary>
    public string? Secrets { get; set; }

    /// <summary>Owner of the managed stack (e.g. <c>mattiverse</c>), restored with a re-created stack.</summary>
    public string? ManagedBy { get; set; }

    public List<BundleService> Services { get; set; } = new();
    public List<BundleVolume> Volumes { get; set; } = new();

    /// <summary>Volumes of the stack that could not be backed up (the backup counts as failed); null when all are there.</summary>
    public List<string>? Missing { get; set; }
}

public sealed class BundleService
{
    public string Service { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string ContainerName { get; set; } = string.Empty;
}

public sealed class BundleVolume
{
    public string Name { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public long SizeBytes { get; set; }

    /// <summary>SHA-256 of the archive, checked before a restore; null in a bundle of an older MatDock.</summary>
    public string? Sha256 { get; set; }
}

/// <summary>
/// Full backups of a whole stack/app: its volumes (as tar archives), the compose definition, its <c>.env</c> and the
/// image references (images are pulled again on restore — <c>docker compose up</c> handles that). Every bundle is
/// recorded as a <see cref="StackBackup"/>. A restore re-creates the volumes, then recreates the stack from the
/// compose and deploys it.
/// </summary>
public sealed class BundleBackupService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    /// <summary>A bundle still marked Running after this long was interrupted (e.g. by a restart) and may be deleted.</summary>
    private static readonly TimeSpan StaleRunning = TimeSpan.FromHours(6);

    private readonly MatDockDbContext _db;
    private readonly ContainerService _containerService;
    private readonly StackService _stackService;
    private readonly VolumeBackupService _volumeBackupService;
    private readonly IBackupStorageFactory _storageFactory;
    private readonly ILogger<BundleBackupService> _logger;
    private readonly BackupJournal _journal;
    private readonly Security.StackSecretsInterceptor? _secrets;

    public BundleBackupService(
        MatDockDbContext db,
        ContainerService containerService,
        StackService stackService,
        VolumeBackupService volumeBackupService,
        IBackupStorageFactory storageFactory,
        BackupJournal journal,
        ILogger<BundleBackupService> logger,
        Security.StackSecretsInterceptor? secrets = null)
    {
        _secrets = secrets;
        _journal = journal;
        _db = db;
        _containerService = containerService;
        _stackService = stackService;
        _volumeBackupService = volumeBackupService;
        _storageFactory = storageFactory;
        _logger = logger;
    }

    /// <summary>Backs up a whole stack (all its containers' volumes + compose + image refs) to a target.</summary>
    public async Task<(bool Ok, string Message)> BackupStackAsync(DockerEnvironment env, string projectName, BackupTarget? target, bool stopContainers, CancellationToken ct = default)
    {
        var result = await CreateBundleAsync(env, projectName, target, stopContainers, ct: ct);
        return (result.Ok, result.Message);
    }

    /// <summary>
    /// Backs up a whole stack and records it as a <see cref="StackBackup"/> (status Running while it runs, then
    /// Succeeded or Failed). <paramref name="scheduledTaskId"/> links a scheduled bundle to its task for retention.
    /// </summary>
    public async Task<StackBackupResult> CreateBundleAsync(DockerEnvironment env, string projectName, BackupTarget? target, bool stopContainers,
        StackBackupKind kind = StackBackupKind.Manual, string? note = null, long? scheduledTaskId = null, CancellationToken ct = default)
    {
        if (!ContainerCommands.IsValidId(projectName))
        {
            return new StackBackupResult(false, "Invalid stack/project name.", null);
        }

        var record = new StackBackup
        {
            EnvironmentId = env.Id,
            EnvironmentName = env.Name,
            StackName = projectName,
            Kind = kind,
            Status = StackBackupStatus.Running,
            BackupTargetId = target?.Id,
            BackupTargetName = target?.Name ?? "Local",
            Note = string.IsNullOrWhiteSpace(note) ? null : Truncate(note.Trim(), 500),
            ScheduledTaskId = scheduledTaskId,
        };
        _db.StackBackups.Add(record);
        await _db.SaveChangesAsync(ct);

        bool ok;
        string message;
        string? appDown = null;
        try
        {
            (ok, message, appDown) = await RunBundleAsync(record, env, projectName, target, stopContainers, ct);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Bundle backup of {Project} failed.", projectName);
            (ok, message) = (false, $"Error: {ex.Message}");
        }

        record.Status = ok ? StackBackupStatus.Succeeded : StackBackupStatus.Failed;
        record.Message = Truncate(message, 1000);
        BackupLog.Add(record, ok ? "Done." : $"Failed: {message}");
        try
        {
            // Persist the outcome even when the caller was cancelled meanwhile.
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Saving the outcome of bundle {Id} failed.", record.Id);
        }

        return new StackBackupResult(ok, message, record.Id) { AppDown = appDown };
    }

    /// <summary>A line for the course of the backup, saved at once so that a running one can be watched. Never throws.</summary>
    private async Task LogAsync(StackBackup record, string text)
    {
        BackupLog.Add(record, text);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "The course of bundle {Id} could not be saved.", record.Id);
        }
    }

    private async Task<(bool Ok, string Message, string? AppDown)> RunBundleAsync(StackBackup record, DockerEnvironment env, string projectName, BackupTarget? target, bool stopContainers, CancellationToken ct)
    {
        var containers = await _containerService.ListByProjectAsync(env, projectName, ct);
        if (containers.Count == 0)
        {
            return (false, "No containers found for this stack.", null);
        }

        var services = new List<BundleService>();
        var serviceVolumes = new List<(string Service, string Volume, string Dest)>();
        var volumeSet = new List<string>();
        foreach (var c in containers)
        {
            var svc = string.IsNullOrEmpty(c.Service) ? c.Name : c.Service;
            services.Add(new BundleService { Service = svc, Image = c.Image, ContainerName = c.Name });

            var mounts = await _containerService.GetMountsAsync(env, c.Id, ct);
            foreach (var m in mounts.Where(m => m.IsVolume && !string.IsNullOrEmpty(m.Name)))
            {
                serviceVolumes.Add((svc, m.Name!, m.Destination));
                if (!volumeSet.Contains(m.Name!))
                {
                    volumeSet.Add(m.Name!);
                }
            }
        }

        if (await _journal.BusyAsync(env.Id, volumeSet, ct) is { } busy)
        {
            return (false, busy, null);
        }

        // Before anything is stopped or read: a target that does not answer costs the app nothing.
        if (await _volumeBackupService.TargetProblemAsync(target, ct) is { } unreachable)
        {
            return (false, $"{unreachable} Nothing was backed up.", null);
        }

        // Prefer the real stored compose (and .env) of a managed inline stack; otherwise reconstruct a best-effort one.
        var stack = (await _stackService.GetAllAsync(ct)).FirstOrDefault(s =>
            s.EnvironmentId == env.Id && string.Equals(s.Name, projectName, StringComparison.OrdinalIgnoreCase));
        var managed = stack is { IsGitBacked: false } && !string.IsNullOrWhiteSpace(stack.ComposeYaml) ? stack : null;

        string compose;
        string composeSource;
        if (managed is not null)
        {
            compose = managed.ComposeYaml;
            composeSource = "managed";
        }
        else
        {
            compose = GenerateCompose(services, serviceVolumes, containers);
            composeSource = "generated";
        }

        var ts = DateTime.UtcNow;
        var volumes = new List<BundleVolume>();
        int ok = 0;
        var missing = new List<string>();
        var again = new List<string>();
        var skipped = new List<string>();
        var warnings = new List<string>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        string? appDown = null;

        // The app as a whole and once, not volume by volume: its database and its files are of the same moment.
        var pause = stopContainers ? await _volumeBackupService.PauseAsync(env, projectName, volumeSet, ct) : null;
        record.Consistent = stopContainers && (pause is null || pause.Complete);
        try
        {
            if (pause is { Names.Count: > 0 })
            {
                pause.LimitTo(_volumeBackupService.StopLimit);
                await LogAsync(record, $"Stopped {string.Join(", ", pause.Names)} ({BackupLog.Span(DateTime.UtcNow - pause.StoppedUtc)}).");
            }

            if (pause?.Problem is { } problem)
            {
                warnings.Add($"{problem}: the data may not be of one moment.");
                await LogAsync(record, warnings[^1]);
            }

            foreach (var vol in volumeSet)
            {
                ct.ThrowIfCancellationRequested();
                await LogAsync(record, $"{vol}: started.");
                if (await TakeAsync(vol))
                {
                    again.Add(vol);
                }
            }

            // Once more for those that broke on the way: a NAS that had a bad minute costs the night's backup nothing.
            if (again.Count > 0)
            {
                if (await _volumeBackupService.TargetProblemAsync(target, ct) is { } gone)
                {
                    await LogAsync(record, $"{gone} No second try.");
                }
                else
                {
                    foreach (var vol in again)
                    {
                        ct.ThrowIfCancellationRequested();
                        await LogAsync(record, $"{vol}: tried once more.");
                        await TakeAsync(vol);
                    }
                }
            }
        }
        finally
        {
            if (pause is not null)
            {
                appDown = await pause.StartAsync();
                if (VolumeBackupService.EndedEarly(pause) is { } early)
                {
                    record.Consistent = false;
                    warnings.Add(early);
                    await LogAsync(record, early);
                }
                else if (appDown is null && pause.Names.Count > 0)
                {
                    await LogAsync(record, $"Started the app again after {BackupLog.Span(DateTime.UtcNow - pause.StoppedUtc)}.");
                }

                if (appDown is not null)
                {
                    warnings.Add(appDown);
                    await LogAsync(record, appDown);
                }
            }
        }

        var warning = warnings.Count == 0 ? string.Empty : " ⚠ " + string.Join(" ", warnings);
        missing.AddRange(volumeSet.Where(errors.ContainsKey));
        var why = string.Join(" ", missing.GroupBy(v => errors[v]).Select(g => $"{string.Join(", ", g)}: {g.Key}"));
        record.VolumeCount = ok;
        record.SizeBytes = volumes.Sum(v => v.SizeBytes);
        if (ok == 0 && missing.Count > 0)
        {
            return (false, $"Nothing was backed up. {why}{warning}", appDown);
        }

        var manifest = new BundleManifest
        {
            Kind = "stack",
            Name = projectName,
            SourceEnvironmentId = env.Id,
            SourceEnvironmentName = env.Name,
            CreatedUtc = ts,
            ComposeSource = composeSource,
            Compose = compose,
            // Encrypted like in the database: a bundle at an SMB share or on a disk must not carry passwords in plain text.
            EnvContent = managed is null ? null : (_secrets is null ? managed.EnvContent : _secrets.Protect(managed.EnvContent)) ?? string.Empty,
            ImageOverrides = managed is null ? null : managed.ImageOverridesJson ?? string.Empty,
            Secrets = string.IsNullOrEmpty(stack?.SecretsJson) ? null : (_secrets is null ? stack.SecretsJson : _secrets.Protect(stack.SecretsJson)),
            ManagedBy = stack?.ManagedBy,
            Services = services,
            Volumes = volumes,
            Missing = missing.Count == 0 ? null : missing
        };

        var manifestName = $"{projectName}_{ts:yyyyMMddHHmmss}{BackupTargetService.BundleExtension}";
        long manifestBytes;
        try
        {
            var storage = _storageFactory.Create(target);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
            await using var dst = await storage.OpenWriteAsync(manifestName, ct);
            await dst.WriteAsync(bytes, ct);
            manifestBytes = bytes.Length;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Bundle manifest write for {Project} failed.", projectName);
            return (false, $"The backup is not complete: {ok} volume(s) were written, then the target '{target?.Name ?? "Local"}' failed: {ex.Message}{warning}", appDown);
        }

        record.ManifestFileName = manifestName;
        record.SizeBytes += manifestBytes;

        var envNote = manifest.EnvContent is { Length: > 0 } ? " + .env" : string.Empty;
        var skipNote = skipped.Count > 0 ? $" Left out (data on a share or host folder): {string.Join(", ", skipped)}." : string.Empty;
        if (missing.Count > 0)
        {
            return (false, $"{ok} of {ok + missing.Count} volume(s) backed up, missing: {string.Join(", ", missing)}. {why}{warning}", appDown);
        }

        var summary = $"Bundle '{manifestName}': {ok}/{ok} volume(s), compose ({composeSource}){envNote}, {services.Count} service(s).{skipNote}{warning}";
        return (true, summary, appDown);

        // One volume; true when it broke on the way and is worth another try.
        async Task<bool> TakeAsync(string volume)
        {
            var from = DateTime.UtcNow;
            var res = await _volumeBackupService.BackupAsync(env, volume, target, scheduleId: null, ct: ct, stopContainers: false,
                stackBackupId: record.Id, skipDataElsewhere: true);
            errors.Remove(volume);
            if (res.Skipped)
            {
                skipped.Add(volume);
                await LogAsync(record, res.Message);
            }
            else if (res.Success)
            {
                volumes.Add(new BundleVolume { Name = volume, File = res.FileName ?? string.Empty, SizeBytes = res.BytesTransferred, Sha256 = res.Sha256 });
                ok++;
                await LogAsync(record, $"{volume}: {VolumeMigrationResult.FormatBytes(res.BytesTransferred)} in {BackupLog.Span(DateTime.UtcNow - from)}.");
            }
            else
            {
                errors[volume] = res.Message;
                await LogAsync(record, $"{volume}: failed after {BackupLog.Span(DateTime.UtcNow - from)}. {res.Message}");
            }

            return !res.Skipped && !res.Success && res.Broken;
        }
    }

    /// <summary>What a bundle at a target says about itself, or why it cannot be read.</summary>
    public async Task<(BundleManifest? Manifest, string? Error)> ReadManifestAsync(BackupTarget? target, string manifestFileName, CancellationToken ct = default)
    {
        try
        {
            await using var src = await _storageFactory.Create(target).OpenReadAsync(Path.GetFileName(manifestFileName), ct);
            return await JsonSerializer.DeserializeAsync<BundleManifest>(src, Json, ct) is { } manifest ? (manifest, null) : (null, "Invalid bundle manifest.");
        }
        catch (Exception ex)
        {
            return (null, $"Bundle manifest could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Restores a bundle: its volumes, all of them or none (<see cref="VolumeRestorer"/>: checked first, the app stopped only while old and new change places,
    /// put back when one does not work), then recreates the stack from the compose and deploys it. With <paramref name="volumesOnly"/> only the
    /// volumes: the stack (compose, <c>.env</c>, deploy) is left to the caller, and what was stopped stays stopped.
    /// </summary>
    public async Task<(bool Ok, string Message)> RestoreBundleAsync(BackupTarget? target, string manifestFileName, DockerEnvironment targetEnv, string? overrideName, bool overwriteVolumes,
        CancellationToken ct = default, bool volumesOnly = false, Action<string>? log = null)
    {
        var (manifest, unreadable) = await ReadManifestAsync(target, manifestFileName, ct);
        if (manifest is null)
        {
            return (false, unreadable!);
        }

        // A new name is for a copy next to the original: it must not replace another stack (its compose, .env and volumes), nor the original itself.
        var name = string.IsNullOrWhiteSpace(overrideName) ? manifest.Name : overrideName.Trim();
        var copy = !string.Equals(name, manifest.Name, StringComparison.OrdinalIgnoreCase);
        var project = name.ToLowerInvariant();
        IReadOnlyDictionary<string, string>? renamed = null;
        var volumes = manifest.Volumes;
        if (copy)
        {
            var (compose, refused) = CopyOf(manifest, name);
            if (refused is null)
            {
                var taken = await _stackService.TakenAsync(targetEnv, name, compose!.ContainerNames, ct);
                refused = taken.Stack ?? (taken.Container is null ? null : $"{taken.Container} Restore the backup as '{manifest.Name}'.");
            }

            if (refused is not null)
            {
                return (false, $"{refused} Nothing was changed.");
            }

            renamed = NamesInCopy(compose!, manifest.Name, name);
            volumes = volumes.Where(v => !IsNameless(v.Name)).ToList();
        }

        if (volumes.FirstOrDefault(v => string.IsNullOrEmpty(v.File)) is { } without)
        {
            return (false, $"The backup has no archive for '{without.Name}'. Nothing was changed.");
        }

        var ok = volumes.Count;
        var restored = await _volumeBackupService.RestoreSetAsync(target,
            new RestorePlan(volumes.Select(v => new RestoreItem(Path.GetFileName(v.File), renamed?[v.Name] ?? v.Name, v.SizeBytes, v.Sha256)).ToList())
            {
                Overwrite = overwriteVolumes,
                StopApp = true,
                Project = project,
                // A volume that is not there yet comes back as compose made it (the labels of its stack), so the stack's "down --volumes" removes it later.
                VolumesOf = copy ? project : manifest.Name,
                Log = log,
            }, targetEnv, ct);
        if (!restored.Ok)
        {
            return (false, restored.Message);
        }

        var gaps = manifest.Missing is { Count: > 0 } ? $" Not in this backup: {string.Join(", ", manifest.Missing)}." : string.Empty;
        if (manifest.Volumes.Count > ok)
        {
            gaps += $" Not restored: {manifest.Volumes.Count - ok} volume(s) without a name.";
        }

        try
        {
            if (volumesOnly)
            {
                return (true, $"Restored {ok} volume(s) on {targetEnv.Name}; the stack is left as it is.{gaps}");
            }

            return await RestoreStackAsync(manifest, targetEnv, overrideName, ok, gaps, ct);
        }
        finally
        {
            if (restored.Pause is not null)
            {
                await restored.Pause.LetGoAsync();
            }
        }
    }

    /// <summary>
    /// What a copy of the stack under another <paramref name="name"/> is made of, or why there can be none: with a volume or a folder of the host that it would
    /// share with the original, two apps would write to the same data.
    /// </summary>
    private static (ComposeVolumes? Compose, string? Refused) CopyOf(BundleManifest manifest, string name)
    {
        if (!StackCommands.IsValidName(name))
        {
            return (null, $"Invalid stack name '{name}'. {StackCommands.NameRule}");
        }

        var instead = $"Restore the backup as '{manifest.Name}'.";
        if (ComposeVolumes.Read(manifest.Compose) is not { } compose)
        {
            return (null, $"The compose file does not tell which volumes a copy would share. {instead}");
        }

        var own = NamesInCopy(compose, manifest.Name, name);
        if ((compose.Shared.FirstOrDefault() ?? manifest.Volumes.FirstOrDefault(v => !own.ContainsKey(v.Name) && !IsNameless(v.Name))?.Name) is { } shared)
        {
            return (null, $"A copy cannot have {(IsNameless(shared) ? "the volume without a name" : $"a volume '{shared}'")} of its own. {instead}");
        }

        return compose.Folders.FirstOrDefault() is { } folder
            ? (null, $"A copy would write to the same place on the host, '{folder}'. {instead}")
            : (compose, null);
    }

    /// <summary>The volumes compose makes for a stack alone, and what they are called in its copy: it puts the name of the stack before them.</summary>
    private static Dictionary<string, string> NamesInCopy(ComposeVolumes compose, string original, string name)
        => compose.Own.ToDictionary(v => $"{original.ToLowerInvariant()}_{v}", v => $"{name}_{v}", StringComparer.Ordinal);

    /// <summary>
    /// A volume Docker named itself (64 hex digits), for a path no volume was given for. A copy shares none with the original: it gets a new one, whose name
    /// nobody knows before.
    /// </summary>
    private static bool IsNameless(string volume) => volume.Length == 64 && volume.All(char.IsAsciiHexDigitLower);

    private async Task<(bool Ok, string Message)> RestoreStackAsync(BundleManifest manifest, DockerEnvironment targetEnv, string? overrideName, int ok, string gaps, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(overrideName) ? manifest.Name : overrideName.Trim();
        var (bundleEnv, envNote) = BundleEnv(manifest.EnvContent);
        var deployOk = true;
        string deployMsg;
        if (!string.IsNullOrWhiteSpace(manifest.Compose))
        {
            var existing = (await _stackService.GetAllAsync(ct))
                .FirstOrDefault(s => s.EnvironmentId == targetEnv.Id && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            var input = new StackInput
            {
                Name = name,
                EnvironmentId = targetEnv.Id,
                ComposeYaml = manifest.Compose,
                // The bundle's .env when it carries one; an older bundle (none) keeps the stack's current .env.
                EnvContent = bundleEnv ?? existing?.EnvContent,
                // A re-created stack gets its owner back; an existing one keeps its own (null = keep).
                ManagedBy = existing is null ? manifest.ManagedBy : null,
            };

            long stackId;
            if (existing is null)
            {
                var (cok, cmsg, cid) = await _stackService.CreateAsync(input, ct);
                if (!cok)
                {
                    return (false, $"Volumes restored ({ok}), but the stack could not be created: {cmsg}");
                }
                stackId = cid;
            }
            else
            {
                await _stackService.UpdateAsync(existing.Id, input, ct);
                stackId = existing.Id;
            }

            // The images MatDock ran for the services come back with the compose they were made against.
            if (manifest.ImageOverrides is not null)
            {
                await _stackService.RestoreImageOverridesAsync(stackId, manifest.ImageOverrides, ct);
            }

            // The secrets come back too (a bundle of another installation cannot be read: the stack keeps its own).
            if (manifest.Secrets is not null && BundleEnv(manifest.Secrets).Env is { } secrets)
            {
                await _stackService.RestoreSecretsAsync(stackId, secrets, ct);
            }

            var (dok, dout) = await _stackService.DeployAsync(stackId, new DeployRequest(Trigger: DeployTrigger.Restore), ct);
            deployOk = dok;
            deployMsg = dok ? "stack deployed (images pulled)" : $"deploy failed: {DeploymentHistory.Summarize(false, dout).TrimEnd('.')}";
        }
        else
        {
            deployMsg = "no compose in bundle — only volumes restored";
        }

        return (deployOk, $"Restored {ok} volume(s); {deployMsg}.{gaps}{(envNote is null ? string.Empty : " " + envNote)}");
    }

    /// <summary>The <c>.env</c> a bundle carries, decrypted. One encrypted by another MatDock (other keys) cannot be read: the stack keeps its own then.</summary>
    private (string? Env, string? Note) BundleEnv(string? value)
    {
        if (!Security.StackSecretsInterceptor.IsProtected(value))
        {
            return (value, null);
        }

        try
        {
            return _secrets is null ? (null, "The .env of the bundle is encrypted; the stack keeps its own.") : (_secrets.Unprotect(value), null);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return (null, "The .env of the bundle was encrypted by another MatDock installation (other keys); the stack keeps its own .env.");
        }
    }

    // ---- Recorded bundles (StackBackup) -------------------------------------------------------

    /// <summary>Recorded bundles, newest first, optionally of one environment and/or stack.</summary>
    public Task<List<StackBackup>> GetBundlesAsync(long? environmentId = null, string? stackName = null, CancellationToken ct = default)
    {
        var query = _db.StackBackups.AsNoTracking();
        if (environmentId is { } envId)
        {
            query = query.Where(b => b.EnvironmentId == envId);
        }

        if (!string.IsNullOrWhiteSpace(stackName))
        {
            query = query.Where(b => b.StackName == stackName);
        }

        return query.OrderByDescending(b => b.CreateDate).ThenByDescending(b => b.Id).ToListAsync(ct);
    }

    public Task<StackBackup?> GetBundleAsync(long id, CancellationToken ct = default)
        => _db.StackBackups.FirstOrDefaultAsync(b => b.Id == id, ct);

    /// <summary>
    /// Restores a recorded bundle into its environment: optionally backs up the current state first, the app stopped meanwhile (abort when that
    /// fails), restores the volumes (overwriting them, see <see cref="RestoreBundleAsync"/>), writes the compose
    /// and <c>.env</c> back (re-creating the stack when it is gone) and deploys it.
    /// </summary>
    public async Task<(bool Ok, string Message, long? SafetyBackupId)> RestoreAsync(long id, DockerEnvironment env, bool backupCurrentFirst,
        Action<string>? log = null, CancellationToken ct = default, bool volumesOnly = false)
    {
        var record = await GetBundleAsync(id, ct);
        if (record is null)
        {
            return (false, "Backup not found.", null);
        }

        if (record.Status != StackBackupStatus.Succeeded || string.IsNullOrEmpty(record.ManifestFileName))
        {
            return (false, "Only a completed backup can be restored.", null);
        }

        var (targetOk, target) = await ResolveTargetAsync(record.BackupTargetId, ct);
        if (!targetOk)
        {
            return (false, "The backup target of this backup has been deleted - restore is not possible.", null);
        }

        long? safetyId = null;
        if (backupCurrentFirst)
        {
            (var saved, safetyId) = await BackUpCurrentAsync(env, record.StackName, target, $"Before restoring backup #{record.Id}", log, ct);
            if (saved is not null)
            {
                return (false, saved, safetyId);
            }
        }

        log?.Invoke(volumesOnly
            ? $"==> Restoring the volumes from {record.ManifestFileName} into {env.Name}"
            : $"==> Restoring volumes and compose from {record.ManifestFileName}");
        var (ok, message) = await RestoreBundleAsync(target, record.ManifestFileName, env, overrideName: record.StackName,
            overwriteVolumes: true, ct, volumesOnly, log);
        return (ok, message, safetyId);
    }

    /// <summary>
    /// A bundle of a stack as it is, before a restore replaces it; nothing to do when it has no containers. The problem that must stop the restore, or null.
    /// </summary>
    public async Task<(string? Problem, long? BackupId)> BackUpCurrentAsync(DockerEnvironment env, string stackName, BackupTarget? target, string note,
        Action<string>? log = null, CancellationToken ct = default)
    {
        if ((await _containerService.ListByProjectAsync(env, stackName, ct)).Count == 0)
        {
            return (null, null);
        }

        log?.Invoke("==> Backing up the current state first");
        var safety = await CreateBundleAsync(env, stackName, target, stopContainers: true, StackBackupKind.Manual, note, ct: ct);
        log?.Invoke(safety.Message);
        return (safety.Ok ? null : $"The backup of the current state failed, restore aborted: {safety.Message}", safety.BackupId);
    }

    /// <summary>Deletes a recorded bundle: its volume archives, its manifest and the record. A bundle that is still
    /// running cannot be deleted (unless it was interrupted long ago).</summary>
    public async Task<(bool Found, string? Error)> DeleteBundleAsync(long id, CancellationToken ct = default)
    {
        var record = await GetBundleAsync(id, ct);
        if (record is null)
        {
            return (false, null);
        }

        if (record.Status == StackBackupStatus.Running && DateTime.UtcNow - record.CreateDate < StaleRunning)
        {
            return (true, "The backup is still running.");
        }

        var volumeIds = await _db.VolumeBackups.Where(v => v.StackBackupId == id).Select(v => v.Id).ToListAsync(ct);
        foreach (var volumeId in volumeIds)
        {
            await _volumeBackupService.DeleteAsync(volumeId, ct);
        }

        if (!string.IsNullOrEmpty(record.ManifestFileName))
        {
            var (_, target) = await ResolveTargetAsync(record.BackupTargetId, ct);
            try
            {
                await _storageFactory.Create(target).DeleteAsync(record.ManifestFileName, ct);
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "Deleting the manifest of bundle {Id} failed.", id);
            }
        }

        _db.StackBackups.Remove(record); // soft delete
        await _db.SaveChangesAsync(ct);
        return (true, null);
    }

    /// <summary>
    /// Writes a recorded bundle as one tar archive to <paramref name="output"/>: the manifest followed by the volume
    /// archives (each a tar itself), under their file names at the target.
    /// </summary>
    public async Task WriteBundleTarAsync(StackBackup record, Stream output, CancellationToken ct = default)
    {
        var (_, target) = await ResolveTargetAsync(record.BackupTargetId, ct);
        var storage = _storageFactory.Create(target);
        var files = new List<string> { record.ManifestFileName! };
        files.AddRange(await _db.VolumeBackups.AsNoTracking()
            .Where(v => v.StackBackupId == record.Id)
            .OrderBy(v => v.Id)
            .Select(v => v.FileName)
            .ToListAsync(ct));

        await using var tar = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var file in files)
        {
            await using var source = await storage.OpenReadAsync(file, ct);
            string? temp = null;
            try
            {
                // The tar header needs the size up front: spool a non-seekable source (SMB) to a temp file first.
                var data = source;
                if (!source.CanSeek)
                {
                    temp = Path.GetTempFileName();
                    await using (var spool = File.Create(temp))
                    {
                        await source.CopyToAsync(spool, ct);
                    }

                    data = File.OpenRead(temp);
                }

                await using (data == source ? null : data)
                {
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, Path.GetFileName(file))
                    {
                        DataStream = data,
                        ModificationTime = DateTime.SpecifyKind(record.CreateDate, DateTimeKind.Utc),
                    };
                    await tar.WriteEntryAsync(entry, ct);
                }
            }
            finally
            {
                if (temp is not null)
                {
                    try { File.Delete(temp); } catch { /* best effort */ }
                }
            }
        }
    }

    /// <summary>
    /// Retention of a bundle schedule for one stack: keeps the newest <paramref name="keepCount"/> succeeded bundles
    /// of this task (0 = unlimited), drops those older than <paramref name="keepDays"/> days (0 = off) and failed
    /// attempts that a newer successful bundle superseded. Returns how many bundles were deleted.
    /// </summary>
    public Task<int> ApplyRetentionAsync(long scheduledTaskId, long environmentId, string stackName, int keepCount, int keepDays, CancellationToken ct = default)
        => ApplyRetentionAsync(scheduledTaskId, environmentId, stackName, new RetentionPolicy(keepCount, KeepDays: keepDays), ct);

    /// <summary>Retention of a bundle schedule for one stack by a whole policy (see <see cref="BackupRetention.Select"/>). Returns how many bundles were deleted.</summary>
    public async Task<int> ApplyRetentionAsync(long scheduledTaskId, long environmentId, string stackName, RetentionPolicy policy, CancellationToken ct = default)
    {
        var bundles = await _db.StackBackups.AsNoTracking()
            .Where(b => b.ScheduledTaskId == scheduledTaskId && b.EnvironmentId == environmentId && b.StackName == stackName
                        && b.Kind == StackBackupKind.Scheduled && b.Status != StackBackupStatus.Running)
            .ToListAsync(ct);

        var doomed = SelectForRetention(bundles, policy, DateTime.UtcNow);
        foreach (var id in doomed)
        {
            await DeleteBundleAsync(id, ct);
        }

        return doomed.Count;
    }

    /// <summary>The ids that retention removes (see <see cref="ApplyRetentionAsync(long, long, string, int, int, CancellationToken)"/>); pure, for tests.</summary>
    public static IReadOnlyList<long> SelectForRetention(IEnumerable<StackBackup> bundles, int keepCount, int keepDays, DateTime nowUtc)
        => SelectForRetention(bundles, new RetentionPolicy(keepCount, KeepDays: keepDays), nowUtc);

    /// <summary>The ids that retention removes by a whole policy; a bundle that still runs is never one of them.</summary>
    public static IReadOnlyList<long> SelectForRetention(IEnumerable<StackBackup> bundles, RetentionPolicy policy, DateTime nowUtc)
        => BackupRetention.Select(
            bundles.Where(b => b.Status != StackBackupStatus.Running).Select(b => new RetentionItem(b.Id, b.CreateDate, b.Status == StackBackupStatus.Succeeded)),
            policy, nowUtc);

    /// <summary>The target of a backup by id, even if it was soft-deleted; (false, null) when it no longer exists.</summary>
    private async Task<(bool Ok, BackupTarget? Target)> ResolveTargetAsync(long? targetId, CancellationToken ct)
    {
        if (targetId is not { } tid)
        {
            return (true, null);
        }

        var target = await _db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == tid, ct);
        return (target is not null, target);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private static string GenerateCompose(
        List<BundleService> services,
        List<(string Service, string Volume, string Dest)> serviceVolumes,
        IReadOnlyList<DockerContainer> containers)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Best-effort compose reconstructed by MatDock from the running stack.");
        sb.AppendLine("# Review environment variables, networks and secrets before relying on it.");
        sb.AppendLine("services:");
        foreach (var s in services)
        {
            sb.AppendLine($"  {s.Service}:");
            sb.AppendLine($"    image: {s.Image}");
            sb.AppendLine($"    container_name: {s.ContainerName}");
            sb.AppendLine("    restart: unless-stopped");

            var c = containers.FirstOrDefault(x => x.Name == s.ContainerName);
            var ports = ParsePorts(c?.Ports);
            if (ports.Count > 0)
            {
                sb.AppendLine("    ports:");
                foreach (var p in ports)
                {
                    sb.AppendLine($"      - \"{p}\"");
                }
            }

            var vols = serviceVolumes.Where(v => v.Service == s.Service).ToList();
            if (vols.Count > 0)
            {
                sb.AppendLine("    volumes:");
                foreach (var v in vols)
                {
                    sb.AppendLine($"      - \"{v.Volume}:{v.Dest}\"");
                }
            }
        }

        var distinct = serviceVolumes.Select(v => v.Volume).Distinct().ToList();
        if (distinct.Count > 0)
        {
            // Reference the existing (restored) volumes by their exact names so no data is re-created.
            sb.AppendLine("volumes:");
            foreach (var v in distinct)
            {
                sb.AppendLine($"  {v}:");
                sb.AppendLine("    external: true");
                sb.AppendLine($"    name: {v}");
            }
        }

        return sb.ToString();
    }

    private static List<string> ParsePorts(string? ports)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(ports))
        {
            return result;
        }

        foreach (var seg in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var arrow = seg.IndexOf("->", StringComparison.Ordinal);
            if (arrow < 0)
            {
                continue; // not published to the host
            }

            var left = seg[..arrow];                 // e.g. 0.0.0.0:8080 or :::8080
            var right = seg[(arrow + 2)..];          // e.g. 80/tcp
            var hostPort = left.Contains(':') ? left[(left.LastIndexOf(':') + 1)..] : left;
            var containerPort = right.Split('/')[0];
            if (hostPort.Length > 0 && containerPort.Length > 0)
            {
                var entry = $"{hostPort}:{containerPort}";
                if (!result.Contains(entry))
                {
                    result.Add(entry);
                }
            }
        }

        return result;
    }
}
