using MatDock.Core.Configuration;
using MatDock.Core.Containers;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using MatDock.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Backups;

/// <summary>
/// Settles what a backup or restore left open because MatDock was stopped in the middle, or because a host did not answer: helpers and half archives go, data
/// of an unfinished restore is put back, stopped apps start again (<see cref="BackupJournal"/>).
/// </summary>
public sealed class BackupRecovery(
    MatDockDbContext db,
    EnvironmentService environments,
    IHostSessionFactory hosts,
    IBackupStorageFactory storages,
    IOptions<MatDockOptions> options,
    ILogger<BackupRecovery> logger)
{
    public const string InterruptedMessage = "Interrupted: MatDock was stopped while this backup ran.";

    /// <summary>What could not be settled for this long (a host or target that is gone) is given up.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(7);

    /// <summary>Right after the start, before anything new runs: a backup that still says it runs does not.</summary>
    public async Task<int> CloseInterruptedAsync(CancellationToken ct = default)
    {
        var interrupted = await db.StackBackups.Where(b => b.Status == StackBackupStatus.Running).ToListAsync(ct);
        foreach (var backup in interrupted)
        {
            backup.Status = StackBackupStatus.Failed;
            backup.Message = InterruptedMessage;
            BackupLog.Add(backup, InterruptedMessage);
        }

        await db.SaveChangesAsync(ct);
        return interrupted.Count;
    }

    /// <summary>Takes back what is left open. Returns how many steps are still open afterwards.</summary>
    public async Task<int> SettleAsync(CancellationToken ct = default)
    {
        var left = (await db.BackupSteps.OrderBy(s => s.Id).ToListAsync(ct)).Where(BackupJournal.IsLeft).ToList();
        if (left.Count == 0)
        {
            return 0;
        }

        // The apps first: a half archive at a target that does not answer can wait, somebody's app cannot.
        foreach (var group in left.Where(s => s.Kind != BackupStepKind.RemoveArchive).GroupBy(s => s.EnvironmentId).ToList())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var step in await SettleHostAsync(group.Key, [.. group], ct))
            {
                await CloseAsync(step);
                left.Remove(step);
            }
        }

        foreach (var step in left.Where(s => s.Kind == BackupStepKind.RemoveArchive).ToList())
        {
            if (await RemoveArchiveAsync(step, ct))
            {
                await CloseAsync(step);
                left.Remove(step);
            }
        }

        foreach (var step in left.Where(s => DateTime.UtcNow - s.CreateDate > GiveUpAfter).ToList())
        {
            logger.LogWarning("Gave up on a step of an interrupted backup: {Kind} {Value} on env {Env}.", step.Kind, step.Value, step.EnvironmentId);
            await CloseAsync(step);
            left.Remove(step);
        }

        return left.Count;
    }

    private async Task CloseAsync(BackupStep step)
    {
        db.BackupSteps.Remove(step);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(step).State = EntityState.Detached; // the backup it belongs to was faster
        }

        Told.TryRemove(step.Id, out _);
        Quits.TryRemove(step.Id, out _);
    }

    private async Task<bool> RemoveArchiveAsync(BackupStep step, CancellationToken ct)
    {
        try
        {
            // Written and recorded, only the step stayed: the archive is a good backup.
            if (await db.VolumeBackups.AnyAsync(b => b.FileName == step.Value && b.BackupTargetId == step.BackupTargetId, ct))
            {
                return true;
            }

            var target = step.BackupTargetId is { } id ? await db.BackupTargets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == id, ct) : null;
            if (step.BackupTargetId is null || target is not null)
            {
                await storages.Create(target).DeleteAsync(step.Value, ct);
                logger.LogInformation("Removed the half archive {File} of an interrupted backup.", step.Value);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "The half archive {File} could not be removed yet.", step.Value);
            return false;
        }
    }

    /// <summary>The steps of one host that are settled now.</summary>
    private async Task<List<BackupStep>> SettleHostAsync(long environmentId, List<BackupStep> steps, CancellationToken ct)
    {
        var settled = new List<BackupStep>();
        try
        {
            if (await environments.GetAsync(environmentId, ct) is not { } environment)
            {
                return steps; // the environment was removed: nothing MatDock could do there
            }

            var settings = environments.BuildSettings(environment);
            var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
            using var client = hosts.Create(settings);
            await client.ConnectAsync(ct);
            if (Run(client, VolumeCommands.ServerVersion(head), 60) != 0)
            {
                return settled; // Docker does not answer: later
            }

            foreach (var step in steps.Where(s => s.Kind == BackupStepKind.RemoveHelper))
            {
                Run(client, VolumeCommands.RemoveHelper(step.Value, head), 120);
                settled.Add(step);
            }

            var containers = steps.Where(s => s.Kind == BackupStepKind.StartContainer).OrderByDescending(s => s.Id).ToList();
            var undo = steps.Where(s => s.Kind == BackupStepKind.UndoRestore).ToList();
            if (undo.Count > 0)
            {
                // A restart of the host may have started them again: not while their data changes.
                foreach (var step in Enumerable.Reverse(containers))
                {
                    ContainerQuiesce.Stop(client, head, step.Value);
                }
            }

            var whole = true;
            foreach (var step in undo.Concat(steps.Where(s => s.Kind == BackupStepKind.FinishRestore)))
            {
                var parts = step.Value.Split('|');
                var image = options.Value.HelperImage;
                var done = Run(client, VolumeCommands.Inspect(parts[0], head), 60) != 0 // the volume is gone, and its data with it
                    || Run(client, step.Kind == BackupStepKind.UndoRestore
                        ? VolumeSwapCommands.Undo(parts[0], image, parts[1], head)
                        : VolumeSwapCommands.Finish(parts[0], image, parts[1], head), 6 * 3600) == 0;
                if (done)
                {
                    logger.LogInformation("Settled an interrupted restore of the volume {Volume} ({Kind}).", parts[0], step.Kind);
                    settled.Add(step);
                }
                else if (step.Kind == BackupStepKind.UndoRestore)
                {
                    whole = false;
                }
            }

            if (whole)
            {
                var begun = new List<BackupStep>();
                foreach (var step in containers)
                {
                    bool started, gone;
                    string? error;
                    lock (BackupJournal.StartGate(environmentId))
                    {
                        if (BackupJournal.Exchanging(environmentId) || HasNewUndo(environmentId, undo))
                        {
                            Tell(step, "a restore exchanges data on this host right now");
                            continue;
                        }

                        (started, gone, error) = ContainerQuiesce.StartOne(client, head, step.Value);
                    }

                    if (started)
                    {
                        begun.Add(step);
                    }
                    else if (gone)
                    {
                        settled.Add(step);
                    }
                    else
                    {
                        Tell(step, error);
                    }
                }

                var quit = await ContainerQuiesce.QuitAsync(client, head, begun.Select(s => s.Value).Distinct().ToList());
                foreach (var step in begun)
                {
                    if (!quit.TryGetValue(step.Value, out var exit))
                    {
                        logger.LogInformation("Started the container {Container} again after a backup.", step.Value);
                        settled.Add(step);
                    }
                    else if (Quits.AddOrUpdate(step.Id, 1, (_, n) => n + 1) >= MaxQuits)
                    {
                        // It does start: what ends it is its own trouble, or somebody who wants it to be off.
                        logger.LogWarning("The container {Container} on env {Env} was stopped for a backup and ended again {Count} times after its start (exit code {Exit}): start it by hand.",
                            step.Value, environmentId, MaxQuits, exit);
                        BackupJournal.GivenUp[step.Id] = $"it stopped again with exit code {exit}";
                        settled.Add(step);
                    }
                    else
                    {
                        Tell(step, $"it stopped again with exit code {exit}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "An interrupted backup on env {Env} could not be settled yet.", environmentId);
            steps.Where(s => s.Kind == BackupStepKind.StartContainer).ToList().ForEach(s => Tell(s, ex.Message));
        }

        return settled;
    }

    /// <summary>A restore gave its way back to the recovery since this pass began: first that, then the apps.</summary>
    private bool HasNewUndo(long environmentId, List<BackupStep> known)
    {
        var ids = known.Select(s => s.Id).ToList();
        return db.BackupSteps.AsNoTracking().Any(s => s.EnvironmentId == environmentId && s.Kind == BackupStepKind.UndoRestore && s.RunId != BackupJournal.Run && !ids.Contains(s.Id));
    }

    /// <summary>An app that does not come back is in the log, once an hour and not at every try.</summary>
    private void Tell(BackupStep step, string? why)
    {
        if (!Told.TryGetValue(step.Id, out var last) || DateTime.UtcNow - last > TimeSpan.FromHours(1))
        {
            Told[step.Id] = DateTime.UtcNow;
            logger.LogWarning("The container {Container} on env {Env} was stopped for a backup and does not start again yet: {Reason}", step.Value, step.EnvironmentId, why);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> Told = new();

    /// <summary>How often a container may end again right after the recovery started it (it tries each minute).</summary>
    internal const int MaxQuits = 15;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> Quits = new();

    private static int Run(IHostSession client, string command, int seconds)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(seconds);
        cmd.Execute();
        return cmd.ExitStatus ?? -1;
    }
}
