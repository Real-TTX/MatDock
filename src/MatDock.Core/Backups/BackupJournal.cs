using MatDock.Core.Data;
using MatDock.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatDock.Core.Backups;

/// <summary>The open steps of the backups and restores that run (<see cref="BackupStep"/>).</summary>
public sealed class BackupJournal(MatDockDbContext db, IServiceScopeFactory scopes, ILogger<BackupJournal> logger)
{
    /// <summary>This process: steps of another one were left behind.</summary>
    public static readonly string Run = Guid.NewGuid().ToString("N");

    /// <summary>The steps a backup or restore of this process still holds. One of this process that is not here has nobody any more who would settle it.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> Held = new();

    /// <summary>Nobody works on this step any more: the recovery settles it.</summary>
    /// <remarks>Not one that was written down just now: whoever did it may not have it in hand yet.</remarks>
    public static bool IsLeft(BackupStep step) => step.RunId != Run || (!Held.ContainsKey(step.Id) && DateTime.UtcNow - step.CreateDate > TimeSpan.FromMinutes(1));

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> Exchanges = new();

    /// <summary>A restore exchanges data on this host until this is disposed: the recovery starts nothing there meanwhile.</summary>
    /// <remarks>Waits for a start of the recovery that is under way: the restore then finds that container running and stops it.</remarks>
    public static IDisposable Exchange(long environmentId)
    {
        lock (StartGate(environmentId))
        {
            Exchanges.AddOrUpdate(environmentId, 1, (_, n) => n + 1);
        }

        return new Exchanged(environmentId);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, object> Gates = new();

    /// <summary>Held by the recovery while it asks <see cref="Exchanging"/> and starts a container.</summary>
    internal static object StartGate(long environmentId) => Gates.GetOrAdd(environmentId, _ => new object());

    public static bool Exchanging(long environmentId) => Exchanges.TryGetValue(environmentId, out var n) && n > 0;

    private sealed class Exchanged(long environmentId) : IDisposable
    {
        private int _over;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _over, 1) == 0)
            {
                Exchanges.AddOrUpdate(environmentId, 0, (_, n) => n - 1);
            }
        }
    }

    /// <summary>What the recovery gave up while its backup still ran, by the id of the step: the backup says it at its end.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> GivenUp = new();

    /// <summary>These are settled together with something else (<see cref="Close"/>), and that is saved.</summary>
    public static void Release(params IReadOnlyCollection<BackupStep> steps)
    {
        foreach (var step in steps)
        {
            Held.TryRemove(step.Id, out _);
        }
    }

    /// <summary>Writes steps down before they are taken. Throws when it cannot: then the step must not be taken.</summary>
    public async Task<List<BackupStep>> OpenAsync(long environmentId, BackupStepKind kind, IEnumerable<string> values, long? targetId = null)
    {
        var steps = values.Select(v => new BackupStep
        {
            RunId = Run, EnvironmentId = environmentId, Kind = kind, Value = v, BackupTargetId = targetId, CreateDate = DateTime.UtcNow,
        }).ToList();
        if (steps.Count > 0)
        {
            db.BackupSteps.AddRange(steps);
            await db.SaveChangesAsync(CancellationToken.None);
            steps.ForEach(s => Held.TryAdd(s.Id, 0));
        }

        return steps;
    }

    public async Task<BackupStep> OpenAsync(long environmentId, BackupStepKind kind, string value, long? targetId = null)
        => (await OpenAsync(environmentId, kind, [value], targetId))[0];

    /// <summary>
    /// Why the data of these volumes must be left alone now, or null: a restore exchanges it, or one that was cut off is still to be taken back. A backup would
    /// read half of it, and taking back would remove what another restore wrote.
    /// </summary>
    public async Task<string?> BusyAsync(long environmentId, IReadOnlyCollection<string> volumes, CancellationToken ct = default)
    {
        var open = await db.BackupSteps.AsNoTracking()
            .Where(s => s.EnvironmentId == environmentId && s.Kind == BackupStepKind.UndoRestore)
            .Select(s => s.Value)
            .ToListAsync(ct);
        return open.Select(v => v.Split('|')[0]).FirstOrDefault(volumes.Contains) is { } volume
            ? $"'{volume}' is being restored or put back right now. Try again in a moment."
            : null;
    }

    /// <summary>
    /// The restores that were cut off (MatDock stopped, or the host went away) and whose data from before is not back yet: the recovery keeps trying. Not those
    /// that run right now.
    /// </summary>
    public async Task<IReadOnlyList<(long EnvironmentId, string Volume)>> OpenRestoresAsync(CancellationToken ct = default)
    {
        var open = await db.BackupSteps.AsNoTracking()
            .Where(s => s.Kind == BackupStepKind.UndoRestore && s.RunId != Run)
            .Select(s => new { s.EnvironmentId, s.Value })
            .ToListAsync(ct);
        return open.Select(s => (s.EnvironmentId, s.Value.Split('|')[0])).Distinct().ToList();
    }

    /// <summary>Marks steps as over; the caller saves them together with what they led to.</summary>
    public void Close(IEnumerable<BackupStep> steps) => db.BackupSteps.RemoveRange(steps);

    /// <summary>The steps are over. Never throws: a row that stays is settled by the recovery, which does no harm.</summary>
    public Task DoneAsync(params IReadOnlyCollection<BackupStep> steps) => SaveAsync(steps, s => db.BackupSteps.Remove(s));

    /// <summary>The steps could not be taken back now: the recovery tries again.</summary>
    public Task LeaveAsync(params IReadOnlyCollection<BackupStep> steps) => SaveAsync(steps, s => s.RunId = string.Empty);

    /// <summary>
    /// For steps settled while their backup still runs and uses its database context: written with one of their own. Those that are done must not be taken again
    /// by a later MatDock, the others are the recovery's from now on. Never throws.
    /// </summary>
    public async Task SettleAsideAsync(IReadOnlyCollection<BackupStep> done, IReadOnlyCollection<BackupStep> left)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var steps = scope.ServiceProvider.GetRequiredService<MatDockDbContext>().BackupSteps;
            var (over, open) = (done.Select(s => s.Id).ToList(), left.Select(s => s.Id).ToList());
            await steps.Where(s => over.Contains(s.Id)).ExecuteDeleteAsync();
            await steps.Where(s => open.Contains(s.Id)).ExecuteUpdateAsync(set => set.SetProperty(s => s.RunId, string.Empty));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The steps of a running backup could not be written down; its end settles them.");
        }
    }

    /// <summary>Which of these steps are still there, asked beside the running backup; all of them when that cannot be said.</summary>
    public async Task<IReadOnlySet<long>> StillOpenAsync(IReadOnlyCollection<BackupStep> steps)
    {
        var ids = steps.Select(s => s.Id).ToHashSet();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<MatDockDbContext>().BackupSteps.Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToListAsync()).ToHashSet();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The steps of a backup could not be read.");
            return ids;
        }
    }

    /// <summary>Turns steps into another kind, all at once or none (a restore that is through no longer goes back).</summary>
    public async Task TurnIntoAsync(IReadOnlyCollection<BackupStep> steps, BackupStepKind kind)
    {
        foreach (var step in steps)
        {
            step.Kind = kind;
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task SaveAsync(IReadOnlyCollection<BackupStep> steps, Action<BackupStep> change)
    {
        if (steps.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var step in steps)
            {
                change(step);
            }

            for (var saved = false; !saved;)
            {
                try
                {
                    await db.SaveChangesAsync(CancellationToken.None);
                    saved = true;
                }
                catch (DbUpdateConcurrencyException ex) when (ex.Entries.Count > 0)
                {
                    // Settled aside, or by the recovery: gone already.
                    foreach (var entry in ex.Entries)
                    {
                        entry.State = EntityState.Detached;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The steps of a backup could not be written down; the recovery settles them.");
        }
        finally
        {
            Release(steps);
        }
    }
}
