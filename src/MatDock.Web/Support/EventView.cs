using System.Globalization;
using MatDock.Core.Docker;

namespace MatDock.Web.Support;

/// <summary>
/// An event of an engine as the pages tell it: "Container started", "Image pulled". Docker reports a stop as three events (kill, die, stop), a start of a
/// new container as two and a restart as five; <see cref="Tell"/> makes one line of each. The API and MCP hand out Docker's own words.
/// </summary>
/// <param name="Subject">What it happened to: Container, Image, Volume, Network …</param>
/// <param name="Action">What happened, for behind the subject or a name: "started".</param>
/// <param name="Detail">What explains it: an exit code, the command that ran.</param>
public sealed record EventView(DockerEvent Event, string Subject, string Action, bool IsProblem = false, string? Detail = null)
{
    /// <summary>What belongs to one start or stop lies closer together than this; the same bound tells the end of a stop from a crash (<see cref="DockerEvents.Parse"/>).</summary>
    private static readonly TimeSpan Together = TimeSpan.FromMinutes(1);

    public string What => $"{Subject} {Action}";

    /// <summary>The name to show: an id is cut to what Docker shows of it.</summary>
    public string Name => Event.Name is { Length: > 0 } name && !name.StartsWith("sha256:", StringComparison.Ordinal) ? name : Short(Event.Name ?? Event.Id);

    /// <summary>
    /// Whether an event is worth a line by itself. The probes of health checks and pure reads never are; what a volume or a network reports of every start
    /// and stop only when the list was asked for that type.
    /// </summary>
    public static bool IsImportant(DockerEvent e, string? askedType = null) => !e.IsProbe && e.Action switch
    {
        "top" or "attach" or "detach" or "resize" or "archive-path" or "extract-to-dir" or "export" or "copy" => false,
        "mount" or "unmount" or "connect" or "disconnect" => askedType == e.Type,
        _ => true,
    };

    /// <summary>What a page shows by itself: the important events, without MatDock's own helper containers, still one by one (<see cref="Tell"/> makes lines of them).</summary>
    public static IEnumerable<DockerEvent> Worth(IReadOnlyList<DockerEvent> events, string helperImage, string? askedType = null)
        => DockerEvents.WithoutHelpers(events, helperImage).Where(e => IsImportant(e, askedType));

    /// <summary>The events (in any order) as lines, newest first, with those of one start, stop or restart told once.</summary>
    public static IReadOnlyList<EventView> Tell(IEnumerable<DockerEvent> events)
    {
        var lines = new List<EventView?>();
        var last = new Dictionary<string, List<int>>(StringComparer.Ordinal); // the lines of a container, by its id

        foreach (var e in events.OrderBy(e => e.TimeUtc))
        {
            var own = e.Type != "container" ? null : last.TryGetValue(e.Id, out var known) ? known : last[e.Id] = [];
            // The line before this one of the same container, when it belongs together.
            EventView? Before(int back) => own is not null && own.Count >= back && lines[own[^back]] is { } line && e.TimeUtc - line.Event.TimeUtc <= Together ? line : null;
            void Merge(EventView line) => lines[own![^1]] = line;

            switch (e.Action)
            {
                case "kill" or "die" or "stop" when Before(1) is { Event.Action: "kill" or "die" or "stop" } stopping:
                    // The die says how it ended.
                    Merge(Of((stopping.Event.Action == "die" ? stopping.Event : e) with { TimeUtc = e.TimeUtc }));
                    continue;
                case "rename" or "start" when Before(1) is { Event.Action: "create" }: // compose makes a container under another name first
                    Merge(Of(e.Action == "start" ? e : e with { Action = "create" }));
                    continue;
                case "restart" when Before(1) is { Event.Action: "start" }:
                    if (Before(2) is { Event.Action: "die" or "stop" })
                    {
                        lines[own![^2]] = null;
                    }

                    Merge(Of(e));
                    continue;
            }

            own?.Add(lines.Count);
            lines.Add(Of(e));
        }

        lines.Reverse();
        return lines.OfType<EventView>().OrderByDescending(l => l.Event.TimeUtc).ToList();
    }

    /// <summary>Whether <paramref name="text"/> is in what the line says or in what Docker reported (empty = yes).</summary>
    public bool Matches(string? text)
        => string.IsNullOrWhiteSpace(text) || What.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)
           || Detail?.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase) == true || DockerEvents.Matching([Event], text).Count > 0;

    /// <summary>One event in words, as it is.</summary>
    public static EventView Of(DockerEvent e)
    {
        var subject = e.Type.Length > 0 ? char.ToUpperInvariant(e.Type[0]) + e.Type[1..] : "Engine";
        EventView View(string action, string? detail = null) => new(e, subject, action, e.IsProblem, detail);
        return e.Action switch
        {
            "create" => View("created"),
            "start" => View("started"),
            "restart" => View("restarted"),
            "die" when e.IsProblem => View("failed", $"exit code {e.ExitCode}"),
            "stop" or "die" => View("stopped"),
            // Alone it stopped nothing: a signal the app understands (reload), or its end is yet to come.
            "kill" => View("got a signal", e.Attributes.TryGetValue("signal", out var signal) ? $"signal {signal}" : null),
            "oom" => View("ran out of memory"),
            "pause" => View("paused"),
            "unpause" => View("resumed"),
            "destroy" or "remove" or "delete" => View("removed"),
            "rename" => View("renamed", e.Attributes.TryGetValue("oldName", out var old) ? $"was {old.TrimStart('/')}" : null),
            "update" => View("changed"),
            "health_status" => View(e.Attributes.GetValueOrDefault("health_status") ?? "health changed"),
            "exec_create" => View("command prepared", e.Attributes.GetValueOrDefault("exec_create")),
            "exec_start" => View("command started", e.Attributes.GetValueOrDefault("exec_start")),
            "exec_die" => View("command ended", e.ExitCode is { } code ? $"exit code {code}" : null),
            "pull" => View("pulled"),
            "push" => View("pushed"),
            "tag" => View("tagged"),
            "untag" => View("untagged"),
            "save" => View("saved"),
            "load" => View("loaded"),
            "import" => View("imported"),
            "prune" => View("pruned", e.Attributes.TryGetValue("reclaimed", out var bytes) && long.TryParse(bytes, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
                ? $"{Ui.Size(b)} freed" : null),
            "mount" => View("mounted", Of(e.Container)),
            "unmount" => View("unmounted", Of(e.Container)),
            "connect" => View("connected", Of(e.Container)),
            "disconnect" => View("disconnected", Of(e.Container)),
            "reload" => View("reloaded"),
            _ => View(e.Action.Replace('_', ' ')),
        };

        static string? Of(string? container) => container is null ? null : $"container {Short(container)}";
    }

    private static string Short(string id)
    {
        var plain = id.StartsWith("sha256:", StringComparison.Ordinal) ? id["sha256:".Length..] : id;
        return plain.Length > 12 && plain.All(Uri.IsHexDigit) ? plain[..12] : plain;
    }
}
