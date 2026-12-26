using MatDock.Core.Entities;
using MatDock.Core.Schedules;

namespace MatDock.Web.Support;

/// <summary>How the pages show a schedule: what it does in words, how long it runs, and the start of a run that does not hold the page.</summary>
public static class ScheduleView
{
    /// <summary>What can be scheduled, in the groups of the form.</summary>
    public static readonly IReadOnlyList<(string Group, ScheduleAction[] Actions)> Actions =
    [
        ("Backup", [ScheduleAction.BundleBackup, ScheduleAction.Backup, ScheduleAction.SelfBackup, ScheduleAction.ResticMaintenance]),
        ("Stacks", [ScheduleAction.UpdateStacks, ScheduleAction.StartStacks, ScheduleAction.StopStacks, ScheduleAction.ScanImages]),
        ("Clean up", [ScheduleAction.PruneImages, ScheduleAction.PruneVolumes, ScheduleAction.PruneNetworks]),
        ("Notify", [ScheduleAction.Summary, ScheduleAction.HealthAlert, ScheduleAction.Notify]),
    ];

    /// <summary>The name of an action: a verb and what it is done to.</summary>
    public static string Action(ScheduleAction action) => action switch
    {
        ScheduleAction.BundleBackup => "Back up stacks",
        ScheduleAction.Backup => "Back up volumes",
        ScheduleAction.SelfBackup => "Back up MatDock",
        ScheduleAction.ResticMaintenance => "Maintain restic repositories",
        ScheduleAction.UpdateStacks => "Update stacks",
        ScheduleAction.StartStacks => "Start stacks",
        ScheduleAction.StopStacks => "Stop stacks",
        ScheduleAction.ScanImages => "Scan images",
        ScheduleAction.PruneImages => "Prune images",
        ScheduleAction.PruneVolumes => "Prune volumes",
        ScheduleAction.PruneNetworks => "Prune networks",
        ScheduleAction.Summary => "Send a status summary",
        ScheduleAction.HealthAlert => "Report problems",
        ScheduleAction.Notify => "Send a notification",
        ScheduleAction.Sync => "Sync",
        ScheduleAction.GitSync => "Git sync",
        _ => action.ToString(),
    };

    /// <summary>What a schedule works on: the volumes or the stack, and the target of a backup.</summary>
    public static string Scope(ScheduledTask task, IReadOnlyDictionary<long, string> targetNames)
    {
        var o = ScheduleOptions.Parse(task.OptionsJson);
        string Target() => o.BackupTargetId is { } id && targetNames.TryGetValue(id, out var name) ? name : "Local";
        return task.Action switch
        {
            ScheduleAction.Backup => $"{(o.All ? "All volumes" : Short(o.VolumesCsv))} → {Target()}{(o.StopContainers ? " · stopped" : string.Empty)}",
            ScheduleAction.BundleBackup => $"{BundleWhat(o)} → {Target()}{(o.StopContainers ? " · stopped" : string.Empty)}",
            ScheduleAction.SelfBackup => $"MatDock → {Target()}",
            ScheduleAction.StartStacks or ScheduleAction.StopStacks => Short(o.BundleStack),
            ScheduleAction.UpdateStacks => o.UpdateApply ? "Apply updates" : "Check for updates",
            _ => string.Empty,
        };
    }

    /// <summary>What a bundle schedule backs up: its list of stacks (or the one stack, or all of the owner) and the volumes it backs up alone.</summary>
    public static string BundleWhat(ScheduleOptions o)
    {
        var stacks = o.BundleStacks is { } list
            ? list.Count == 0 ? null : (list.Count == 1 ? "Stack " : "Stacks ") + Short(string.Join(',', list))
            : string.IsNullOrWhiteSpace(o.BundleStack) ? "All stacks" : "Stack " + o.BundleStack;
        var volumes = o.BundleVolumes is { Count: > 0 } v ? (v.Count == 1 ? "volume " : "volumes ") + Short(string.Join(',', v)) : null;
        return (stacks, volumes) switch
        {
            (null, null) => "Nothing",
            (null, _) => char.ToUpperInvariant(volumes![0]) + volumes[1..],
            (_, null) => stacks,
            _ => $"{stacks} + {volumes}",
        };
    }

    private static string Short(string? csv)
    {
        var names = (csv ?? string.Empty).Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Length switch
        {
            0 => "no volumes",
            <= 2 => string.Join(", ", names),
            _ => $"{names[0]}, {names[1]} +{names.Length - 2}",
        };
    }

    /// <summary>"5 s", "3 min", "2 h 5 min": how long something runs.</summary>
    public static string Since(DateTime startedUtc)
    {
        var d = DateTime.UtcNow - startedUtc;
        return d.TotalSeconds < 60 ? $"{Math.Max(0, (int)d.TotalSeconds)} s" : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes} min" : $"{(int)d.TotalHours} h {d.Minutes} min";
    }

    /// <summary>
    /// Starts a run of a schedule in the background (a backup takes minutes; the page answers at once and shows it running). False when it runs already.
    /// </summary>
    public static bool StartNow(IServiceScopeFactory scopes, ScheduleRuns runs, long id, CancellationToken stopping, ILogger logger)
    {
        if (runs.Of(id) is not null)
        {
            return false;
        }

        // Without the request's context: the run is the system's (as from the schedule runner), not of the request that ends now.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<ScheduleService>().RunNowAsync(id, stopping);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "The run of schedule {Id} failed.", id);
                }
            }, CancellationToken.None);
        }

        // The page that follows shows it running: wait (briefly) until the run has begun.
        for (var i = 0; i < 20 && runs.Of(id) is null; i++)
        {
            Thread.Sleep(50);
        }

        return true;
    }
}
