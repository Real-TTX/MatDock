using System.ComponentModel.DataAnnotations;
using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Core.Stacks;
using MatDock.Core.Volumes;
using MatDock.Web.Api;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Backups;

/// <summary>
/// The one way back: a recorded backup of a volume (<c>?id=</c>) or of a stack (<c>?bundle=</c>), or a file at a target that another MatDock may have written
/// (<c>?targetId=&amp;fileName=</c>). It runs as an operation, so it goes on when the page is closed; its output replaces the form.
/// </summary>
public class RestoreModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly VolumeBackupService _backupService;
    private readonly BundleBackupService _bundleService;
    private readonly BackupTargetService _targetService;
    private readonly OperationRegistry _operations;

    public RestoreModel(EnvironmentService environmentService, VolumeBackupService backupService, BundleBackupService bundleService,
        BackupTargetService targetService, OperationRegistry operations)
    {
        _environmentService = environmentService;
        _backupService = backupService;
        _bundleService = bundleService;
        _targetService = targetService;
        _operations = operations;
    }

    /// <summary>What is restored.</summary>
    /// <param name="Name">The volume or the stack.</param>
    /// <param name="Volumes">The volumes whose data comes back.</param>
    /// <param name="SourceId">The environment it was made on, when this MatDock knows it.</param>
    /// <param name="Record">The recorded volume backup, or stack backup; null for a file that this MatDock did not write.</param>
    public sealed record Subject(bool IsStack, string Name, IReadOnlyList<string> Volumes, string? SourceName, long? SourceId, DateTime? CreatedUtc, long? SizeBytes,
        long? Record, long TargetId, string FileName);

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty(SupportsGet = true)] public long? Bundle { get; set; }
    [BindProperty(SupportsGet = true)] public long TargetId { get; set; }
    [BindProperty(SupportsGet = true)] public string? FileName { get; set; }

    /// <summary>The restore that was started here.</summary>
    [BindProperty(SupportsGet = true)] public string? Op { get; set; }

    [BindProperty] public InputModel Input { get; set; } = new();

    public Subject Backup { get; private set; } = null!;
    public List<DockerEnvironment> Environments { get; private set; } = new();
    public OperationConsoleModel? Console { get; private set; }

    /// <summary>A stack backup of this MatDock goes back into its own stack; only one from a file can become a stack under another name.</summary>
    public bool OwnStack => Backup is { IsStack: true, Record: not null };

    /// <summary>It goes back under its own name (in other letters it is the same stack), not as a copy.</summary>
    private bool IsOriginal => string.Equals(Input.Name, Backup.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>What is asked before the restore, for the name and the environment that stand in the form (matdock.js fills them in again when they change).</summary>
    public string Question(bool replace) => (Backup.IsStack, Backup.IsStack && Backup.Volumes.Count == 0, replace) switch
    {
        (true, true, _) => "The stack is deployed on {env} as it was.",
        (true, _, true) => "The data in the volumes of {name} on {env} is replaced, the stack is deployed as it was.",
        (true, _, _) => "The stack is deployed on {env} as it was. A volume of {name} that holds data stops the restore.",
        (_, _, true) => "The data in {name} on {env} is replaced.",
        _ => "Nothing is replaced. If {name} on {env} holds data, the restore stops.",
    };

    /// <summary>A text of the question with the present name and environment.</summary>
    public string Fill(string text) => text.Replace("{name}", Input.Name, StringComparison.Ordinal)
        .Replace("{env}", Environments.FirstOrDefault(e => e.Id == Input.EnvironmentId)?.Name ?? "the environment", StringComparison.Ordinal);

    /// <summary>Why this backup cannot be restored at all (its file cannot be read).</summary>
    public string? Problem { get; private set; }

    /// <summary>The address of this backup, without a restore that ran.</summary>
    public string Self => Id is { } id ? $"/Backups/Restore?id={id}" : Bundle is { } bundle ? $"/Backups/Restore?bundle={bundle}"
        : $"/Backups/Restore?targetId={TargetId}&fileName={Uri.EscapeDataString(FileName ?? string.Empty)}";

    public class InputModel
    {
        [Required(ErrorMessage = "Choose an environment.")]
        public long? EnvironmentId { get; set; }

        /// <summary>The volume the data goes into, or the name of the stack.</summary>
        [Required(ErrorMessage = "Enter a name.")]
        public string Name { get; set; } = string.Empty;

        /// <summary>Replace data that is there; without it a volume that holds some stops the restore.</summary>
        public bool Overwrite { get; set; }

        /// <summary>Hold the containers of the volume still meanwhile. A stack always is.</summary>
        public bool StopContainers { get; set; } = true;

        /// <summary>A stack: back it up as it is now before anything changes.</summary>
        public bool BackupFirst { get; set; } = true;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!string.IsNullOrEmpty(Op) && _operations.Get(Op) is { } started)
        {
            Console = new OperationConsoleModel(started, started.IsFinished ? $"Restore of {started.Target}" : $"Restoring {started.Target}…", $"restore-{started.Target}");
        }

        if (!await LoadAsync())
        {
            return NotFound();
        }

        // Nothing is guessed: a backup of an environment that is not here any more asks where to put it.
        Input.EnvironmentId = Backup.SourceId;
        Input.Name = Backup.Name;
        Input.Overwrite = Backup.Record is not null;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return NotFound();
        }

        if (Problem is not null)
        {
            return Page();
        }

        Input.Name = Input.Name?.Trim() ?? string.Empty;
        if (!Backup.IsStack && Input.Name.Length > 0 && !VolumeCommands.IsValidVolumeName(Input.Name))
        {
            ModelState.AddModelError("Input.Name", "Letters, digits and . _ - only, a letter or a digit first.");
        }

        if (OwnStack && Input.Name.Length > 0 && Input.Name != Backup.Name)
        {
            ModelState.AddModelError("Input.Name", $"This backup goes back into its own stack, {Backup.Name}.");
        }

        if (Backup.IsStack && !OwnStack && Input.Name.Length > 0 && !IsOriginal && !StackCommands.IsValidName(Input.Name))
        {
            ModelState.AddModelError("Input.Name", StackCommands.NameRule);
        }

        var env = Environments.FirstOrDefault(e => e.Id == Input.EnvironmentId);
        if (Input.EnvironmentId is not null && env is null)
        {
            ModelState.AddModelError("Input.EnvironmentId", "This environment is not available (disabled or deleted).");
        }

        if (!ModelState.IsValid || env is null)
        {
            return Page();
        }

        var operation = Backup.IsStack ? await StartStackAsync(env.Id) : StartVolume(env.Id);
        return Redirect($"{Self}&op={operation.Id}");
    }

    /// <summary>Reads what is to be restored; false when there is no such backup.</summary>
    private async Task<bool> LoadAsync()
    {
        var ct = HttpContext.RequestAborted;
        Environments = await _environmentService.GetEnabledAsync(ct);
        long? Here(long? id) => Environments.Any(e => e.Id == id) ? id : null;

        if (Id is { } id)
        {
            if (await _backupService.GetAsync(id, ct) is not { } b)
            {
                return false;
            }

            Backup = Of(b);
            return true;
        }

        if (Bundle is { } bundleId)
        {
            if (await _bundleService.GetBundleAsync(bundleId, ct) is not { Status: StackBackupStatus.Succeeded, ManifestFileName: not null } b)
            {
                return false;
            }

            Backup = await OfAsync(b);
            return true;
        }

        if (string.IsNullOrWhiteSpace(FileName))
        {
            return false;
        }

        // A file at a target. One this MatDock wrote is its record again: that knows the checksum and the environment.
        var name = Path.GetFileName(FileName);
        var target = await TargetAsync();
        if (TargetId > 0 && target is null)
        {
            return false;
        }

        long? stored = target?.Id;
        if (!name.EndsWith(BackupTargetService.BundleExtension, StringComparison.OrdinalIgnoreCase))
        {
            if ((await _backupService.GetAllAsync(ct)).FirstOrDefault(b => b.BackupTargetId == stored && b.FileName == name) is { } known)
            {
                Backup = Of(known);
                return true;
            }

            var parsed = VolumeBackupService.TryParseArchiveName(name, out _, out var volume, out var at);
            Backup = new Subject(false, parsed ? volume : string.Empty, parsed ? [volume] : [], null, null, parsed ? at : null, null, null, TargetId, name);
            return true;
        }

        if ((await _bundleService.GetBundlesAsync(ct: ct)).FirstOrDefault(b => b.BackupTargetId == stored && b.ManifestFileName == name && b.Status == StackBackupStatus.Succeeded) is { } bundle)
        {
            Backup = await OfAsync(bundle);
            return true;
        }

        var (manifest, error) = await _bundleService.ReadManifestAsync(target, name, ct);
        Problem = error;
        // The number of its environment is that of another MatDock: only the name can be the same place.
        Backup = new Subject(true, manifest?.Name ?? name, manifest?.Volumes.Select(v => v.Name).ToList() ?? [], manifest?.SourceEnvironmentName,
            Environments.FirstOrDefault(e => e.Name == manifest?.SourceEnvironmentName)?.Id, manifest?.CreatedUtc, null, null, TargetId, name);
        return true;

        Subject Of(VolumeBackup b) => new(false, b.VolumeName, [b.VolumeName], b.SourceEnvironmentName, Here(b.SourceEnvironmentId), b.CreateDate, b.SizeBytes,
            b.Id, b.BackupTargetId ?? 0, b.FileName);

        async Task<Subject> OfAsync(StackBackup b) => new(true, b.StackName,
            (await _backupService.GetAllAsync(ct)).Where(v => v.StackBackupId == b.Id).Select(v => v.VolumeName).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            b.EnvironmentName, Here(b.EnvironmentId), b.CreateDate, b.SizeBytes, b.Id, b.BackupTargetId ?? 0, b.ManifestFileName!);
    }

    private async Task<BackupTarget?> TargetAsync() => TargetId > 0 ? await _targetService.GetAsync(TargetId, HttpContext.RequestAborted) : null;

    private Operation StartVolume(long envId)
    {
        var (backup, volume, overwrite, stop) = (Backup, Input.Name, Input.Overwrite, Input.StopContainers);
        return _operations.Start("volume-restore", volume, VolumeBackupsApi.LockKey(envId, volume), async ctx =>
        {
            var ct = ctx.CancellationToken;
            if (await ctx.Services.GetRequiredService<EnvironmentService>().GetAsync(envId, ct) is not { } env)
            {
                return OperationOutcome.Failure("Environment not found.");
            }

            ctx.Log($"==> Restoring {backup.FileName} into {volume} on {env.Name}");
            var service = ctx.Services.GetRequiredService<VolumeBackupService>();
            var result = backup.Record is { } id
                ? await service.RestoreAsync(id, env, volume, overwrite, ct, stop)
                : await service.RestoreFromFileAsync(await StoredAtAsync(ctx, backup.TargetId), backup.FileName, env, volume, overwrite, stop, ct);
            ctx.Log(result.Message);
            return result.Success ? OperationOutcome.Success() : OperationOutcome.Failure(result.Message);
        });
    }

    private async Task<Operation> StartStackAsync(long envId)
    {
        // A copy under another name is refused when there is any stack of that name, so there is none to back up first.
        var (backup, name, overwrite, first) = (Backup, IsOriginal ? Backup.Name : Input.Name, Input.Overwrite || Backup.Volumes.Count == 0, Input.BackupFirst && IsOriginal);
        if (backup.Record is { } id && overwrite)
        {
            return StackOperations.Restore(_operations, envId, (await _bundleService.GetBundleAsync(id, HttpContext.RequestAborted))!, first);
        }

        return _operations.Start("restore", name, StackOperations.LockKey(envId, name), async ctx =>
        {
            var ct = ctx.CancellationToken;
            if (await ctx.Services.GetRequiredService<EnvironmentService>().GetAsync(envId, ct) is not { } env)
            {
                return OperationOutcome.Failure("Environment not found.");
            }

            var target = await StoredAtAsync(ctx, backup.TargetId);
            var service = ctx.Services.GetRequiredService<BundleBackupService>();
            if (first && (await service.BackUpCurrentAsync(env, backup.Name, target, $"Before restoring {backup.FileName}", ctx.Log, ct)).Problem is { } problem)
            {
                return OperationOutcome.Failure(problem);
            }

            ctx.Log($"==> Restoring volumes and compose from {backup.FileName}");
            var (ok, message) = await service.RestoreBundleAsync(target, backup.FileName, env, name, overwrite, ct, log: ctx.Log);
            ctx.Log(message);
            return ok ? OperationOutcome.Success() : OperationOutcome.Failure(message);
        });
    }

    private static async Task<BackupTarget?> StoredAtAsync(OperationContext ctx, long targetId)
        => targetId == 0 ? null
            : await ctx.Services.GetRequiredService<BackupTargetService>().GetAsync(targetId, ctx.CancellationToken)
              ?? throw new InvalidOperationException("The backup target of this backup has been deleted - restore is not possible.");
}
