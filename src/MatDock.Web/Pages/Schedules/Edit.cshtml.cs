using System.ComponentModel.DataAnnotations;
using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Schedules;
using MatDock.Core.Stacks;
using MatDock.Web.Infrastructure;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Schedules;

public class EditModel : PageModel
{
    private readonly ScheduleService _service;
    private readonly EnvironmentService _environments;
    private readonly BackupTargetService _backupTargets;
    private readonly StackService _stacks;
    private readonly IEnvironmentConnectionService _connection;

    public EditModel(ScheduleService service, EnvironmentService environments, BackupTargetService backupTargets, StackService stacks, IEnvironmentConnectionService connection)
    {
        _stacks = stacks;
        _connection = connection;
        _service = service;
        _environments = environments;
        _backupTargets = backupTargets;
    }

    [BindProperty] public InputModel Input { get; set; } = new();

    public List<DockerEnvironment> Environments { get; private set; } = new();
    public List<BackupTarget> BackupTargets { get; private set; } = new();
    public bool IsEdit => Input.Id is > 0;

    /// <summary>A backup of MatDock itself: a passphrase is stored (the field may stay empty).</summary>
    public bool HasSelfBackupPassphrase { get; private set; }

    /// <summary>Owner of a schedule created through the API (shown as a hint; a save here keeps it).</summary>
    public string? ManagedBy { get; private set; }
    /// <summary>A copy of a sync job's timing: it belongs to the job and cannot be deleted here.</summary>
    public bool IsSyncSchedule { get; private set; }

    /// <summary>The fields of a backup plan the API set on a bundle schedule (a list of stacks, volumes, keep-*): shown, kept as they are on save.</summary>
    public ScheduleOptions? Plan { get; private set; }

    /// <summary>The volumes to tick (<c>Backup</c>), the stacks to tick (start, stop), and the choice of one stack or all (backup, update).</summary>
    public NamePicker VolumePicker { get; private set; } = null!;
    public NamePicker StackPicker { get; private set; } = null!;
    public IReadOnlyList<NamePicker.Choice> StackChoices { get; private set; } = [];

    [TempData] public string? StatusMessage { get; set; }

    public sealed class InputModel
    {
        public long? Id { get; set; }

        [Required(ErrorMessage = "Name is required.")]
        [StringLength(200)]
        public string Name { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;
        public ScheduleTrigger Trigger { get; set; } = ScheduleTrigger.Cron;
        public string? Cron { get; set; } = "0 4 * * *";
        public ScheduleEvent Event { get; set; } = ScheduleEvent.DeployFailed;
        public ScheduleAction Action { get; set; } = ScheduleAction.Summary;
        public long? EnvironmentId { get; set; }
        public bool OptionAll { get; set; }
        public bool OptionIncludeShares { get; set; }
        public List<string> Volumes { get; set; } = [];
        public long? BackupTargetId { get; set; }

        /// <summary>Empty keeps all (stored as 0).</summary>
        [Range(0, int.MaxValue, ErrorMessage = "Enter a number, or nothing.")] public int? RetentionCount { get; set; }
        [Range(0, int.MaxValue, ErrorMessage = "Enter a number, or nothing.")] public int? RetentionDays { get; set; }
        public bool StopContainers { get; set; }
        public bool NotifyOnResult { get; set; }

        /// <summary>Backup and update: the one stack; empty = all.</summary>
        public string? BundleStack { get; set; }

        /// <summary>Start and stop: the stacks.</summary>
        public List<string> Stacks { get; set; } = [];
        public bool UpdateApply { get; set; }
        public bool UpdateBackupFirst { get; set; }
        public bool UpdateRollback { get; set; } = true;
        public string? SelfBackupPassphrase { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(long? id, ScheduleAction? action)
    {
        await LoadAsync();
        if (id is not > 0)
        {
            Input.RetentionCount = 14; // without a limit the disk of the target fills up one day
        }

        // A new schedule for one action, from the page of that action (the backups, the MatDock backup).
        if (id is not > 0 && action is { } wanted && ScheduleView.Actions.Any(g => g.Actions.Contains(wanted)))
        {
            Input.Action = wanted;
            Input.Name = wanted == ScheduleAction.SelfBackup ? "MatDock backup" : ScheduleView.Action(wanted);
            Input.Cron = wanted == ScheduleAction.SelfBackup ? "30 3 * * *" : Input.Cron;
        }

        if (id is > 0)
        {
            var t = await _service.GetAsync(id.Value, HttpContext.RequestAborted);
            if (t is null) { return this.Gone("schedule"); }

            // Sync schedules are managed in the Sync editor (single source of truth for their timing).
            if (t.SourceKind == ScheduleService.SyncSource && t.SourceId is { } sid)
            {
                return Redirect($"/Stacks/SyncJobs/Edit?id={sid}");
            }

            var opt = ScheduleOptions.Parse(t.OptionsJson);
            ManagedBy = t.ManagedBy;
            IsSyncSchedule = t.SourceKind == ScheduleService.SyncSource;
            HasSelfBackupPassphrase = opt.SelfBackupPassphrase is not null;
            Plan = PlanOf(t);
            Input = new InputModel
            {
                Id = t.Id,
                Name = t.Name,
                Enabled = t.Enabled,
                Trigger = t.Trigger,
                Cron = t.Cron ?? "0 4 * * *",
                Event = t.Event,
                Action = t.Action,
                EnvironmentId = t.EnvironmentId,
                OptionAll = opt.All,
                OptionIncludeShares = opt.IncludeShares,
                Volumes = [.. (opt.VolumesCsv ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                BackupTargetId = opt.BackupTargetId,
                RetentionCount = opt.RetentionCount > 0 ? opt.RetentionCount : null,
                RetentionDays = opt.RetentionDays > 0 ? opt.RetentionDays : null,
                StopContainers = opt.StopContainers,
                NotifyOnResult = t.NotifyOnResult,
                BundleStack = opt.BundleStack,
                Stacks = [.. ScheduleService.StackNames(opt.BundleStack)],
                UpdateApply = opt.UpdateApply,
                UpdateBackupFirst = opt.UpdateBackupFirst,
                UpdateRollback = opt.UpdateRollback,
            };
        }

        await LoadNamesAsync();
        return Page();
    }

    /// <summary>The volumes or stacks of an environment that was chosen in the form, those already chosen ticked.</summary>
    public async Task<IActionResult> OnGetNamesAsync(string kind, long? environmentId, string[] names) => kind switch
    {
        "volumes" => Partial("_NamePicker", await VolumesAsync(environmentId, names)),
        "stacks" => Partial("_NamePicker", await StacksAsync(environmentId, names)),
        "stack" => Partial("_StackChoice", ("Input_BundleStack", (await StacksAsync(environmentId, names)).Choices)),
        _ => NotFound(),
    };

    public async Task<IActionResult> OnPostSaveAsync()
    {
        await LoadAsync();
        Check();
        if (!ModelState.IsValid)
        {
            await LoadNamesAsync();
            return Page();
        }

        var input = ToInput();
        if (IsEdit)
        {
            var (ok, message) = await _service.UpdateAsync(Input.Id!.Value, input, HttpContext.RequestAborted);
            if (!ok) { return await FailedAsync(message); }
        }
        else
        {
            var (ok, message, _) = await _service.CreateAsync(input, HttpContext.RequestAborted);
            if (!ok) { return await FailedAsync(message); }
        }

        StatusMessage = "Schedule saved.";
        return RedirectToPage("Index");

        async Task<IActionResult> FailedAsync(string message)
        {
            ModelState.AddModelError(string.Empty, message);
            await LoadNamesAsync();
            return Page();
        }
    }

    /// <summary>What the service would refuse, said at the field it is about.</summary>
    private void Check()
    {
        void Error(string field, string message) => ModelState.AddModelError($"Input.{field}", message);

        if (Input.Trigger == ScheduleTrigger.Cron && !CronSchedule.IsValid(Input.Cron))
        {
            Error(nameof(Input.Cron), "Choose a valid time.");
        }

        switch (Input.Action)
        {
            case ScheduleAction.Backup:
                if (Input.EnvironmentId is not > 0)
                {
                    Error(nameof(Input.EnvironmentId), "Choose an environment.");
                }
                else if (Input.Volumes.Count == 0)
                {
                    Error(nameof(Input.Volumes), "Choose at least one volume.");
                }

                break;
            case ScheduleAction.StartStacks or ScheduleAction.StopStacks when Input.Stacks.Count == 0:
                Error(nameof(Input.Stacks), "Choose at least one stack.");
                break;
            case ScheduleAction.Notify when Input.Trigger != ScheduleTrigger.Event:
                Error(nameof(Input.Trigger), "Choose Event: a notification is sent for one.");
                break;
            case ScheduleAction.SelfBackup:
                var problem = string.IsNullOrEmpty(Input.SelfBackupPassphrase)
                    ? HasSelfBackupPassphrase ? null : "Enter a passphrase."
                    : SelfBackupService.PassphraseProblem(Input.SelfBackupPassphrase);
                if (problem is not null)
                {
                    Error(nameof(Input.SelfBackupPassphrase), problem);
                }

                break;
        }
    }

    private async Task LoadNamesAsync()
    {
        // The volumes are asked over SSH: only when they are what is shown; the page reads them when the action changes to it.
        VolumePicker = Input.Action == ScheduleAction.Backup ? await VolumesAsync(Input.EnvironmentId, Input.Volumes) : new NamePicker("Input.Volumes", "volume", "volume", []);
        StackPicker = await StacksAsync(Input.EnvironmentId, Input.Stacks);
        StackChoices = (await StacksAsync(Input.EnvironmentId, Input.BundleStack is { Length: > 0 } one ? [one] : [])).Choices;
    }

    private async Task<NamePicker> VolumesAsync(long? environmentId, IReadOnlyList<string> chosen)
    {
        IReadOnlyList<string>? there = null;
        string? error = null;
        var env = environmentId is > 0 ? await _environments.GetAsync(environmentId.Value, HttpContext.RequestAborted) : null;
        if (env is not null)
        {
            try
            {
                there = (await _connection.ListVolumesAsync(_environments.BuildSettings(env), HttpContext.RequestAborted)).Select(v => v.Name).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = $"The volumes could not be read: {ex.Message}";
            }
        }

        return new NamePicker("Input.Volumes", "volume", "volume", NamePicker.From(there, chosen), error, env is null ? "Choose an environment first." : "No volumes on this environment.");
    }

    private async Task<NamePicker> StacksAsync(long? environmentId, IReadOnlyList<string> chosen)
    {
        var there = (await _stacks.GetAllAsync(HttpContext.RequestAborted)).Where(s => environmentId is not > 0 || s.EnvironmentId == environmentId).Select(s => s.Name);
        return new NamePicker("Input.Stacks", "stack", "layers", NamePicker.From(there, chosen), Empty: environmentId is > 0 ? "No stacks on this environment." : "No stacks yet.");
    }

    public async Task<IActionResult> OnPostRunNowAsync()
    {
        if (Input.Id is > 0)
        {
            StatusMessage = await _service.RunNowAsync(Input.Id.Value, HttpContext.RequestAborted);
        }
        return RedirectToPage("Index");
    }

    private async Task LoadAsync()
    {
        var ct = HttpContext.RequestAborted;
        Environments = await _environments.GetAllAsync(ct);
        BackupTargets = await _backupTargets.GetAllAsync(ct);
        if (Input.Id is > 0)
        {
            var task = await _service.GetAsync(Input.Id.Value, ct);
            ManagedBy = task?.ManagedBy;
            IsSyncSchedule = task?.SourceKind == ScheduleService.SyncSource;
            HasSelfBackupPassphrase = ScheduleOptions.Parse(task?.OptionsJson).SelfBackupPassphrase is not null;
            Plan = PlanOf(task);
        }
    }

    private ScheduleInput ToInput() => new()
    {
        Id = Input.Id ?? 0,
        Name = Input.Name,
        Enabled = Input.Enabled,
        Trigger = Input.Trigger,
        Cron = Input.Cron,
        Event = Input.Event,
        Action = Input.Action,
        EnvironmentId = Input.EnvironmentId,
        OptionAll = Input.OptionAll,
        OptionIncludeShares = Input.OptionIncludeShares,
        VolumesCsv = string.Join('\n', Input.Volumes),
        BackupTargetId = Input.BackupTargetId,
        RetentionCount = Input.RetentionCount ?? 0,
        RetentionDays = Input.RetentionDays ?? 0,
        StopContainers = Input.StopContainers,
        NotifyOnResult = Input.NotifyOnResult,
        BundleStack = Input.Action is ScheduleAction.StartStacks or ScheduleAction.StopStacks ? string.Join(", ", Input.Stacks) : Input.BundleStack,
        UpdateApply = Input.UpdateApply,
        UpdateBackupFirst = Input.UpdateBackupFirst,
        UpdateRollback = Input.UpdateRollback,
        SelfBackupPassphrase = Input.SelfBackupPassphrase,
    };

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        // The timing of a sync job belongs to the job: deleting its copy here would leave the job without a schedule.
        if ((await _service.GetAsync(id, HttpContext.RequestAborted))?.SourceKind == ScheduleService.SyncSource)
        {
            StatusMessage = "This schedule belongs to a sync job; edit the job instead.";
            TempData["IsError"] = true;
            return RedirectToPage("Index");
        }

        await _service.DeleteAsync(id, HttpContext.RequestAborted);
        StatusMessage = "Schedule deleted.";
        return RedirectToPage("Index");
    }

    /// <summary>The plan fields of a bundle schedule when the API set one of them, else null.</summary>
    private static ScheduleOptions? PlanOf(MatDock.Core.Entities.ScheduledTask? task)
    {
        if (task is not { Action: ScheduleAction.BundleBackup })
        {
            return null;
        }

        var o = ScheduleOptions.Parse(task.OptionsJson);
        return o.BundleStacks is not null || o.BundleVolumes is { Count: > 0 } || o.KeepDaily > 0 || o.KeepWeekly > 0 || o.KeepMonthly > 0 ? o : null;
    }
}
