using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatDock.Core.Entities;
using MatDock.Core.Volumes;

namespace MatDock.Core.Docker;

/// <summary>One event of an engine (<c>docker events</c>): what happened (<see cref="Action"/>) to which object (<see cref="Type"/>, <see cref="Name"/>), and its details.</summary>
public sealed record DockerEvent(DateTime TimeUtc, string Type, string Action, string Id, string? Name, IReadOnlyDictionary<string, string> Attributes)
{
    public string? Image => Attributes.TryGetValue("image", out var v) ? v : null;

    /// <summary>The exit code of a <c>die</c>.</summary>
    public string? ExitCode => Attributes.TryGetValue("exitCode", out var v) ? v : null;

    /// <summary>The container a network event is about (connect, disconnect).</summary>
    public string? Container => Attributes.TryGetValue("container", out var v) ? v : null;

    /// <summary>Set by <see cref="DockerEvents.Parse"/> on a <c>die</c> that a <c>kill</c> shortly before explains: the end of a stop, not a crash.</summary>
    public const string StoppedAttribute = "matdock.stopped";

    /// <summary>Something went wrong: a container died with an exit code other than 0 (not the end of a stop), ran out of memory, or turned unhealthy.</summary>
    public bool IsProblem => Action == "oom"
        || (Action == "die" && ExitCode is { } code && code != "0" && !Attributes.ContainsKey(StoppedAttribute))
        || (Action == "health_status" && Attributes.TryGetValue("health_status", out var h) && h == "unhealthy");

    /// <summary>A command run inside a container (<c>exec_create</c>, <c>exec_start</c>, <c>exec_die</c>): mostly the probes of health checks.</summary>
    public bool IsProbe => Action.StartsWith("exec_", StringComparison.Ordinal);

    /// <summary>Of a container MatDock started itself, by the label it carries (<see cref="HelperContainers"/>).</summary>
    public bool IsHelper => Attributes.ContainsKey(HelperContainers.Label);

    /// <summary>Action words for the eye: <c>health_status: unhealthy</c> keeps its value, <c>exec_start: sh</c> its command.</summary>
    public string Label => Attributes.TryGetValue("health_status", out var h) && Action == "health_status" ? "health: " + h : Action;
}

/// <summary>The events of a window of time, with the filters <c>docker events</c> knows (type, action, the object), newest first.</summary>
public static partial class DockerEvents
{
    /// <summary>The object types the page filters by.</summary>
    public static readonly IReadOnlyList<string> Types = ["container", "image", "volume", "network", "daemon", "plugin"];

    /// <summary>The windows the page offers, in hours.</summary>
    public static readonly IReadOnlyList<int> Windows = [1, 6, 24, 72, 168];

    /// <summary>How many past events the Docker daemon keeps in memory (none from before its own start). An answer may hold fewer though there were more.</summary>
    public const int DaemonKeeps = 256;

    [GeneratedRegex("^[a-z_]{2,30}$")]
    private static partial Regex ActionPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$")]
    private static partial Regex ObjectPattern();

    /// <summary>
    /// <c>docker events</c> for the last <paramref name="hours"/>, or all that Docker still has (null); it exits at the end of the window because of
    /// <c>--until</c>. A filter that is not one of the known types, not a plain action word or not a plain name is dropped, so nothing of it reaches the
    /// shell. Nothing stands behind it in a pipe: its exit code tells whether Docker answered.
    /// </summary>
    public static string Command(string dockerHead, int? hours, string? type = null, string? action = null, string? container = null)
    {
        var filters = string.Empty;
        if (type is not null && Types.Contains(type))
        {
            filters += " --filter type=" + type;
        }

        if (action is not null && ActionPattern().IsMatch(action))
        {
            filters += " --filter event=" + action;
        }

        if (container is not null && ObjectPattern().IsMatch(container))
        {
            filters += " --filter container=" + VolumeFileCommands.ShellQuote(container);
        }

        return VolumeCommands.PathPrefix + dockerHead + " events --since " + (hours is { } h ? Math.Clamp(h, 1, 168) : 24 * 365).ToString(CultureInfo.InvariantCulture)
               + "h --until 0s" + filters + " --format '{{json .}}'";
    }

    /// <summary>Why this is no answer of Docker, or null: the command failed, or it said something and none of it is an event.</summary>
    public static string? Problem(bool ok, string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToLookup(l => l.StartsWith('{'));
        return ok && lines[true].Any() ? null
            : lines[false].FirstOrDefault(l => !l.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase)) ?? (ok ? null : "docker events failed");
    }

    /// <summary>The JSON lines of <c>docker events --format '{{json .}}'</c>, newest first; a line that is no event is skipped.</summary>
    public static IReadOnlyList<DockerEvent> Parse(string output)
    {
        var list = new List<DockerEvent>();
        foreach (var line in output.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0 || text[0] != '{')
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

                var type = (Str(root, "Type") ?? "container").ToLowerInvariant();
                var action = Str(root, "Action") ?? Str(root, "status") ?? string.Empty;
                var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
                var colon = action.IndexOf(':');
                if (colon > 0)
                {
                    // "health_status: healthy", "exec_start: sh -c ..."
                    attributes[action[..colon].Trim()] = action[(colon + 1)..].Trim();
                    action = action[..colon];
                }

                action = action.Trim().ToLowerInvariant();
                if (action.Length == 0)
                {
                    continue;
                }

                var id = Str(root, "id") ?? string.Empty;
                if (root.TryGetProperty("Actor", out var actor) && actor.ValueKind == JsonValueKind.Object)
                {
                    id = Str(actor, "ID") ?? id;
                    if (actor.TryGetProperty("Attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var a in attrs.EnumerateObject())
                        {
                            if (a.Value.ValueKind == JsonValueKind.String)
                            {
                                attributes.TryAdd(a.Name, a.Value.GetString()!);
                            }
                        }
                    }
                }

                if (Str(root, "from") is { } from)
                {
                    attributes.TryAdd("image", from); // an old daemon has no Actor
                }

                var time = root.TryGetProperty("timeNano", out var nano) && nano.TryGetInt64(out var ns)
                    ? DateTime.UnixEpoch.AddTicks(ns / 100)
                    : root.TryGetProperty("time", out var sec) && sec.TryGetInt64(out var s) ? DateTime.UnixEpoch.AddSeconds(s) : DateTime.MinValue;

                // The name: a container's and a network's attribute "name"; an image and a volume are named by their id.
                var name = attributes.TryGetValue("name", out var n) ? n : type is "image" or "volume" ? id : null;
                list.Add(new DockerEvent(DateTime.SpecifyKind(time, DateTimeKind.Utc), type, action, id, name, attributes));
            }
            catch (JsonException)
            {
            }
        }

        // A die within a minute after a kill of the same container is the end of a stop (docker stop, compose down), as the alerts see it.
        var ordered = list.OrderBy(e => e.TimeUtc).ToList();
        var lastKill = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            if (e.Type == "container" && e.Action == "kill")
            {
                lastKill[e.Id] = e.TimeUtc;
            }
            else if (e.Type == "container" && e.Action == "die" && lastKill.Remove(e.Id, out var killed) && e.TimeUtc - killed <= TimeSpan.FromMinutes(1))
            {
                ordered[i] = e with { Attributes = new Dictionary<string, string>(e.Attributes, StringComparer.Ordinal) { [DockerEvent.StoppedAttribute] = "true" } };
            }
        }

        ordered.Reverse();
        return ordered;
    }

    /// <summary>How short a container of the helper image lives that is one of MatDock's own, for the runs of a MatDock that did not label them yet.</summary>
    private static readonly TimeSpan HelperLife = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The events without those of MatDock's own helper containers (<see cref="HelperContainers"/>), nor what networks and volumes report about them. The
    /// readings of a host over the Docker API alone start one every half minute, and the events of its owner would drown between them.
    /// </summary>
    public static IReadOnlyList<DockerEvent> WithoutHelpers(IReadOnlyList<DockerEvent> events, string helperImage)
    {
        var containers = events.Where(e => e.Type == "container").ToList();
        var helpers = containers.Where(e => e.IsHelper).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var life in containers.Where(e => e.Image == helperImage && e.Action is "create" or "destroy").GroupBy(e => e.Id))
        {
            if (life.Any(e => e.Action == "create") && life.Any(e => e.Action == "destroy") && life.Max(e => e.TimeUtc) - life.Min(e => e.TimeUtc) < HelperLife)
            {
                helpers.Add(life.Key);
            }
        }

        return helpers.Count == 0 ? events : events.Where(e => !helpers.Contains(e.Type == "container" ? e.Id : e.Container ?? string.Empty)).ToList();
    }

    /// <summary>The events that contain <paramref name="text"/> in their action, name, image or id (empty = all).</summary>
    public static IReadOnlyList<DockerEvent> Matching(IReadOnlyList<DockerEvent> events, string? text)
        => string.IsNullOrWhiteSpace(text)
            ? events
            : events.Where(e => new[] { e.Action, e.Label, e.Name, e.Image, e.Id, e.Container }
                .Any(v => v?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true)).ToList();
}
