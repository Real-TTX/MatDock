using MatDock.Core.Execution;

namespace MatDock.Core.Containers;

/// <summary>Outcome of a stop phase: which containers were stopped and whether quiescing was complete.</summary>
public sealed record QuiesceResult(IReadOnlyList<string> StoppedIds, int RunningFound, bool ListFailed, bool SelfKept = false)
{
    public static readonly QuiesceResult None = new(Array.Empty<string>(), 0, false);

    /// <summary>True when not every running container using the volume could be stopped.</summary>
    public bool Incomplete => ListFailed || StoppedIds.Count < RunningFound;

    /// <summary>A user-facing warning when the snapshot may not be consistent, otherwise null.</summary>
    public string? Warning => !Incomplete
        ? null
        : SelfKept
            ? "MatDock itself uses this volume and keeps running - snapshot may be inconsistent."
        : ListFailed
            ? "Containers could not be determined - snapshot may be inconsistent."
            : $"{RunningFound - StoppedIds.Count} of {RunningFound} containers could not be stopped - snapshot may be inconsistent.";
}

/// <summary>
/// Stops the containers using a volume before a backup/migration/restore and restarts them afterwards,
/// so the archive is a consistent snapshot. Fully best-effort and exception-safe: no method here ever
/// throws, so a stop/restart failure can never abort or invalidate the surrounding operation. Only
/// running containers are stopped, and only the ones actually stopped are restarted.
/// </summary>
public static class ContainerQuiesce
{
    /// <summary>How long one container may take to stop: a database gets the time its stack gives it (<c>stop_grace_period</c>) to write everything down.</summary>
    public const int StopTimeoutSeconds = 600;

    /// <summary>
    /// The running containers of a stack and those (of any stack) that use one of the volumes, in the order to stop them; null when Docker did not say.
    /// </summary>
    public static IReadOnlyList<DockerContainer>? FindRunning(IHostSession client, string dockerHead, string? project, IEnumerable<string> volumes, int timeoutSeconds)
    {
        var commands = volumes.Select(v => ContainerCommands.ListByVolume(dockerHead, v, runningOnly: true)).ToList();
        if (!string.IsNullOrEmpty(project))
        {
            commands.Insert(0, ContainerCommands.ListByProject(dockerHead, project, runningOnly: true));
        }

        var found = new Dictionary<string, DockerContainer>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            var list = Run(client, command, timeoutSeconds);
            if (list.ExitStatus != 0)
            {
                return null;
            }

            foreach (var container in ContainerService.ParseContainers(list.StdOut).Where(c => ContainerCommands.IsValidId(c.Id)))
            {
                found.TryAdd(container.Id, container);
            }
        }

        if (found.Count < 2)
        {
            return found.Values.ToList();
        }

        var needs = Run(client, ContainerCommands.Dependencies(dockerHead, found.Keys), timeoutSeconds);
        return StopOrder(found.Values.ToList(), needs.ExitStatus == 0 ? needs.StdOut : string.Empty);
    }

    /// <summary>
    /// What needs another container before the one it needs (the app before its database), as compose stops a stack; started again the other way round.
    /// <paramref name="dependencies"/> is the answer of <see cref="ContainerCommands.Dependencies"/>.
    /// </summary>
    public static IReadOnlyList<DockerContainer> StopOrder(IReadOnlyList<DockerContainer> containers, string dependencies)
    {
        var info = new Dictionary<string, (string Service, HashSet<string> Needs)>(StringComparer.Ordinal);
        foreach (var line in dependencies.Split('\n'))
        {
            var fields = line.Trim().Split('|');
            if (fields.Length != 3 || containers.FirstOrDefault(c => fields[0].StartsWith(c.Id, StringComparison.Ordinal)) is not { } container)
            {
                continue;
            }

            // depends_on: "db:service_healthy:true,redis:service_started:false"
            var project = fields[1][..(fields[1].IndexOf('/') + 1)];
            info[container.Id] = (fields[1], fields[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(n => project + n.Split(':')[0]).ToHashSet(StringComparer.Ordinal));
        }

        var left = containers.ToList();
        var order = new List<DockerContainer>(left.Count);
        while (left.Count > 0)
        {
            // Nobody who still runs needs it; in a circle simply the first.
            var next = left.FirstOrDefault(c => !info.TryGetValue(c.Id, out var own)
                || !left.Any(o => o.Id != c.Id && info.TryGetValue(o.Id, out var other) && other.Needs.Contains(own.Service))) ?? left[0];
            left.Remove(next);
            order.Add(next);
        }

        return order;
    }

    /// <summary>Stops one container and waits for it. Never throws.</summary>
    public static bool Stop(IHostSession client, string dockerHead, string id)
        => Run(client, ContainerCommands.Action(dockerHead, ContainerAction.Stop, id), StopTimeoutSeconds).ExitStatus == 0;

    /// <summary>Starts one container: whether it runs again, and whether it is gone (removed or made again since: nothing left to start). Never throws.</summary>
    public static (bool Started, bool Gone) StartOne(IHostSession client, string dockerHead, string id)
    {
        var result = Run(client, ContainerCommands.Action(dockerHead, ContainerAction.Start, id), 120);
        return (result.ExitStatus == 0, result.StdErr.Contains("No such container", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Stops the running containers mounting <paramref name="volume"/>, except MatDock's own (<paramref name="keepRunning"/>, <see cref="SelfContainer.Id"/>):
    /// stopped, it would stop the backup with it and nobody would start it again. Never throws.
    /// </summary>
    public static QuiesceResult StopRunning(IHostSession client, string dockerHead, string volume, int timeoutSeconds, string? keepRunning = null)
    {
        var list = Run(client, ContainerCommands.ListByVolume(dockerHead, volume, runningOnly: true), timeoutSeconds);
        if (list.ExitStatus != 0)
        {
            return new QuiesceResult(Array.Empty<string>(), RunningFound: 0, ListFailed: true);
        }

        // The list is already running-only (no -a), so every parsed container is a stop candidate;
        // don't re-filter on State (absent on Docker < 20.10 -> would silently stop nothing).
        var running = ContainerService.ParseContainers(list.StdOut).Where(c => c.Id.Length > 0).ToList();

        var stopped = new List<string>();
        var selfKept = false;
        foreach (var c in running)
        {
            if (new SelfContainer(keepRunning).Is(c.Id))
            {
                selfKept = true;
                continue;
            }

            var result = Run(client, ContainerCommands.Action(dockerHead, ContainerAction.Stop, c.Id), Math.Max(timeoutSeconds, StopTimeoutSeconds));
            if (result.ExitStatus == 0)
            {
                stopped.Add(c.Id);
            }
        }

        return new QuiesceResult(stopped, running.Count, ListFailed: false, selfKept);
    }

    /// <summary>Restarts the previously-stopped containers. Never throws.</summary>
    public static void Start(IHostSession client, string dockerHead, IEnumerable<string> ids, int timeoutSeconds)
    {
        foreach (var id in ids)
        {
            if (ContainerCommands.IsValidId(id))
            {
                Run(client, ContainerCommands.Action(dockerHead, ContainerAction.Start, id), timeoutSeconds);
            }
        }
    }

    // Best-effort: an SSH/timeout failure must never propagate out of a quiesce step (it runs in finally
    // blocks and around already-completed transfers), so treat any failure as a non-zero exit.
    private static (int ExitStatus, string StdOut, string StdErr) Run(IHostSession client, string command, int timeoutSeconds)
    {
        try
        {
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Max(10, timeoutSeconds));
            var stdout = cmd.Execute();
            return (cmd.ExitStatus ?? -1, stdout ?? string.Empty, cmd.Error ?? string.Empty);
        }
        catch
        {
            return (-1, string.Empty, string.Empty);
        }
    }
}
