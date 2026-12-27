using MatDock.Core.Execution;
using MatDock.Core.Ssh;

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

    /// <summary>
    /// Starts one container: whether Docker started it, whether it is gone (removed or made again since: nothing left to start), and what Docker said when
    /// neither. Never throws.
    /// </summary>
    public static (bool Started, bool Gone, string? Error) StartOne(IHostSession client, string dockerHead, string id)
    {
        var result = Run(client, ContainerCommands.Action(dockerHead, ContainerAction.Start, id), 120);
        var error = result.StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return (result.ExitStatus == 0, result.StdErr.Contains("No such container", StringComparison.OrdinalIgnoreCase),
            result.ExitStatus == 0 ? null : string.IsNullOrEmpty(error) ? "Docker did not answer" : error.TrimEnd('.'));
    }

    /// <summary>How often a container is started before it is left to the recovery, and how long one is watched after its start.</summary>
    private const int StartTries = 3;
    private const int Looks = 3;
    internal static TimeSpan BetweenLooks { get; set; } = TimeSpan.FromSeconds(3);
    internal static TimeSpan BetweenTries { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Starts containers in this order and looks whether they stay up: "docker start" is content with one that ends a second later because its database was not
    /// there yet. Tries again, each time on a new session (the one of a long backup may be gone). Returns the ids that do not run and why; one that is gone
    /// is none of them. Never throws.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> StartAllAsync(IHostSessionFactory hosts, SshConnectionSettings settings, string dockerHead, IReadOnlyList<string> ids)
    {
        var left = ids.Where(ContainerCommands.IsValidId).ToDictionary(id => id, _ => "Docker did not answer", StringComparer.Ordinal);
        for (var attempt = 0; left.Count > 0 && attempt < StartTries; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(BetweenTries * attempt);
            }

            try
            {
                using var client = hosts.Create(settings);
                await client.ConnectAsync(CancellationToken.None);
                var begun = new List<string>();
                foreach (var id in ids.Where(left.ContainsKey))
                {
                    var (started, gone, error) = StartOne(client, dockerHead, id);
                    if (started)
                    {
                        begun.Add(id);
                    }

                    if (started || gone)
                    {
                        left.Remove(id);
                    }
                    else
                    {
                        left[id] = error!;
                    }
                }

                foreach (var (id, exit) in await QuitAsync(client, dockerHead, begun))
                {
                    left[id] = $"it stopped again with exit code {exit}";
                }
            }
            catch (Exception ex)
            {
                foreach (var id in left.Keys.ToList())
                {
                    left[id] = ex.Message.TrimEnd('.');
                }
            }
        }

        return left;
    }

    /// <summary>Those that ended with an error soon after their start. One that Docker keeps restarting is its restart policy's business, one that ended well did its job.</summary>
    internal static async Task<IReadOnlyDictionary<string, string>> QuitAsync(IHostSession client, string dockerHead, IReadOnlyList<string> ids)
    {
        var quit = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var look = 0; ids.Count > 0 && look < Looks; look++)
        {
            if (look > 0)
            {
                await Task.Delay(BetweenLooks);
            }

            var states = Run(client, ContainerCommands.States(dockerHead, ids), 60).StdOut
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.Split('|')).Where(f => f.Length == 3).ToList();
            if (states.Count == 0)
            {
                break; // Docker does not say: started is all that is known
            }

            quit = ids.Select(id => (Id: id, State: states.FirstOrDefault(f => f[0].StartsWith(id, StringComparison.Ordinal))))
                .Where(c => c.State is not null && c.State[1] is "exited" or "dead" && c.State![2] != "0")
                .ToDictionary(c => c.Id, c => c.State![2], StringComparer.Ordinal);
        }

        return quit;
    }

    /// <summary><see cref="StartAllAsync"/> as one sentence about those that do not run, or null.</summary>
    public static async Task<string?> StartAgainAsync(IHostSessionFactory hosts, SshConnectionSettings settings, string dockerHead, IReadOnlyList<string> ids)
    {
        var failed = await StartAllAsync(hosts, settings, dockerHead, ids);
        return failed.Count == 0 ? null : $"Could not be started again: {string.Join(", ", failed.Select(f => Named(f.Key, f.Value)))}. Start them by hand.";
    }

    internal static string Named(string container, string why) => $"{container} ({why})";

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
