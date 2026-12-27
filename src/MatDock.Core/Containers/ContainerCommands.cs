using System.Text.RegularExpressions;
using MatDock.Core.Volumes;

namespace MatDock.Core.Containers;

/// <summary>Injection-safe builders for container commands (ids/names are validated first).</summary>
public static partial class ContainerCommands
{
    // Container id or name: start alphanumeric, then [a-zA-Z0-9_.-].
    // \z (not $) so a trailing newline is rejected — $ would match just before a final \n.
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}\z")]
    private static partial Regex IdRegex();

    public static bool IsValidId(string? id) => !string.IsNullOrEmpty(id) && IdRegex().IsMatch(id);

    public static string List(string dockerHead)
        => VolumeCommands.PathPrefix + dockerHead + " ps -a --format '{{json .}}'";

    /// <summary>Per-container live usage (running containers only). Concatenated to keep the Go template braces intact.</summary>
    public static string Stats(string dockerHead)
        => VolumeCommands.PathPrefix + dockerHead + " stats --no-stream --format '{{json .}}'";

    /// <summary><see cref="Stats"/> and then the engine's CPU count as <c>NCPU=8</c> (Docker's CPU % is of one core; this makes it a share of the host).</summary>
    public static string StatsWithCores(string dockerHead)
        => Stats(dockerHead) + "; " + dockerHead + " info --format 'NCPU={{.NCPU}}' 2>/dev/null";

    /// <summary>Containers that mount the given (validated) volume. <paramref name="runningOnly"/> false = include stopped.</summary>
    public static string ListByVolume(string dockerHead, string volume, bool runningOnly)
    {
        if (!VolumeCommands.IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        var all = runningOnly ? string.Empty : "-a ";
        // volume is validated (no shell metacharacters) and single-quoted; braces built by concatenation.
        return VolumeCommands.PathPrefix + dockerHead + " ps " + all + "--filter volume='" + volume + "' --format '{{json .}}'";
    }

    /// <summary>All containers of a compose project (stack). Project name is validated like a container id.</summary>
    public static string ListByProject(string dockerHead, string project, bool runningOnly = false)
    {
        if (!IsValidId(project))
        {
            throw new ArgumentException($"Invalid project name: '{project}'.", nameof(project));
        }

        return VolumeCommands.PathPrefix + dockerHead + " ps " + (runningOnly ? string.Empty : "-a ") + "--filter label=com.docker.compose.project='" + project + "' --format '{{json .}}'";
    }

    /// <summary>What containers need of their stack: <c>id|project/service|depends_on</c> per line (<see cref="ContainerQuiesce.StopOrder"/>).</summary>
    public static string Dependencies(string dockerHead, IEnumerable<string> ids)
        => VolumeCommands.PathPrefix + dockerHead + " inspect --type container --format '{{.Id}}|{{index .Config.Labels \"com.docker.compose.project\"}}/"
            + "{{index .Config.Labels \"com.docker.compose.service\"}}|{{index .Config.Labels \"com.docker.compose.depends_on\"}}' "
            + string.Join(' ', ids.Select(i => "'" + Checked(i) + "'"));

    /// <summary>Whether containers run and how they ended, <c>id|status|exit code</c> per line.</summary>
    public static string States(string dockerHead, IEnumerable<string> ids)
        => VolumeCommands.PathPrefix + dockerHead + " inspect --type container --format '{{.Id}}|{{.State.Status}}|{{.State.ExitCode}}' "
            + string.Join(' ', ids.Select(i => "'" + Checked(i) + "'"));

    /// <summary>The restart policies of containers, <c>id|policy</c> per line.</summary>
    public static string RestartPolicies(string dockerHead, IEnumerable<string> ids)
        => VolumeCommands.PathPrefix + dockerHead + " inspect --type container --format '{{.Id}}|{{.HostConfig.RestartPolicy.Name}}' "
            + string.Join(' ', ids.Select(i => "'" + Checked(i) + "'"));

    /// <summary>One container by id (as a docker ps JSON line).</summary>
    public static string Get(string dockerHead, string id)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));
        }

        return VolumeCommands.PathPrefix + dockerHead + " ps -a --filter id='" + id + "' --format '{{json .}}'";
    }

    /// <summary>The containers whose name contains <paramref name="name"/> (Docker's filter is no exact match; the caller picks).</summary>
    public static string GetByName(string dockerHead, string name)
    {
        if (!IsValidId(name))
        {
            throw new ArgumentException($"Invalid container name: '{name}'.", nameof(name));
        }

        return VolumeCommands.PathPrefix + dockerHead + " ps -a --filter name='" + name + "' --format '{{json .}}'";
    }

    /// <summary>The mounts (volumes/binds) of one container as a JSON array.</summary>
    public static string InspectMounts(string dockerHead, string id)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));
        }

        return VolumeCommands.PathPrefix + dockerHead + " inspect --format '{{json .Mounts}}' '" + id + "'";
    }

    public static string Action(string dockerHead, ContainerAction action, string id)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));
        }

        var verb = action switch
        {
            ContainerAction.Start => "start",
            ContainerAction.Stop => "stop",
            ContainerAction.Restart => "restart",
            ContainerAction.Pause => "pause",
            ContainerAction.Unpause => "unpause",
            ContainerAction.Kill => "kill",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        return VolumeCommands.PathPrefix + $"{dockerHead} {verb} '{id}'";
    }

    /// <summary><c>docker inspect</c> of one container: the whole JSON (read by <see cref="ContainerInspect.Parse"/>).</summary>
    public static string Inspect(string dockerHead, string id)
        => VolumeCommands.PathPrefix + $"{dockerHead} inspect --type container '{Checked(id)}'";

    /// <summary>The processes of a running container (<c>docker top</c>).</summary>
    public static string Top(string dockerHead, string id)
        => VolumeCommands.PathPrefix + $"{dockerHead} top '{Checked(id)}' 2>&1";

    /// <summary>
    /// A command in a running container without a terminal (<c>docker exec … sh -c</c>), its output and errors together. The command is one quoted argument of
    /// the shell inside the container; <paramref name="user"/> runs it as another user (a name or <c>uid[:gid]</c>).
    /// </summary>
    public static string Exec(string dockerHead, string id, string command, string? user = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("A command is required.", nameof(command));
        }

        var asUser = string.IsNullOrWhiteSpace(user) ? string.Empty
            : UserRegex().IsMatch(user.Trim()) ? " --user " + VolumeFileCommands.ShellQuote(user.Trim())
            : throw new ArgumentException($"Invalid user: '{user}'.", nameof(user));
        return VolumeCommands.PathPrefix + $"{dockerHead} exec{asUser} '{Checked(id)}' sh -c {VolumeFileCommands.ShellQuote(command)} 2>&1";
    }

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,31}(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,31})?\z")]
    private static partial Regex UserRegex();

    /// <summary>Removes a container; <paramref name="force"/> stops a running one first, <paramref name="volumes"/> also removes its anonymous volumes
    /// (named volumes are never removed by Docker here).</summary>
    public static string Remove(string dockerHead, string id, bool force, bool volumes)
        => VolumeCommands.PathPrefix + $"{dockerHead} rm{(force ? " -f" : string.Empty)}{(volumes ? " -v" : string.Empty)} '{Checked(id)}' 2>&1";

    /// <summary>Gives a container another name; the new name follows the same rule as an id.</summary>
    public static string Rename(string dockerHead, string id, string newName)
    {
        if (!IsValidId(newName))
        {
            throw new ArgumentException($"Invalid container name: '{newName}'.", nameof(newName));
        }

        return VolumeCommands.PathPrefix + $"{dockerHead} rename '{Checked(id)}' '{newName}' 2>&1";
    }

    /// <summary>Removes every stopped container (<c>docker container prune</c>); the output ends with the space it freed.</summary>
    public static string PruneStopped(string dockerHead)
        => VolumeCommands.PathPrefix + dockerHead + " container prune -f 2>&1";

    private static string Checked(string id)
        => IsValidId(id) ? id : throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));

    public static string Logs(string dockerHead, string id, int tail)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));
        }

        var lines = Math.Clamp(tail, 1, 5000);
        // Logs may go to stderr; merge so we capture everything.
        return VolumeCommands.PathPrefix + $"{dockerHead} logs --tail {lines} '{id}' 2>&1";
    }

    // The time of a line as Docker prints it (docker logs -t).
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|[+-]\d{2}:\d{2})\z")]
    private static partial Regex LogTimeRegex();

    /// <summary>Whether <paramref name="since"/> is the time of a log line, which a stream that goes on starts from.</summary>
    public static bool IsValidLogTime(string since) => LogTimeRegex().IsMatch(since);

    private static string Since(string? since)
        => string.IsNullOrEmpty(since) ? string.Empty
            : IsValidLogTime(since) ? $" --since '{since}'"
            : throw new ArgumentException($"Invalid time: '{since}'.", nameof(since));

    /// <summary>Follows a container's logs live (<c>-f</c>), with <paramref name="since"/> from that time on. Streams until the channel/process is closed.</summary>
    public static string LogsFollow(string dockerHead, string id, int tail, bool timestamps = false, string? since = null)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));
        }

        var lines = Math.Clamp(tail, 0, 5000); // 0 = only new lines (used on resume)
        var t = timestamps ? " -t" : string.Empty;
        return VolumeCommands.PathPrefix + $"{dockerHead} logs -f{t} --tail {lines}{Since(since)} '{id}' 2>&1";
    }

    /// <summary>Follows the logs of every container of a compose project (stack), each line prefixed with its service.
    /// Compose finds the containers by the project label, so no compose file is needed (discovered stacks work too).</summary>
    public static string StackLogsFollow(string dockerHead, string project, int tail, bool timestamps = false, string? since = null)
    {
        if (!IsValidId(project))
        {
            throw new ArgumentException($"Invalid project name: '{project}'.", nameof(project));
        }

        var lines = Math.Clamp(tail, 0, 5000);
        var t = timestamps ? " -t" : string.Empty;
        return VolumeCommands.PathPrefix + $"{dockerHead} compose -p '{project}' logs -f --no-color{t} --tail {lines}{Since(since)} 2>&1";
    }

    /// <summary>
    /// Service, image reference and local image id of the given containers, one line each (<c>web nginx:latest sha256:…</c>), so an update can
    /// put the old image back under its tag.
    /// </summary>
    public static string ImagesOf(string dockerHead, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0 || ids.Any(id => !IsValidId(id)))
        {
            throw new ArgumentException("Invalid container ID.", nameof(ids));
        }

        return VolumeCommands.PathPrefix + dockerHead + " inspect --format "
               + VolumeFileCommands.ShellQuote("{{index .Config.Labels \"com.docker.compose.service\"}} {{.Config.Image}} {{.Image}}")
               + " " + string.Join(' ', ids.Select(id => "'" + id + "'"));
    }

    /// <summary>Reads <see cref="ImagesOf"/>: (service, image reference, image id) per line.</summary>
    public static IReadOnlyList<(string Service, string Reference, string ImageId)> ParseImagesOf(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length == 3 && p[2].StartsWith("sha256:", StringComparison.Ordinal))
            .Select(p => (p[0], p[1], p[2]))
            .ToList();

    /// <summary>Starts bash in the container when it has one, otherwise sh.</summary>
    public const string ShellPicker = "if command -v bash >/dev/null 2>&1; then exec bash; else exec sh; fi";

    /// <summary>An interactive shell in the container (<c>docker exec -it</c>); needs a terminal around it.</summary>
    public static string ExecShell(string dockerHead, string id)
    {
        if (!IsValidId(id))
        {
            throw new ArgumentException($"Invalid container ID: '{id}'.", nameof(id));
        }

        return dockerHead + " exec -it '" + id + "' sh -c " + VolumeFileCommands.ShellQuote(ShellPicker);
    }

    /// <summary>
    /// The same shell for the Docker socket of MatDock's own host: <c>script</c> (util-linux) gives it the terminal that
    /// <c>docker exec -it</c> needs, sized to the browser's window when it opens.
    /// </summary>
    public static string LocalExecShell(string dockerHead, string id, int cols, int rows)
    {
        var inner = "stty cols " + Math.Clamp(cols, 1, 500) + " rows " + Math.Clamp(rows, 1, 200) + " 2>/dev/null; exec "
                    + ExecShell(dockerHead, id);
        return VolumeCommands.PathPrefix + "exec script -qfec " + VolumeFileCommands.ShellQuote(inner) + " /dev/null";
    }
}
