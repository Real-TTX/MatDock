using MatDock.Core.Backups;
using MatDock.Core.Configuration;
using MatDock.Core.Containers;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Notifications;
using MatDock.Core.Schedules;
using MatDock.Core.Stacks;
using MatDock.Core.Status;
using MatDock.Core.Updates;
using MatDock.Core.Volumes;
using MatDock.Web.Infrastructure;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace MatDock.Web.Pages;

/// <summary>
/// "Is all well?": the key figures, what needs attention (<see cref="AttentionList"/>), then the environments, the apps, who uses the most, what happened
/// and the backups. Everything comes from the last readings of the hosts and from the database, so one slow host does not hold it up.
/// </summary>
public class IndexModel : PageModel
{
    /// <summary>A disk this full is worth a line where no limit was set, in percent.</summary>
    private const int FullDisk = 90;

    private readonly EnvironmentService _environmentService;
    private readonly ScheduleService _scheduleService;
    private readonly BundleBackupService _bundleService;
    private readonly VolumeBackupService _volumeBackupService;
    private readonly BackupJournal _journal;
    private readonly StackService _stacks;
    private readonly DeploymentHistory _deploys;
    private readonly NotificationSettingsService _notifications;
    private readonly AppLaunchpadService _launchpad;
    private readonly HostReadings _readings;
    private readonly UpdateCheckCache _updates;
    private readonly HostUpdateCache _hostUpdates;

    public IndexModel(
        EnvironmentService environmentService,
        ScheduleService scheduleService,
        BundleBackupService bundleService,
        VolumeBackupService volumeBackupService,
        BackupJournal journal,
        StackService stacks,
        DeploymentHistory deploys,
        NotificationSettingsService notifications,
        AppLaunchpadService launchpad,
        HostReadings readings,
        UpdateCheckCache updates,
        HostUpdateCache hostUpdates)
    {
        _environmentService = environmentService;
        _scheduleService = scheduleService;
        _bundleService = bundleService;
        _volumeBackupService = volumeBackupService;
        _journal = journal;
        _stacks = stacks;
        _deploys = deploys;
        _notifications = notifications;
        _launchpad = launchpad;
        _readings = readings;
        _updates = updates;
        _hostUpdates = hostUpdates;
    }

    public long? SelectedEnvId { get; private set; }
    public bool IsAll => SelectedEnvId is null;

    /// <summary>More than one environment in sight: a line says which one it is about.</summary>
    public bool NameEnvironments => Environments.Count > 1;

    // Key figures
    public int OnlineCount { get; private set; }
    public int OfflineCount { get; private set; }
    public int DisabledCount { get; private set; }
    public int RunningContainersTotal { get; private set; }
    public int StacksCount { get; private set; }

    /// <summary>Stacks without a single running container, those that are only paused apart (<see cref="StackHome.IsPaused"/>).</summary>
    public int StacksStopped { get; private set; }
    public int StacksPaused { get; private set; }

    /// <summary>Some environment in sight said which containers it has; without one the figures would claim that there are none.</summary>
    public bool SomeKnown => Environments.Count == 0 || RunningCounts.Values.Any(c => c is not null);

    /// <summary>Every environment in sight did.</summary>
    public bool AllKnown => RunningCounts.Values.All(c => c is not null);

    /// <summary>Stacks and hosts that had something to update at the last look (made by the Updates page, an update rule or a schedule).</summary>
    public int StackUpdates { get; private set; }
    public int HostUpdates { get; private set; }

    /// <summary>Some stack was looked at; else "0 updates" would only mean that nobody looked.</summary>
    public bool UpdatesChecked { get; private set; }

    public IReadOnlyList<AttentionItem> Attention { get; private set; } = [];

    /// <summary>The enabled environments in sight.</summary>
    public List<DockerEnvironment> Environments { get; private set; } = new();
    public Dictionary<long, HostStats> Stats { get; } = new();

    /// <summary>How many containers run on each; null when that is not known.</summary>
    public Dictionary<long, int?> RunningCounts { get; } = new();

    public List<TopContainer> TopContainers { get; private set; } = new();
    public List<EventRow> RecentEvents { get; private set; } = new();

    /// <summary>What to say when there is no event: that nothing happened only when the whole day is known.</summary>
    public string NoEvents { get; private set; } = string.Empty;

    /// <summary>The managed stacks with app metadata, those that run first.</summary>
    public List<AppTile> AppTiles { get; private set; } = new();

    // Backups
    public int BackupCount { get; private set; }
    public long BackupBytes { get; private set; }
    public DateTime? LastBackupUtc { get; private set; }
    public DateTime? NextBackupUtc { get; private set; }
    public bool BackupScheduled { get; private set; }

    /// <summary>The newest run of a backup schedule failed.</summary>
    public bool BackupFailed { get; private set; }

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        var all = await _environmentService.GetAllAsync(ct);

        // Honor the global environment selector; drop a stale selection (deleted/disabled env → "all").
        var selected = EnvSelection.Resolve(HttpContext);
        if (selected is { } sid && !all.Any(e => e.Id == sid && e.IsEnabled))
        {
            EnvSelection.Clear(HttpContext);
            selected = null;
        }

        SelectedEnvId = selected;

        // Only ever reach out to enabled hosts in scope.
        var scope = all.Where(e => selected is null || e.Id == selected).ToList();
        Environments = scope.Where(e => e.IsEnabled).OrderBy(e => e.Name).ToList();
        OnlineCount = Environments.Count(e => e.Status == EnvironmentStatus.Online);
        OfflineCount = Environments.Count(e => e.Status is EnvironmentStatus.Offline or EnvironmentStatus.Error);
        DisabledCount = scope.Count - Environments.Count;

        var containers = await LoadHostDataAsync(ct);
        AppTiles = (await _launchpad.GetTilesAsync(selected, ct)).OrderBy(t => t.Running == 0).ToList(); // reads the same list of containers

        var ids = Environments.Select(e => e.Id).ToHashSet();
        var schedules = (await _scheduleService.GetAllAsync(ct)).Where(s => selected is null || s.EnvironmentId is null || s.EnvironmentId == selected).ToList();
        var bundles = await _bundleService.GetBundlesAsync(selected, ct: ct);
        var limits = await _notifications.GetAsync(ct);
        var attention = new AttentionInput(Environments.Select(e => new AttentionHost(e, Stats[e.Id], containers[e.Id],
            e.AlertDiskPercent is 0 ? null : HostLimits.Of(limits, e).Disk ?? FullDisk)).ToList()) { NameEnvironments = NameEnvironments, SeesStacks = User.IsAdmin() };
        if (User.IsAdmin())
        {
            // What only an administrator may open is not told to others either.
            var stacks = (await _stacks.GetAllAsync(ct)).Where(s => ids.Contains(s.EnvironmentId)).ToList();
            var last = await _deploys.LastAsync(stacks.Select(s => s.Id).ToList(), ct);
            attention = attention with
            {
                Deploys = stacks.Where(s => last.ContainsKey(s.Id)).Select(s => (s, last[s.Id])).ToList(),
                Schedules = schedules.Where(s => s.Enabled).ToList(),
                Backups = bundles.Where(b => ids.Contains(b.EnvironmentId)).ToList(),
                OpenRestores = (await _journal.OpenRestoresAsync(ct)).Where(r => ids.Contains(r.EnvironmentId)).ToList(),
                StackUpdates = StackUpdates,
                HostUpdates = HostUpdates,
            };
        }

        Attention = AttentionList.Build(attention);
        await LoadBackupStatusAsync(selected, schedules, bundles, ct);
    }

    /// <summary>Reads the hosts and returns their containers by environment.</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<DockerContainer>>> LoadHostDataAsync(CancellationToken ct)
    {
        // Every host at once, and per host its three readings at once: the page takes as long as the slowest single answer, not their sum. Load and
        // events come from the last reading while a new one is taken (HostReadings), so a slow host only delays its container list.
        var results = await Task.WhenAll(Environments.Select(async env =>
        {
            var statsTask = _readings.StatsAsync(env, ct);
            var eventsTask = _readings.EventsAsync(env, ct);
            var containersTask = _readings.KnownContainersAsync(env, ct);
            var known = await containersTask;
            return (env, stats: await statsTask, containers: known ?? [], running: known?.Count(c => c.IsRunning), events: await eventsTask);
        }));

        var top = new List<TopContainer>();
        var events = new List<EventRow>();
        foreach (var r in results)
        {
            Stats[r.env.Id] = r.stats;
            RunningCounts[r.env.Id] = r.running;
            RunningContainersTotal += r.running ?? 0;
            if (_hostUpdates.Get(r.env.Id) is { Report: { Error: null } host } && (host.DockerTarget is not null || host.SecurityCount > 0))
            {
                HostUpdates++;
            }

            // The compose projects, managed and discovered.
            foreach (var project in r.containers.Where(c => !string.IsNullOrEmpty(c.Project)).GroupBy(c => c.Project!))
            {
                StacksCount++;
                var paused = StackHome.IsPaused(project.ToList());
                StacksPaused += paused ? 1 : 0;
                StacksStopped += paused || project.Any(c => c.IsRunning) ? 0 : 1;
                UpdatesChecked |= _updates.Plan(r.env.Id, project.Key) is not null;
            }

            top.AddRange(r.containers.Where(c => c.IsRunning).Select(c => new TopContainer(r.env.Name, r.env.Id, c)));

            var there = r.containers.Select(c => c.Id).ToList();
            events.AddRange(EventView.Tell((r.events?.Events ?? []).Where(e => e.Type == "container"))
                .Select(e => new EventRow(r.env.Name, r.env.Id, e, there.Any(id => id.Length > 0 && e.Event.Id.StartsWith(id, StringComparison.Ordinal)))));
        }

        StackUpdates = _updates.PendingStacks(Environments.Select(e => e.Id).ToHashSet());
        TopContainers = top.OrderByDescending(t => t.Container.CpuOfHost ?? -1).ThenByDescending(t => t.Container.MemPercent ?? -1).Take(5).ToList();
        RecentEvents = events.OrderByDescending(e => e.View.Event.TimeUtc).Take(6).ToList();
        NoEvents = results.Max(r => r.events?.SinceUtc) is { } since && since > DateTime.UtcNow - HostEvents.Keep ? $"No events since {since.ToUserStamp()}. Docker keeps only the last {DockerEvents.DaemonKeeps}."
            : results.Any(r => r.events is null) ? "No events could be read yet."
            : "Nothing happened in the last 24 h.";
        return results.ToDictionary(r => r.env.Id, r => r.containers);
    }

    private async Task LoadBackupStatusAsync(long? selected, IReadOnlyList<ScheduledTask> all, IReadOnlyList<StackBackup> bundles, CancellationToken ct)
    {
        // The backup schedules are tasks of the Schedules page (volume backups and stack bundles).
        var schedules = all.Where(InstanceStatusService.IsBackup).ToList();
        var backups = (await _volumeBackupService.GetAllAsync(ct)).Where(b => selected is null || b.SourceEnvironmentId == selected).ToList();

        // A user limited to some environments gets the figures of those only (a schedule for "all environments" is not theirs to see).
        if (await _environmentService.AllowedEnvironmentIdsAsync(ct) is { } allowed)
        {
            schedules = schedules.Where(s => s.EnvironmentId is { } e && allowed.Contains(e)).ToList();
            backups = backups.Where(b => b.SourceEnvironmentId is { } e && allowed.Contains(e)).ToList();
            bundles = bundles.Where(b => allowed.Contains(b.EnvironmentId)).ToList();
        }

        // A bundle stores its volumes as volume backups too, so the archives are the count and size.
        BackupCount = backups.Count;
        BackupBytes = backups.Sum(b => b.SizeBytes);
        LastBackupUtc = backups.Select(b => (DateTime?)b.CreateDate)
            .Concat(bundles.Where(b => b.Status == StackBackupStatus.Succeeded).Select(b => (DateTime?)b.CreateDate)).Max();

        BackupScheduled = schedules.Any(s => s.Enabled);
        NextBackupUtc = schedules.Where(s => s.Enabled && s.Trigger == ScheduleTrigger.Cron).Select(s => s.NextRunAt).Min();
        BackupFailed = schedules.Where(s => s.LastRunAt is not null).MaxBy(s => s.LastRunAt) is { } last
                       && !(last.LastRunOk ?? !last.LastStatus.StartsWithError());
    }

    public sealed record TopContainer(string EnvName, long EnvId, DockerContainer Container);

    /// <param name="Exists">The container is still there, so its name leads to it.</param>
    public sealed record EventRow(string EnvName, long EnvId, EventView View, bool Exists);
}
