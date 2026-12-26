using MatDock.Core.Docker;
using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests;

/// <summary>What the pages make of <c>docker events</c>: MatDock's own helper containers stay out, and a stop, a start or a restart is one line.</summary>
public class EventViewTests
{
    private static readonly DateTime Start = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private static DockerEvent Event(string action, int second, string id = "web", string type = "container", params (string Key, string Value)[] attributes)
        => new(Start.AddSeconds(second), type, action, id, id, attributes.ToDictionary(a => a.Key, a => a.Value));

    private static List<string> Told(params DockerEvent[] events) => EventView.Tell(events).Select(v => $"{v.Name} {v.Action}").ToList();

    [Fact]
    public void A_stop_a_start_and_a_restart_are_one_line_each()
    {
        var stopped = (DockerEvent.StoppedAttribute, "true");
        Assert.Equal(["web stopped"], Told(Event("kill", 0), Event("die", 9, attributes: [("exitCode", "137"), stopped]), Event("stop", 10)));
        Assert.Equal(["web started"], Told(Event("create", 0), Event("rename", 1), Event("start", 2)));
        Assert.Equal(["web restarted"], Told(Event("kill", 0), Event("die", 1, attributes: [("exitCode", "0"), stopped]), Event("stop", 1), Event("start", 2), Event("restart", 2)));

        // Another container in between does not matter; what lies apart is told apart.
        Assert.Equal(["db stopped", "web stopped"], Told(Event("kill", 0), Event("kill", 1, "db"), Event("die", 2, attributes: stopped), Event("die", 3, "db", attributes: stopped)));
        Assert.Equal(["web started", "web created"], Told(Event("create", 0), Event("start", 300)));
        Assert.Equal(["web got a signal"], Told(Event("kill", 0, attributes: ("signal", "1"))));
    }

    [Fact]
    public void A_crash_stays_a_problem_each_time_it_happens()
    {
        var lines = EventView.Tell([Event("die", 0, attributes: ("exitCode", "1")), Event("start", 1), Event("die", 5, attributes: ("exitCode", "1"))]);
        Assert.Equal(["failed", "started", "failed"], lines.Select(l => l.Action));
        Assert.Equal([true, false, true], lines.Select(l => l.IsProblem));
        Assert.Equal("exit code 1", lines[0].Detail);
        Assert.Equal("Container failed", lines[0].What);
    }

    [Fact]
    public void The_helper_containers_of_MatDock_and_their_networks_are_left_out()
    {
        DockerEvent[] events =
        [
            Event("create", 0, "labelled", attributes: (HelperContainers.Label, "1")),
            Event("connect", 0, "net", "network", ("container", "labelled")),
            // Of a MatDock that did not label them yet: its helper image, gone within a minute.
            Event("create", 10, "old", attributes: ("image", "busybox")), Event("start", 10, "old", attributes: ("image", "busybox")),
            Event("destroy", 12, "old", attributes: ("image", "busybox")),
            // Somebody's own: it lives longer, or uses another image.
            Event("create", 20, "mine", attributes: ("image", "busybox")), Event("destroy", 200, "mine", attributes: ("image", "busybox")),
            Event("create", 30, "job", attributes: ("image", "alpine")), Event("destroy", 31, "job", attributes: ("image", "alpine")),
            Event("connect", 32, "net", "network", ("container", "job")),
        ];

        var rest = DockerEvents.WithoutHelpers(events, "busybox");
        Assert.Equal(["mine", "mine", "job", "job", "net"], rest.Select(e => e.Id));
        Assert.True(events[0].IsHelper);
        Assert.False(events[2].IsHelper);
    }

    [Fact]
    public void Probes_and_reads_are_not_important_and_a_mount_only_when_asked_for()
    {
        Assert.All(["exec_start", "exec_die", "top", "attach", "archive-path"], a => Assert.False(EventView.IsImportant(Event(a, 0))));
        Assert.True(EventView.IsImportant(Event("oom", 0)));
        Assert.False(EventView.IsImportant(Event("mount", 0, "data", "volume")));
        Assert.True(EventView.IsImportant(Event("mount", 0, "data", "volume"), "volume"));
    }

    [Fact]
    public void An_old_daemon_has_no_actor_and_noise_is_skipped()
    {
        var e = Assert.Single(DockerEvents.Parse("""
            not json
            {"status":"die","id":"aaaaaaaaaaaa0000","from":"redis","Type":"container","time":1700000123}
            """));
        Assert.Equal(("die", "redis", "aaaaaaaaaaaa0000"), (e.Action, e.Image, e.Id));
        Assert.Equal("aaaaaaaaaaaa", EventView.Of(e).Name); // no name: the short id
        Assert.Equal("Container stopped", EventView.Of(e).What);
    }
}
