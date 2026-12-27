using System.Text;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Notifications;
using MatDock.Core.Sync;
using MatDock.Core.Volumes;
using Microsoft.EntityFrameworkCore;

namespace MatDock.Core.Schedules;

/// <summary>Shared helper: resolves the environments a task targets (one, or all enabled).</summary>
public abstract class ScheduleActionBase
{
    protected readonly EnvironmentService Environments;
    protected readonly IEnvironmentConnectionService Connection;

    protected ScheduleActionBase(EnvironmentService environments, IEnvironmentConnectionService connection)
    {
        Environments = environments;
        Connection = connection;
    }

    protected async Task<IReadOnlyList<DockerEnvironment>> TargetsAsync(ScheduledTask task, CancellationToken ct)
    {
        if (task.EnvironmentId is > 0)
        {
            var env = await Environments.GetAsync(task.EnvironmentId.Value, ct);
            return env is { IsEnabled: true } ? new[] { env } : Array.Empty<DockerEnvironment>();
        }

        return await Environments.GetEnabledAsync(ct);
    }
}

/// <summary>Removes unused volumes (local by default; network shares only when opted in) per target environment.</summary>
public sealed class PruneVolumesAction : ScheduleActionBase, IScheduleAction
{
    public PruneVolumesAction(EnvironmentService e, IEnvironmentConnectionService c) : base(e, c) { }

    public ScheduleAction Type => ScheduleAction.PruneVolumes;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);
        var envs = await TargetsAsync(task, ct);
        if (envs.Count == 0) { return (false, "No target environment."); }

        var removed = 0; var errors = new List<string>();
        foreach (var env in envs)
        {
            try
            {
                var settings = Environments.BuildSettings(env);
                var unused = await Connection.ListUnusedVolumesDetailedAsync(settings, ct);
                var names = unused.Where(u => opt.IncludeShares || !u.IsNetworkShare).Select(u => u.Name).ToList();
                if (names.Count > 0)
                {
                    var result = await Connection.RemoveVolumesAsync(settings, names, ct);
                    removed += result.Removed;
                }
            }
            catch (Exception ex) { errors.Add($"{env.Name}: {ex.Message}"); }
        }

        return Result($"Pruned {removed} volume(s) across {envs.Count} environment(s).", errors);
    }

    internal static (bool, string) Result(string summary, List<string> errors)
        => errors.Count == 0 ? (true, summary) : (false, summary + " Errors: " + string.Join("; ", errors));
}

/// <summary>Prunes dangling (or all unused) images per target environment.</summary>
public sealed class PruneImagesAction : ScheduleActionBase, IScheduleAction
{
    public PruneImagesAction(EnvironmentService e, IEnvironmentConnectionService c) : base(e, c) { }

    public ScheduleAction Type => ScheduleAction.PruneImages;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);
        var envs = await TargetsAsync(task, ct);
        if (envs.Count == 0) { return (false, "No target environment."); }

        var removed = 0; var errors = new List<string>(); var reclaimed = new List<string>();
        foreach (var env in envs)
        {
            try
            {
                var result = await Connection.PruneImagesAsync(Environments.BuildSettings(env), opt.All, ct);
                if (result.Success)
                {
                    removed += result.Removed;
                    if (!string.IsNullOrEmpty(result.Reclaimed)) { reclaimed.Add(result.Reclaimed); }
                }
                else { errors.Add($"{env.Name}: {result.Detail}"); }
            }
            catch (Exception ex) { errors.Add($"{env.Name}: {ex.Message}"); }
        }

        var freed = reclaimed.Count > 0 ? $", freed {string.Join(" + ", reclaimed)}" : "";
        return PruneVolumesAction.Result($"Pruned {removed} image(s){freed} across {envs.Count} environment(s).", errors);
    }
}

/// <summary>Prunes unused custom networks per target environment.</summary>
public sealed class PruneNetworksAction : ScheduleActionBase, IScheduleAction
{
    public PruneNetworksAction(EnvironmentService e, IEnvironmentConnectionService c) : base(e, c) { }

    public ScheduleAction Type => ScheduleAction.PruneNetworks;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var envs = await TargetsAsync(task, ct);
        if (envs.Count == 0) { return (false, "No target environment."); }

        var removed = 0; var errors = new List<string>();
        foreach (var env in envs)
        {
            try
            {
                var result = await Connection.PruneNetworksAsync(Environments.BuildSettings(env), ct);
                if (result.Success) { removed += result.Removed; }
                else { errors.Add($"{env.Name}: {result.Detail}"); }
            }
            catch (Exception ex) { errors.Add($"{env.Name}: {ex.Message}"); }
        }

        return PruneVolumesAction.Result($"Pruned {removed} network(s) across {envs.Count} environment(s).", errors);
    }
}

/// <summary>Sends a status summary (per-environment running/CPU/RAM/Disk) via the notification channels.</summary>
public sealed class SummaryAction : ScheduleActionBase, IScheduleAction
{
    private readonly INotificationService _notifications;

    public SummaryAction(EnvironmentService e, IEnvironmentConnectionService c, INotificationService notifications) : base(e, c)
        => _notifications = notifications;

    public ScheduleAction Type => ScheduleAction.Summary;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var envs = await TargetsAsync(task, ct);
        var sb = new StringBuilder();
        sb.AppendLine($"MatDock status summary — {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine();

        foreach (var env in envs)
        {
            try
            {
                var st = await Connection.GetHostStatsAsync(Environments.BuildSettings(env), ct);
                sb.AppendLine($"- {env.Name}: {st.RunningContainers ?? 0} running · CPU {st.CpuPercent:0}% · RAM {st.MemPercent:0}% · Disk {st.DiskPercent:0}%");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"- {env.Name}: unreachable ({ex.Message})");
            }
        }

        var (ok, message) = await _notifications.NotifyAsync("MatDock status summary", sb.ToString(), ct);
        return ok ? (true, $"Summary sent for {envs.Count} environment(s).") : (false, message);
    }
}

/// <summary>Checks target environments (reachability + disk/RAM thresholds) and sends an alert on problems.</summary>
public sealed class HealthAlertAction : ScheduleActionBase, IScheduleAction
{
    private const int ThresholdPercent = 90;

    private readonly INotificationService _notifications;

    public HealthAlertAction(EnvironmentService e, IEnvironmentConnectionService c, INotificationService notifications) : base(e, c)
        => _notifications = notifications;

    public ScheduleAction Type => ScheduleAction.HealthAlert;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var envs = await TargetsAsync(task, ct);
        var problems = new List<string>();

        foreach (var env in envs)
        {
            try
            {
                var st = await Connection.GetHostStatsAsync(Environments.BuildSettings(env), ct);
                if (st.DiskPercent >= ThresholdPercent) { problems.Add($"{env.Name}: disk {st.DiskPercent:0}%"); }
                if (st.MemPercent >= ThresholdPercent) { problems.Add($"{env.Name}: RAM {st.MemPercent:0}%"); }
            }
            catch (Exception ex)
            {
                problems.Add($"{env.Name}: unreachable ({ex.Message})");
            }
        }

        if (problems.Count == 0)
        {
            return (true, $"All {envs.Count} environment(s) healthy.");
        }

        var body = "MatDock health alert:\n\n- " + string.Join("\n- ", problems);
        await _notifications.NotifyAsync("MatDock health alert", body, ct);
        return (false, $"{problems.Count} problem(s): {string.Join("; ", problems)}");
    }
}

/// <summary>Backs up the configured volumes of the target environment (self-contained: volumes/target/
/// retention live in the task options) and prunes this task's own archives by retention.</summary>
public sealed class BackupAction : IScheduleAction
{
    private readonly MatDockDbContext _db;
    private readonly EnvironmentService _environments;
    private readonly VolumeBackupService _backup;

    public BackupAction(MatDockDbContext db, EnvironmentService environments, VolumeBackupService backup)
    {
        _db = db;
        _environments = environments;
        _backup = backup;
    }

    public ScheduleAction Type => ScheduleAction.Backup;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        if (task.EnvironmentId is not > 0)
        {
            return (false, "No environment selected for backup.");
        }

        var env = await _environments.GetAsync(task.EnvironmentId.Value, ct);
        if (env is null || !env.IsEnabled)
        {
            return (false, "Environment not available (disabled or deleted).");
        }

        var opt = ScheduleOptions.Parse(task.OptionsJson);
        var volumes = (opt.VolumesCsv ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (volumes.Count == 0)
        {
            return (false, "No volumes selected.");
        }

        BackupTarget? target = null;
        if (opt.BackupTargetId is { } tid)
        {
            target = await _db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == tid, ct);
            if (target is null)
            {
                return (false, "Backup target has been deleted.");
            }
        }

        var ok = 0;
        var failures = new List<string>();
        var skipped = new List<string>();
        foreach (var volume in volumes)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _backup.BackupAsync(env, volume, target, scheduleId: null, ct,
                stopContainers: opt.StopContainers, scheduledTaskId: task.Id, skipDataElsewhere: true);
            if (result.Skipped)
            {
                skipped.Add(volume);
            }
            else if (result.Success)
            {
                ok++;
                await ApplyRetentionAsync(task.Id, volume, opt, ct);
                if (result.AppDown is { } down)
                {
                    failures.Add($"{volume}: {down}");
                }
            }
            else
            {
                failures.Add($"{volume}: {result.Message}");
            }
        }

        var summary = $"{ok}/{volumes.Count - skipped.Count} volumes backed up";
        if (skipped.Count > 0)
        {
            summary += $" (left out, data on a share or host folder: {string.Join(", ", skipped)})";
        }
        if (failures.Count > 0)
        {
            summary += " – " + string.Join("; ", failures.Take(3));
        }
        return (failures.Count == 0, summary);
    }

    private async Task ApplyRetentionAsync(long taskId, string volume, ScheduleOptions opt, CancellationToken ct)
    {
        if (opt.RetentionCount <= 0 && opt.RetentionDays <= 0)
        {
            return;
        }

        var backups = await _db.VolumeBackups
            .Where(b => b.ScheduledTaskId == taskId && b.VolumeName == volume)
            .OrderByDescending(b => b.CreateDate)
            .ToListAsync(ct);

        var toDelete = new HashSet<long>();
        if (opt.RetentionCount > 0 && backups.Count > opt.RetentionCount)
        {
            foreach (var old in backups.Skip(opt.RetentionCount)) { toDelete.Add(old.Id); }
        }
        if (opt.RetentionDays > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-opt.RetentionDays);
            foreach (var old in backups.Where(b => b.CreateDate < cutoff)) { toDelete.Add(old.Id); }
        }

        foreach (var id in toDelete)
        {
            await _backup.DeleteAsync(id, ct);
        }
    }
}

/// <summary>
/// Backs up whole stacks as bundles (volumes + compose + .env + image references): the stack named in the options,
/// or every managed stack of the task's owner (<see cref="ScheduledTask.ManagedBy"/>; all managed stacks when it has
/// none), in the target environment(s). Afterwards retention keeps the newest scheduled bundles of this task per stack.
/// Stacks without containers on the host are skipped.
/// </summary>
public sealed class BundleBackupAction : IScheduleAction
{
    private readonly MatDockDbContext _db;
    private readonly EnvironmentService _environments;
    private readonly Stacks.StackService _stacks;
    private readonly Containers.ContainerService _containers;
    private readonly Backups.BundleBackupService _bundles;
    private readonly VolumeBackupService _volumes;

    public BundleBackupAction(MatDockDbContext db, EnvironmentService environments, Stacks.StackService stacks,
        Containers.ContainerService containers, Backups.BundleBackupService bundles, VolumeBackupService volumes)
    {
        _db = db;
        _environments = environments;
        _stacks = stacks;
        _containers = containers;
        _bundles = bundles;
        _volumes = volumes;
    }

    public ScheduleAction Type => ScheduleAction.BundleBackup;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);

        IReadOnlyList<DockerEnvironment> envs;
        if (task.EnvironmentId is > 0)
        {
            var env = await _environments.GetAsync(task.EnvironmentId.Value, ct);
            envs = env is { IsEnabled: true } ? new[] { env } : Array.Empty<DockerEnvironment>();
        }
        else
        {
            envs = await _environments.GetEnabledAsync(ct);
        }

        if (envs.Count == 0)
        {
            return (false, "No target environment.");
        }

        BackupTarget? target = null;
        if (opt.BackupTargetId is { } tid)
        {
            target = await _db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == tid, ct);
            if (target is null)
            {
                return (false, "Backup target has been deleted.");
            }
        }

        var policy = PolicyOf(task, opt);
        var managed = await _stacks.GetAllAsync(ct);
        int created = 0, skipped = 0, pruned = 0, volumesOk = 0, volumesSkipped = 0;
        long bytes = 0;
        var failures = new List<string>();
        var volumeNames = opt.BundleVolumes ?? [];
        foreach (var env in envs)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<string> names = opt.BundleStacks is { } list ? list
                : string.IsNullOrWhiteSpace(opt.BundleStack) ? SelectStacks(managed, env.Id, task.ManagedBy)
                : new[] { opt.BundleStack.Trim() };
            if (names.Count > 0)
            {
                HashSet<string> projects;
                try
                {
                    var live = await _containers.ListAsync(env, ct, includeStats: false);
                    projects = live.Where(c => !string.IsNullOrEmpty(c.Project)).Select(c => c.Project!).ToHashSet(StringComparer.Ordinal);
                }
                catch (Exception ex)
                {
                    failures.Add($"{env.Name}: {ex.Message}");
                    continue;
                }

                foreach (var name in names)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!projects.Contains(name))
                    {
                        skipped++;
                        continue;
                    }

                    var result = await _bundles.CreateBundleAsync(env, name, target, opt.StopContainers,
                        StackBackupKind.Scheduled, $"Schedule '{task.Name}'", task.Id, ct);
                    if (result.Ok)
                    {
                        created++;
                        if (result.BackupId is { } bundleId && await _bundles.GetBundleAsync(bundleId, ct) is { } bundle)
                        {
                            bytes += bundle.SizeBytes;
                        }

                        pruned += await _bundles.ApplyRetentionAsync(task.Id, env.Id, name, policy, ct);
                    }
                    else
                    {
                        failures.Add($"{name}: {result.Message}");
                    }

                    // A good backup, but the app is down: that has to be told like a failure.
                    if (result is { Ok: true, AppDown: { } down })
                    {
                        failures.Add($"{name}: {down}");
                    }
                }
            }

            // The volumes of the plan, each alone (a volume archive of this schedule), after the stacks.
            foreach (var volume in volumeNames)
            {
                ct.ThrowIfCancellationRequested();
                var result = await _volumes.BackupAsync(env, volume, target, scheduleId: null, ct,
                    stopContainers: opt.StopContainers, scheduledTaskId: task.Id, skipDataElsewhere: true);
                if (result.Skipped)
                {
                    volumesSkipped++;
                }
                else if (result.Success)
                {
                    volumesOk++;
                    bytes += result.BytesTransferred;
                    pruned += await ApplyVolumeRetentionAsync(task.Id, env.Id, volume, policy, ct);
                }
                else
                {
                    failures.Add($"{volume}: {result.Message}");
                }

                if (result is { Success: true, AppDown: { } down })
                {
                    failures.Add($"{volume}: {down}");
                }
            }
        }

        task.LastRunBytes = bytes;
        if (created == 0 && failures.Count == 0 && opt.BundleStacks is null && volumeNames.Count == 0 && !string.IsNullOrWhiteSpace(opt.BundleStack))
        {
            return (false, $"Stack '{opt.BundleStack}' has no containers in the target environment(s); nothing was backed up.");
        }

        var summary = $"{created} stack bundle(s) created";
        if (skipped > 0) { summary += $", {skipped} skipped (no containers)"; }
        if (volumeNames.Count > 0) { summary += $", {volumesOk} volume(s) backed up"; }
        if (volumesSkipped > 0) { summary += $", {volumesSkipped} volume(s) left out (data on a share or host folder)"; }
        if (pruned > 0) { summary += $", {pruned} old backup(s) removed by retention"; }
        if (failures.Count > 0) { summary += " – " + string.Join("; ", failures.Take(3)); }
        return (failures.Count == 0, summary + ".");
    }

    /// <summary>The retention of a bundle schedule: its keep-* numbers in the zone of its cron.</summary>
    public static Backups.RetentionPolicy PolicyOf(ScheduledTask task, ScheduleOptions opt)
        => new(opt.RetentionCount, opt.KeepDaily, opt.KeepWeekly, opt.KeepMonthly, opt.RetentionDays, Backups.BackupRetention.ZoneOf(task.Cron));

    /// <summary>Retention of this schedule's own archives of one volume (not those of its bundles). Returns how many were deleted.</summary>
    private async Task<int> ApplyVolumeRetentionAsync(long taskId, long environmentId, string volume, Backups.RetentionPolicy policy, CancellationToken ct)
    {
        var archives = await _db.VolumeBackups.AsNoTracking()
            .Where(b => b.ScheduledTaskId == taskId && b.StackBackupId == null && b.VolumeName == volume && b.SourceEnvironmentId == environmentId)
            .Select(b => new { b.Id, b.CreateDate })
            .ToListAsync(ct);
        var doomed = Backups.BackupRetention.Select(archives.Select(a => new Backups.RetentionItem(a.Id, a.CreateDate, true)), policy, DateTime.UtcNow);
        foreach (var id in doomed)
        {
            await _volumes.DeleteAsync(id, ct);
        }

        return doomed.Count;
    }

    /// <summary>The managed stacks of an environment that a schedule without a stack covers: those of its owner, or all
    /// managed stacks when the schedule has no owner.</summary>
    public static IReadOnlyList<string> SelectStacks(IEnumerable<Stack> managed, long environmentId, string? owner)
        => managed
            .Where(s => s.EnvironmentId == environmentId
                        && (string.IsNullOrWhiteSpace(owner) || string.Equals(s.ManagedBy, owner.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Select(s => s.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
}

/// <summary>Runs a referenced SyncJob (GitOps) via the sync runner.</summary>
public sealed class SyncAction : IScheduleAction
{
    private readonly MatDockDbContext _db;
    private readonly SyncJobRunner _runner;

    public SyncAction(MatDockDbContext db, SyncJobRunner runner)
    {
        _db = db;
        _runner = runner;
    }

    public ScheduleAction Type => ScheduleAction.Sync;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);
        if (opt.SyncJobId is not { } id)
        {
            return (false, "No sync job referenced.");
        }

        var job = await _db.SyncJobs.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (job is null)
        {
            return (false, "Referenced sync job not found.");
        }

        var summary = await _runner.RunAsync(job, force: false, ct);

        job.LastRunAt = DateTime.UtcNow;
        job.LastStatus = summary;
        await _db.SaveChangesAsync(ct);

        var ok = !summary.Contains("failed", StringComparison.OrdinalIgnoreCase)
                 && !summary.Contains("error", StringComparison.OrdinalIgnoreCase);
        return (ok, summary);
    }
}

/// <summary>
/// Checks the managed stacks (one, or all of the target environments) for newer images of their tags. Only checking: a
/// notification lists the stacks with updates. Applying: each such stack is pulled and redeployed (after a bundle backup
/// when asked; a failed backup skips that stack), and the notification lists what was updated.
/// </summary>
public sealed class UpdateStacksAction : IScheduleAction
{
    private readonly EnvironmentService _environments;
    private readonly Stacks.StackService _stacks;
    private readonly Updates.UpdateService _updates;
    private readonly INotificationService _notifications;

    public UpdateStacksAction(EnvironmentService environments, Stacks.StackService stacks, Updates.UpdateService updates,
        INotificationService notifications)
    {
        _environments = environments;
        _stacks = stacks;
        _updates = updates;
        _notifications = notifications;
    }

    public ScheduleAction Type => ScheduleAction.UpdateStacks;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);
        var envs = (await _environments.GetEnabledAsync(ct))
            .Where(e => task.EnvironmentId is not > 0 || e.Id == task.EnvironmentId)
            .ToDictionary(e => e.Id);
        var stacks = (await _stacks.GetAllAsync(ct))
            .Where(s => envs.ContainsKey(s.EnvironmentId))
            .Where(s => string.IsNullOrWhiteSpace(opt.BundleStack) || string.Equals(s.Name, opt.BundleStack, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (stacks.Count == 0)
        {
            return (false, string.IsNullOrWhiteSpace(opt.BundleStack) ? "No managed stack to check." : $"Stack '{opt.BundleStack}' not found.");
        }

        var found = new List<string>();
        var updated = new List<string>();
        var errors = new List<string>();
        foreach (var stack in stacks)
        {
            var env = envs[stack.EnvironmentId];
            var report = await _updates.CheckStackAsync(env, stack.Name, ct);
            if (report.Error is not null)
            {
                errors.Add($"{stack.Name}: {report.Error}");
                continue;
            }

            var images = report.Images.Where(i => i.UpdateAvailable).Select(i => i.Image).ToList();
            if (images.Count == 0)
            {
                continue;
            }

            found.Add($"{stack.Name} on {env.Name} ({string.Join(", ", images)})");
            if (!opt.UpdateApply)
            {
                continue;
            }

            var outcome = await _updates.RunUpdateAsync(stack.Id, opt.UpdateBackupFirst, opt.UpdateRollback ? Updates.UpdateSafety.Default : null, ct, trigger: "schedule");
            if (outcome.Ok)
            {
                updated.Add(stack.Name);
            }
            else
            {
                errors.Add($"{stack.Name}: {LastLine(outcome.Message)}");
            }
        }

        var summary = found.Count == 0
            ? $"Checked {stacks.Count} stack(s): no updates."
            : opt.UpdateApply
                ? $"Updated {updated.Count} of {found.Count} stack(s) with newer images: {string.Join("; ", found)}."
                : $"{found.Count} of {stacks.Count} stack(s) have newer images: {string.Join("; ", found)}.";

        // Updates are news on their own, so they are sent even without "notify on result" (which reports every run).
        if (found.Count > 0 && !task.NotifyOnResult)
        {
            await _notifications.NotifyAsync(opt.UpdateApply ? "MatDock: stacks updated" : "MatDock: updates available", summary, ct);
        }

        return PruneVolumesAction.Result(summary, errors);
    }

    private static string LastLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? text;
        return line.Length > 200 ? line[..200] + "…" : line;
    }
}

/// <summary>
/// Scans the image of every running container (one, or all target environments) for known vulnerabilities with Trivy and keeps the results
/// (Images shows them); a notification lists the images with critical or high findings.
/// </summary>
public sealed class ScanImagesAction : ScheduleActionBase, IScheduleAction
{
    private readonly Containers.ContainerService _containers;
    private readonly Images.ImageScanService _scans;
    private readonly INotificationService _notifications;

    public ScanImagesAction(EnvironmentService e, IEnvironmentConnectionService c, Containers.ContainerService containers, Images.ImageScanService scans,
        INotificationService notifications) : base(e, c)
    {
        _containers = containers;
        _scans = scans;
        _notifications = notifications;
    }

    public ScheduleAction Type => ScheduleAction.ScanImages;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var envs = await TargetsAsync(task, ct);
        if (envs.Count == 0) { return (false, "No target environment."); }

        var scanned = 0;
        var serious = new List<string>();
        var errors = new List<string>();
        foreach (var env in envs)
        {
            IReadOnlyList<Containers.DockerContainer> running;
            try { running = (await _containers.ListAsync(env, ct, includeStats: false)).Where(c => c.IsRunning).ToList(); }
            catch (Exception ex) { errors.Add($"{env.Name}: {ex.Message}"); continue; }

            foreach (var image in running.Select(c => c.Image).Where(Images.ImageCommands.IsValidImageRef).Distinct(StringComparer.Ordinal))
            {
                var (ok, message, summary) = await _scans.ScanAsync(env, image, ct);
                if (!ok || summary is null) { errors.Add($"{env.Name}: {message}"); continue; }

                scanned++;
                if (summary.Critical + summary.High > 0)
                {
                    serious.Add($"{image} on {env.Name} ({summary.Critical} critical, {summary.High} high)");
                }
            }
        }

        var text = serious.Count == 0
            ? $"Scanned {scanned} image(s): no critical or high vulnerabilities."
            : $"Scanned {scanned} image(s); {serious.Count} with critical or high vulnerabilities: {string.Join("; ", serious)}.";
        if (serious.Count > 0 && !task.NotifyOnResult)
        {
            await _notifications.NotifyAsync("MatDock: vulnerable images", text, ct);
        }

        return PruneVolumesAction.Result(text, errors);
    }
}

/// <summary>
/// Maintenance of restic backup targets: <c>prune</c> frees the space of the backups that were deleted or expired (they are only forgotten at
/// the time), <c>check</c> verifies the repository. One target (the backup target of the task) or every restic target.
/// </summary>
public sealed class ResticMaintenanceAction : IScheduleAction
{
    private readonly MatDockDbContext _db;
    private readonly Backups.IBackupStorageFactory _storage;

    public ResticMaintenanceAction(MatDockDbContext db, Backups.IBackupStorageFactory storage)
    {
        _db = db;
        _storage = storage;
    }

    public ScheduleAction Type => ScheduleAction.ResticMaintenance;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);
        var targets = await _db.BackupTargets.AsNoTracking()
            .Where(t => t.Type == BackupTargetType.Restic && (opt.BackupTargetId == null || t.Id == opt.BackupTargetId))
            .OrderBy(t => t.Name)
            .ToListAsync(ct);
        if (targets.Count == 0)
        {
            return (false, opt.BackupTargetId is null ? "No restic backup target is set up." : "The chosen target is not a restic target (or was deleted).");
        }

        var lines = new List<string>();
        var allOk = true;
        foreach (var target in targets)
        {
            try
            {
                if (_storage.Create(target) is not Backups.ResticBackupStorage restic)
                {
                    continue;
                }

                var (ok, summary) = await restic.MaintainAsync(ct);
                allOk &= ok;
                lines.Add($"{target.Name}: {summary}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                allOk = false;
                lines.Add($"{target.Name}: {ex.Message}");
            }
        }

        return (allOk, string.Join(" ", lines));
    }
}

/// <summary>A backup of MatDock itself (<see cref="Backups.SelfBackupService"/>) to the backup target of the task, keeping the newest ones.</summary>
public sealed class SelfBackupAction : IScheduleAction
{
    private readonly MatDockDbContext _db;
    private readonly Backups.SelfBackupService _backups;
    private readonly Security.ISecretProtector _secrets;

    public SelfBackupAction(MatDockDbContext db, Backups.SelfBackupService backups, Security.ISecretProtector secrets)
    {
        _db = db;
        _backups = backups;
        _secrets = secrets;
    }

    public ScheduleAction Type => ScheduleAction.SelfBackup;

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var opt = ScheduleOptions.Parse(task.OptionsJson);
        string passphrase;
        try
        {
            passphrase = _secrets.UnprotectNullable(opt.SelfBackupPassphrase) ?? string.Empty;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return (false, "The stored passphrase cannot be read (the keys changed): enter it again in the schedule.");
        }

        if (Backups.SelfBackupService.PassphraseProblem(passphrase) is not null)
        {
            return (false, "The schedule has no passphrase: enter one in the schedule.");
        }

        BackupTarget? target = null;
        if (opt.BackupTargetId is { } id)
        {
            target = await _db.BackupTargets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
            if (target is null)
            {
                return (false, "The backup target of this schedule was deleted.");
            }
        }

        try
        {
            return await _backups.BackupToTargetAsync(target, passphrase, opt.RetentionCount, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }
}

/// <summary>
/// Starts or stops the named managed stacks (<c>compose start</c> / <c>compose stop</c>; the containers stay, a stopped stack starts as it was), on the task's
/// environment or wherever a stack of that name is: a test stack every night off, every morning on.
/// </summary>
public sealed class StackPowerAction : IScheduleAction
{
    private readonly EnvironmentService _environments;
    private readonly Stacks.StackService _stacks;

    public StackPowerAction(EnvironmentService environments, Stacks.StackService stacks, ScheduleAction type)
    {
        _environments = environments;
        _stacks = stacks;
        Type = type;
    }

    public ScheduleAction Type { get; }

    public async Task<(bool Ok, string Summary)> ExecuteAsync(ScheduledTask task, CancellationToken ct = default)
    {
        var names = ScheduleService.StackNames(ScheduleOptions.Parse(task.OptionsJson).BundleStack);
        var envs = (await _environments.GetEnabledAsync(ct)).Where(e => task.EnvironmentId is not > 0 || e.Id == task.EnvironmentId).Select(e => e.Id).ToHashSet();
        var stacks = (await _stacks.GetAllAsync(ct)).Where(s => envs.Contains(s.EnvironmentId) && names.Contains(s.Name, StringComparer.Ordinal)).ToList();
        if (stacks.Count == 0)
        {
            return (false, $"No managed stack named {string.Join(", ", names)} on the environment(s).");
        }

        var start = Type == ScheduleAction.StartStacks;
        var lines = new List<string>();
        var failed = 0;
        foreach (var stack in stacks)
        {
            var (ok, output) = start ? await _stacks.StartAsync(stack.Id, ct) : await _stacks.StopAsync(stack.Id, ct);
            if (!ok)
            {
                failed++;
            }

            lines.Add($"{stack.Name}: {(ok ? (start ? "started" : "stopped") : "failed: " + output.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim())}");
        }

        var missing = names.Where(n => stacks.All(s => s.Name != n)).ToList();
        if (missing.Count > 0)
        {
            lines.Add($"Not found: {string.Join(", ", missing)}");
        }

        return (failed == 0 && missing.Count == 0, string.Join("; ", lines));
    }
}
