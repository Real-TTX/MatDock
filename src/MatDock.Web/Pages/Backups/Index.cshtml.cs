using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Schedules;
using MatDock.Core.Stacks;
using MatDock.Core.Status;
using MatDock.Core.Volumes;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Backups;

/// <summary>Am I covered? When the last good backup was, when the next one runs, what failed; then every backup: a stack with its volumes, or a volume alone.</summary>
public class IndexModel : PageModel
{
    private const int PageSize = 25;
    private static readonly StringComparison Ic = StringComparison.OrdinalIgnoreCase;

    private readonly VolumeBackupService _backupService;
    private readonly BundleBackupService _bundleService;
    private readonly BackupJournal _journal;
    private readonly EnvironmentService _environments;
    private readonly StackService _stacks;
    private readonly ScheduleService _schedules;
    private readonly BackupTargetService _targets;
    private readonly IServiceScopeFactory _scopes;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<IndexModel> _logger;

    public IndexModel(VolumeBackupService backupService, BundleBackupService bundleService, BackupJournal journal, EnvironmentService environments, StackService stacks,
        ScheduleService schedules, BackupTargetService targets, ScheduleRuns runs, IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger<IndexModel> logger)
    {
        _backupService = backupService;
        _bundleService = bundleService;
        _journal = journal;
        _environments = environments;
        _stacks = stacks;
        _schedules = schedules;
        _targets = targets;
        Runs = runs;
        _scopes = scopes;
        _lifetime = lifetime;
        _logger = logger;
    }

    /// <summary>A line of the list: the backup of a stack with the archives of its volumes, or the backup of one volume.</summary>
    public sealed record Entry(StackBackup? Stack, IReadOnlyList<VolumeBackup> Volumes)
    {
        public string Name => Stack?.StackName ?? Volumes[0].VolumeName;
        public string Environment => Stack?.EnvironmentName ?? Volumes[0].SourceEnvironmentName;
        public DateTime CreatedUtc => Stack?.CreateDate ?? Volumes[0].CreateDate;
    }

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Volume { get; set; }

    /// <summary>Filter by source environment name; empty = all.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Env { get; set; }

    [BindProperty(SupportsGet = true, Name = PaginationModel.PageParameter)]
    public int PageNumber { get; set; } = 1;

    public IReadOnlyList<Entry> Items { get; private set; } = [];
    public PaginationModel Pagination { get; private set; } = new();
    public ToolbarModel Toolbar { get; private set; } = null!;

    // Am I covered?
    public DateTime? LastBackupUtc { get; private set; }

    /// <summary>The newest run ended with an error, so the last backup is older than it should be.</summary>
    public bool LastFailed { get; private set; }
    public DateTime? NextRunUtc { get; private set; }
    public int FailedLately { get; private set; }

    /// <summary>The managed stacks that no stack backup holds.</summary>
    public int StacksWithout { get; private set; }

    /// <summary>A backup schedule is on.</summary>
    public bool Scheduled { get; private set; }

    /// <summary>Restores that were cut off and whose data from before is not back yet.</summary>
    public IReadOnlyList<(string Environment, string Volume)> OpenRestores { get; private set; } = [];

    public ScheduleRuns Runs { get; }

    /// <summary>The schedules that back something up (volumes, stacks, MatDock itself): what, where, when, how it went, and the one running now.</summary>
    public List<ScheduledTask> Jobs { get; private set; } = new();

    public Dictionary<long, string> JobEnvNames { get; private set; } = new();

    public Dictionary<long, string> TargetNames { get; private set; } = new();

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Jobs = (await _schedules.GetAllAsync(ct))
            .Where(t => InstanceStatusService.IsBackup(t) || t.Action == ScheduleAction.SelfBackup)
            .OrderByDescending(t => Runs.Of(t.Id) is not null).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        JobEnvNames = (await _environments.GetAllAsync(ct)).ToDictionary(e => e.Id, e => e.Name);
        TargetNames = (await _targets.GetAllAsync(ct)).ToDictionary(t => t.Id, t => t.Name);
        OpenRestores = (await _journal.OpenRestoresAsync(ct)).Select(r => (JobEnvNames.GetValueOrDefault(r.EnvironmentId) ?? $"environment {r.EnvironmentId}", r.Volume)).ToList();

        var archives = await _backupService.GetAllAsync(ct);
        var bundles = await _bundleService.GetBundlesAsync(ct: ct);
        Summarize(archives, bundles, await _stacks.GetAllAsync(ct));

        var volumesOf = archives.Where(a => a.StackBackupId is not null).ToLookup(a => a.StackBackupId!.Value);
        var known = bundles.Select(b => b.Id).ToHashSet();
        var all = bundles.Select(b => new Entry(b, volumesOf[b.Id].OrderBy(v => v.VolumeName, StringComparer.OrdinalIgnoreCase).ToList()))
            .Concat(archives.Where(a => a.StackBackupId is not { } id || !known.Contains(id)).Select(a => new Entry(null, [a])))
            .OrderByDescending(e => e.CreatedUtc).ToList();

        var q = Q?.Trim();
        var matching = all
            .Where(e => string.IsNullOrWhiteSpace(Volume) || e.Volumes.Any(v => v.VolumeName.Equals(Volume, Ic)))
            .Where(e => string.IsNullOrWhiteSpace(Env) || e.Environment.Equals(Env, Ic))
            .Where(e => string.IsNullOrEmpty(q) || e.Name.Contains(q, Ic) || e.Environment.Contains(q, Ic) || e.Volumes.Any(v => v.VolumeName.Contains(q, Ic)))
            .ToList();
        Pagination = new PaginationModel { Page = PageNumber, PageSize = PageSize, TotalItems = matching.Count };
        Pagination.Normalize();
        Items = matching.Skip((Pagination.Page - 1) * PageSize).Take(PageSize).ToList();
        Toolbar = new ToolbarModel(HttpContext)
        {
            Id = "backups",
            Noun = "backup",
            Search = Q,
            Filters =
            [
                // Set by the link of a volume ("its backups"); the chip says so and takes it away.
                new("Volume", "Volume", [], Volume) { LinkOnly = true },
                new("Env", "Environment", all.Select(e => e.Environment).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).Select(n => new FilterOption(n, n)).ToList(), Env),
            ],
            Total = all.Count,
            Matching = matching.Count,
        };
    }

    /// <summary>A volume that was looked for stands inside its stack: the group is drawn open then.</summary>
    public bool IsOpen(Entry entry) => !string.IsNullOrWhiteSpace(Volume)
        || (!string.IsNullOrWhiteSpace(Q) && !entry.Name.Contains(Q.Trim(), Ic) && entry.Volumes.Any(v => v.VolumeName.Contains(Q.Trim(), Ic)));

    private void Summarize(IReadOnlyList<VolumeBackup> archives, IReadOnlyList<StackBackup> bundles, IReadOnlyList<Stack> stacks)
    {
        var good = bundles.Where(b => b.Status == StackBackupStatus.Succeeded).ToList();
        LastBackupUtc = good.Select(b => (DateTime?)b.CreateDate).Concat(archives.Where(a => a.StackBackupId is null).Select(a => (DateTime?)a.CreateDate)).Max();

        // A schedule that failed without the record of a stack (its target cannot be reached, a volume that is gone) counts as well.
        var failed = bundles.Where(b => b.Status == StackBackupStatus.Failed).ToList();
        var recorded = failed.Select(b => b.ScheduledTaskId).ToHashSet();
        var jobs = Jobs.Where(InstanceStatusService.IsBackup).ToList();
        var failures = failed.Select(b => b.CreateDate)
            .Concat(jobs.Where(j => !recorded.Contains(j.Id) && j.LastRunAt is not null && StatusView.Schedule(j, null).IsProblem).Select(j => j.LastRunAt!.Value)).ToList();
        LastFailed = failures.Count > 0 && failures.Max() > (LastBackupUtc ?? DateTime.MinValue);
        FailedLately = failures.Count(f => f > DateTime.UtcNow.AddDays(-7));

        Scheduled = jobs.Any(j => j.Enabled);
        NextRunUtc = jobs.Where(j => j.Enabled && j.Trigger == ScheduleTrigger.Cron).Select(j => j.NextRunAt).Min();
        var covered = good.Select(b => (b.EnvironmentId, b.StackName.ToLowerInvariant())).ToHashSet();
        StacksWithout = stacks.Count(s => JobEnvNames.ContainsKey(s.EnvironmentId) && !covered.Contains((s.EnvironmentId, s.Name.ToLowerInvariant())));
    }

    /// <summary>An archive of a volume as a tar.</summary>
    public async Task<IActionResult> OnGetDownloadAsync(long id)
    {
        if (await _backupService.GetAsync(id, HttpContext.RequestAborted) is not { } backup)
        {
            return NotFound();
        }

        try
        {
            return File(await _backupService.OpenArchiveAsync(backup, HttpContext.RequestAborted), "application/x-tar", backup.FileName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "The archive of backup {Id} could not be read.", id);
            StatusMessage = $"The archive could not be read: {ex.Message}";
            IsError = true;
            return RedirectToPage();
        }
    }

    /// <summary>A stack backup as one tar: what it says about itself and the archives of its volumes.</summary>
    public async Task<IActionResult> OnGetDownloadBundleAsync(long id)
    {
        if (await _bundleService.GetBundleAsync(id, HttpContext.RequestAborted) is not { Status: StackBackupStatus.Succeeded, ManifestFileName: not null } record)
        {
            return NotFound();
        }

        return new PushStream("application/x-tar", $"{record.StackName}_{record.CreateDate:yyyyMMddHHmmss}.mdbundle.tar",
            (output, ct) => _bundleService.WriteBundleTarAsync(record, output, ct));
    }

    /// <summary>A download that is written while it is sent: nobody knows its size before.</summary>
    private sealed class PushStream(string contentType, string fileName, Func<Stream, CancellationToken, Task> write) : FileResult(contentType)
    {
        public override Task ExecuteResultAsync(ActionContext context)
            => Results.Stream(stream => write(stream, context.HttpContext.RequestAborted), ContentType, fileName).ExecuteAsync(context.HttpContext);
    }

    public async Task<IActionResult> OnPostDeleteBundleAsync(long id)
    {
        var (found, error) = await _bundleService.DeleteBundleAsync(id, HttpContext.RequestAborted);
        StatusMessage = !found ? "Backup not found." : error ?? "Stack backup deleted.";
        IsError = !found || error is not null;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        var deleted = await _backupService.DeleteAsync(id, HttpContext.RequestAborted);
        StatusMessage = deleted ? "Backup deleted." : "Backup not found.";
        IsError = !deleted;
        return RedirectToPage();
    }

    public IActionResult OnPostRunJob(long id)
    {
        var started = ScheduleView.StartNow(_scopes, Runs, id, _lifetime.ApplicationStopping, _logger);
        StatusMessage = started ? "Backup started. The list shows it running." : "It runs already.";
        IsError = !started;
        return RedirectToPage();
    }

    public IActionResult OnPostCancelJob(long id)
    {
        var cancelled = Runs.Cancel(id);
        StatusMessage = cancelled ? "Cancelling: the backup stops at its next step." : "It does not run (any more).";
        IsError = !cancelled;
        return RedirectToPage();
    }
}
