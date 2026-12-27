using MatDock.Core.Backups;
using MatDock.Core.Configuration;
using MatDock.Core.Containers;
using MatDock.Core.Data;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using MatDock.Core.Ssh;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Volumes;

/// <summary>
/// On-demand backup and restore of Docker volumes. A backup streams the volume's tar archive from the
/// remote host into a file in the MatDock data volume (<c>/data/backups</c>); a restore streams that
/// file back into a volume on a (possibly different) host. Uses the same tar-over-SSH mechanism as
/// migration, so no temporary files are created on the remote side.
/// </summary>
public sealed class VolumeBackupService
{
    private readonly MatDockDbContext _db;
    private readonly IHostSessionFactory _hostSessionFactory;
    private readonly EnvironmentService _environmentService;
    private readonly IBackupStorageFactory _storageFactory;
    private readonly MatDockOptions _options;
    private readonly ILogger<VolumeBackupService> _logger;
    private readonly SelfContainer? _self;
    private readonly BackupJournal _journal;
    private readonly VolumeRestorer _restorer;

    public VolumeBackupService(
        MatDockDbContext db,
        IHostSessionFactory hostSessionFactory,
        EnvironmentService environmentService,
        IBackupStorageFactory storageFactory,
        IOptions<MatDockOptions> options,
        BackupJournal journal,
        VolumeRestorer restorer,
        ILogger<VolumeBackupService> logger,
        SelfContainer? self = null)
    {
        _db = db;
        _hostSessionFactory = hostSessionFactory;
        _environmentService = environmentService;
        _storageFactory = storageFactory;
        _options = options.Value;
        _logger = logger;
        _self = self;
        _journal = journal;
        _restorer = restorer;
    }

    public Task<List<VolumeBackup>> GetAllAsync(CancellationToken ct = default)
        => _db.VolumeBackups.AsNoTracking().OrderByDescending(b => b.CreateDate).ToListAsync(ct);

    public Task<VolumeBackup?> GetAsync(long id, CancellationToken ct = default)
        => _db.VolumeBackups.FirstOrDefaultAsync(b => b.Id == id, ct);

    /// <summary>The archives of single volumes (not those of a bundle) made in an environment, newest first; optionally of one volume.</summary>
    public Task<List<VolumeBackup>> GetSingleAsync(long environmentId, string? volumeName = null, CancellationToken ct = default)
    {
        var query = _db.VolumeBackups.AsNoTracking().Where(b => b.StackBackupId == null && b.SourceEnvironmentId == environmentId);
        if (!string.IsNullOrWhiteSpace(volumeName))
        {
            query = query.Where(b => b.VolumeName == volumeName);
        }

        return query.OrderByDescending(b => b.CreateDate).ThenByDescending(b => b.Id).ToListAsync(ct);
    }

    /// <summary>Opens the archive of a recorded backup at its target (also a target that was deleted since). Throws when the file is gone.</summary>
    public async Task<Stream> OpenArchiveAsync(VolumeBackup backup, CancellationToken ct = default)
    {
        BackupTarget? target = null;
        if (backup.BackupTargetId is { } tid)
        {
            target = await _db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == tid, ct)
                ?? throw new FileNotFoundException("The backup target of this backup has been deleted.", backup.FileName);
        }

        return await _storageFactory.Create(target).OpenReadAsync(backup.FileName, ct);
    }

    /// <summary>Writes the note of a recorded backup (one line, at most 500 characters).</summary>
    public async Task SetNoteAsync(long id, string? note, CancellationToken ct = default)
    {
        var text = string.IsNullOrWhiteSpace(note) ? null : note.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text is { Length: > 500 })
        {
            text = text[..500];
        }

        if (await _db.VolumeBackups.FirstOrDefaultAsync(b => b.Id == id, ct) is { } backup)
        {
            backup.Note = text;
            await _db.SaveChangesAsync(ct);
        }
    }

    public static string BuildFileName(long environmentId, string volumeName, DateTime timestampUtc, string? suffix = null)
        => suffix is null
            ? $"{environmentId}_{volumeName}_{timestampUtc:yyyyMMddHHmmss}.tar"
            : $"{environmentId}_{volumeName}_{timestampUtc:yyyyMMddHHmmss}_{suffix}.tar";

    /// <summary>
    /// Parses a MatDock volume-archive file name <c>{envId}_{volume}_{yyyyMMddHHmmss}[_{suffix}].tar</c>
    /// back into its parts. The volume name itself may contain underscores. Returns false if it doesn't
    /// match the MatDock convention (e.g. a truly foreign archive).
    /// </summary>
    public static bool TryParseArchiveName(string fileName, out long environmentId, out string volumeName, out DateTime timestampUtc)
    {
        environmentId = 0;
        volumeName = string.Empty;
        timestampUtc = default;

        var name = Path.GetFileName(fileName);
        if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        var parts = name.Split('_');
        if (parts.Length < 3 || !long.TryParse(parts[0], out environmentId))
        {
            return false;
        }

        // The timestamp is the last 14-digit segment (an optional 8-char suffix may follow it).
        var tsIdx = -1;
        for (var i = parts.Length - 1; i >= 2; i--)
        {
            if (parts[i].Length == 14 && parts[i].All(char.IsDigit))
            {
                tsIdx = i;
                break;
            }
        }

        if (tsIdx < 2 || !DateTime.TryParseExact(parts[tsIdx], "yyyyMMddHHmmss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out timestampUtc))
        {
            return false;
        }

        volumeName = string.Join('_', parts[1..tsIdx]);
        return volumeName.Length > 0;
    }

    public async Task<BackupResult> BackupAsync(DockerEnvironment environment, string volumeName, BackupTarget? target, long? scheduleId = null, CancellationToken ct = default, bool stopContainers = false, long? scheduledTaskId = null, long? stackBackupId = null, bool skipDataElsewhere = false)
    {
        if (!VolumeCommands.IsValidVolumeName(volumeName))
        {
            return BackupResult.Fail($"Invalid volume name: '{volumeName}'.");
        }

        if (await _journal.BusyAsync(environment.Id, [volumeName], ct) is { } busy)
        {
            return BackupResult.Fail(busy);
        }

        // Unique even within the same second (avoids overwriting a concurrent backup's file).
        var fileName = BuildFileName(environment.Id, volumeName, DateTime.UtcNow, Guid.NewGuid().ToString("N")[..8]);
        var storage = _storageFactory.Create(target);
        var stall = TimeSpan.FromSeconds(Math.Max(30, _options.BackupStallSeconds));

        BackupStep? archive = null;
        AppPause? pause = null;
        try
        {
            var settings = _environmentService.BuildSettings(environment);
            var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);

            // Given back before the transfer, which takes hours and a connection of its own.
            using var client = _hostSessionFactory.Create(settings);
            await client.ConnectAsync(ct);

            // Don't rely on tar's exit code to detect a missing volume: `docker run -v name:/x` would
            // silently CREATE an empty volume and back it up. Verify it exists first.
            var inspect = RunCommand(client, VolumeCommands.Inspect(volumeName, head));
            if (inspect.ExitStatus != 0)
            {
                return BackupResult.Fail($"Volume '{volumeName}' does not exist on the host.");
            }

            // A volume that only points at a share or a host folder (a media library on a NAS) is not copied into a backup by a stack or a
            // schedule: it is big, it is not the stack's own data, and it has its own backup where it lives. Asked for by hand, it still is.
            if (skipDataElsewhere
                && DockerVolumeDetail.Parse(RunCommand(client, VolumeCommands.InspectJson(volumeName, head)).StdOut) is { HoldsDataElsewhere: true } detail)
            {
                return BackupResult.Skip($"Volume '{volumeName}' is left out: its data lives on {detail.Elsewhere}.");
            }

            // Optionally hold the volume's containers still so the archive is a consistent snapshot; not for a target that does not answer.
            if (stopContainers)
            {
                if (await TargetProblemAsync(target, ct) is { } unreachable)
                {
                    return BackupResult.Fail(unreachable);
                }

                pause = await AppPause.StopAsync(_journal, _hostSessionFactory, settings, head, environment.Id, project: null, [volumeName],
                    _self is null ? null : await _self.TargetAsync(environment.Id, settings, ct), _options.SshTimeoutSeconds, ct);
                pause.LimitTo(StopLimit);
            }

            client.Dispose();

            // Named, so a transfer that is aborted (a stall, target error) can remove it: closing the SSH channel does not stop the
            // container, and a helper left running keeps the volume (often a share) open.
            var helper = VolumeCommands.HelperName("backup");
            archive = await _journal.OpenAsync(environment.Id, BackupStepKind.RemoveArchive, fileName, target?.Id);
            var helperStep = await _journal.OpenAsync(environment.Id, BackupStepKind.RemoveHelper, helper);
            using var meter = new TarMeter();
            var exportEnded = false;
            try
            {
                using var transfer = _hostSessionFactory.CreateForTransfer(settings);
                await transfer.ConnectAsync(ct);
                using var exportCmd = transfer.CreateCommand(VolumeCommands.Export(volumeName, _options.HelperImage, head, helper));
                exportCmd.CommandTimeout = Timeout.InfiniteTimeSpan; // as long as data moves (stall)
                exportCmd.BufferOutput = false; // stream the tar stdout live instead of buffering it in memory
                var async = exportCmd.BeginExecute();

                await using (var destination = await storage.OpenWriteAsync(fileName, ct))
                {
                    await StreamPump.CopyAsync(exportCmd.OutputStream, destination, stall, meter, ct);
                }

                exportCmd.EndExecute(async);
                exportEnded = true;
                // Require an explicit success: a null exit status means the command was killed / the channel
                // died mid-transfer, which would otherwise persist a truncated archive as a valid backup.
                if (exportCmd.ExitStatus != 0)
                {
                    throw new IOException($"the volume could not be read: {FirstLine(exportCmd.Error)}");
                }
            }
            finally
            {
                // One that is not gone yet is left to the recovery.
                await (exportEnded || await RemoveHelperAsync(settings, head, helper, volumeName) ? _journal.DoneAsync(helperStep) : _journal.LeaveAsync(helperStep));
            }

            // Always restart whatever we stopped, as soon as the data is read.
            var problem = pause?.Problem is { } p ? p + " - snapshot may be inconsistent." : null;
            var notStarted = pause is null ? null : await pause.StartAsync();
            problem ??= EndedEarly(pause);
            pause = null;

            var backup = new VolumeBackup
            {
                SourceEnvironmentId = environment.Id,
                SourceEnvironmentName = environment.Name,
                VolumeName = volumeName,
                FileName = fileName,
                SizeBytes = meter.Length,
                Sha256 = meter.Sha256,
                BackupTargetId = target?.Id,
                BackupTargetName = target?.Name ?? "Local",
                BackupScheduleId = scheduleId,
                ScheduledTaskId = scheduledTaskId,
                StackBackupId = stackBackupId
            };
            _db.VolumeBackups.Add(backup);
            _journal.Close([archive]);
            try
            {
                await _db.SaveChangesAsync(ct);
                BackupJournal.Release(archive);
            }
            catch
            {
                // The archive goes below: a later save on this context must not name it.
                _db.Entry(backup).State = EntityState.Detached;
                _db.Entry(archive).State = EntityState.Unchanged;
                throw;
            }

            var warning = string.Join(" ", new[] { problem, notStarted }.Where(w => w is not null));
            return BackupResult.Ok(meter.Length, backup.Id, warning.Length == 0 ? null : warning, fileName, backup.Sha256, notStarted);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Backup of {Volume} on env {Env} failed.", volumeName, environment.Id);
            // The app first: cleaning up at a target that does not answer takes its time.
            var notStarted = pause is null ? null : await pause.StartAsync();
            pause = null;
            if (archive is not null)
            {
                await (await TryDeleteAsync(storage, fileName) ? _journal.DoneAsync(archive) : _journal.LeaveAsync(archive));
            }

            var stopped = ex is OperationCanceledException && ct.IsCancellationRequested;
            var message = stopped ? "The backup was stopped." : $"Error: {Innermost(ex).Message}";
            return new BackupResult { Message = notStarted is null ? message : $"{message} ⚠ {notStarted}", AppDown = notStarted, Broken = !stopped };
        }
        finally
        {
            if (pause is not null)
            {
                await pause.StartAsync();
            }
        }
    }

    /// <summary>
    /// Holds a stack still as a whole for its backup: its running containers and those of others that use its volumes. A volume whose data lives elsewhere
    /// (a share several stacks read) is not backed up and stops nobody. The caller starts it again (<see cref="AppPause.StartAsync"/>). Null: no data of its own, nothing to stop.
    /// </summary>
    public async Task<AppPause?> PauseAsync(DockerEnvironment environment, string project, IReadOnlyList<string> volumes, CancellationToken ct = default)
    {
        var settings = _environmentService.BuildSettings(environment);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        List<string> own;
        using (var client = _hostSessionFactory.Create(settings))
        {
            await client.ConnectAsync(ct);
            own = volumes.Where(v => VolumeCommands.IsValidVolumeName(v)
                && DockerVolumeDetail.Parse(RunCommand(client, VolumeCommands.InspectJson(v, head)).StdOut) is not { HoldsDataElsewhere: true }).ToList();
        }

        return own.Count == 0 ? null : await AppPause.StopAsync(_journal, _hostSessionFactory, settings, head, environment.Id, project, own,
            _self is null ? null : await _self.TargetAsync(environment.Id, settings, ct), _options.SshTimeoutSeconds, ct);
    }

    /// <summary>How long a backup may keep an app down (<see cref="MatDockOptions.BackupMaxStopMinutes"/>).</summary>
    public TimeSpan StopLimit => TimeSpan.FromMinutes(Math.Max(0, _options.BackupMaxStopMinutes));

    /// <summary>Said when the app was started before its backup was through, or null.</summary>
    public static string? EndedEarly(AppPause? pause) => pause?.EndedEarlyUtc is { } ended
        ? $"The app was started again after {Math.Round((ended - pause.StoppedUtc).TotalMinutes)} minutes while the backup still ran: the data may not be of one moment."
        : null;

    /// <summary>Why nothing can be written to a target now, or null: asked before an app is stopped for its backup.</summary>
    public async Task<string?> TargetProblemAsync(BackupTarget? target, CancellationToken ct = default)
    {
        try
        {
            await _storageFactory.Create(target).TestAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Backup target {Target} cannot be written to.", target?.Name ?? "Local");
            return $"The backup target '{target?.Name ?? "Local"}' cannot be reached: {Innermost(ex).Message.TrimEnd('.')}.";
        }
    }

    public async Task<RestoreResult> RestoreAsync(long backupId, DockerEnvironment target, string targetVolume, bool overwrite, CancellationToken ct = default, bool stopContainers = false)
    {
        var backup = await GetAsync(backupId, ct);
        if (backup is null)
        {
            return RestoreResult.Fail("Backup not found.");
        }

        // Resolve the archive's target even if it was soft-deleted; fail loudly rather than silently
        // falling back to local storage (which would look in the wrong place).
        BackupTarget? storageTarget = null;
        if (backup.BackupTargetId is { } stid)
        {
            storageTarget = await _db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == stid, ct);
            if (storageTarget is null)
            {
                return RestoreResult.Fail("The backup target of this backup has been deleted - restore is not possible.");
            }
        }

        return await RestoreCoreAsync(_storageFactory.Create(storageTarget), new RestoreItem(backup.FileName, targetVolume, backup.SizeBytes, backup.Sha256),
            target, overwrite, stopContainers, ct);
    }

    /// <summary>
    /// Restores an archive that is present at a target by FILE NAME (not a DB record) — used to restore
    /// backups created by an older/other MatDock instance that wrote to the same target.
    /// </summary>
    public async Task<RestoreResult> RestoreFromFileAsync(BackupTarget? storageTarget, string fileName, DockerEnvironment target, string targetVolume, bool overwrite, bool stopContainers = false, CancellationToken ct = default)
    {
        var name = Path.GetFileName(fileName);
        var targetId = storageTarget?.Id;
        var known = await _db.VolumeBackups.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(b => b.FileName == name && b.BackupTargetId == targetId, ct);
        return await RestoreCoreAsync(_storageFactory.Create(storageTarget), new RestoreItem(name, targetVolume, known?.SizeBytes, known?.Sha256), target, overwrite, stopContainers, ct);
    }

    private async Task<RestoreResult> RestoreCoreAsync(IBackupStorage storage, RestoreItem item, DockerEnvironment target, bool overwrite, bool stopContainers, CancellationToken ct)
    {
        var outcome = await _restorer.RunAsync(storage, new RestorePlan([item]) { Overwrite = overwrite, StopApp = stopContainers }, target, ct);
        if (!outcome.Ok)
        {
            return RestoreResult.Fail(outcome.Message);
        }

        return RestoreResult.Ok(outcome.Bytes, outcome.Pause is null ? null : await outcome.Pause.StartAsync());
    }

    /// <summary>Restores the archives of a bundle, all of them or none (<see cref="VolumeRestorer"/>).</summary>
    public Task<RestoreOutcome> RestoreSetAsync(BackupTarget? storageTarget, RestorePlan plan, DockerEnvironment target, CancellationToken ct = default)
        => _restorer.RunAsync(_storageFactory.Create(storageTarget), plan, target, ct);

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var backup = await _db.VolumeBackups.FirstOrDefaultAsync(b => b.Id == id, ct);
        if (backup is null)
        {
            return false;
        }

        var storageTarget = backup.BackupTargetId is { } stid
            ? await _db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == stid, ct)
            : null;
        var fileName = backup.FileName;

        // Commit the row removal first; only delete the file once the DB change succeeded.
        _db.VolumeBackups.Remove(backup); // soft delete of the row
        await _db.SaveChangesAsync(ct);
        await TryDeleteAsync(_storageFactory.Create(storageTarget), fileName);
        return true;
    }

    private (int ExitStatus, string StdOut, string StdErr) RunCommand(IHostSession client, string command)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Max(5, _options.SshTimeoutSeconds));
        var stdout = cmd.Execute();
        return (cmd.ExitStatus ?? -1, stdout ?? string.Empty, cmd.Error ?? string.Empty);
    }

    /// <summary>Stops and removes the export helper of an aborted backup so it does not keep running on the host; false when the host did not take it.</summary>
    private async Task<bool> RemoveHelperAsync(SshConnectionSettings settings, string head, string helper, string volumeName)
    {
        try
        {
            using var client = _hostSessionFactory.Create(settings);
            await client.ConnectAsync(CancellationToken.None);
            RunCommand(client, VolumeCommands.RemoveHelper(helper, head));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove the backup helper {Helper} of volume {Volume}; it may still be running on the host.", helper, volumeName);
            return false;
        }
    }

    private static async Task<bool> TryDeleteAsync(Backups.IBackupStorage storage, string fileName)
    {
        try
        {
            await storage.DeleteAsync(fileName);
            return true;
        }
        catch (Exception)
        {
            return false; // best effort cleanup
        }
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null)
        {
            ex = ex.InnerException;
        }

        return ex;
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "unknown error";
        }

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed;
            }
        }

        return "unknown error";
    }
}
