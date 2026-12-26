using MatDock.Core.Docker;
using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests;

/// <summary>What MatDock remembers of the events of a host: Docker keeps only its last 256, and "nothing happened" is said only of a time that is known.</summary>
public class HostEventsTests
{
    private const string Helper = "busybox";
    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    private static DockerEvent Event(string action, double minutesAgo, string name = "web", string image = "nginx")
        => new(Now.AddMinutes(-minutesAgo), "container", action, name, name, new Dictionary<string, string> { ["name"] = name, ["image"] = image });

    /// <summary>What a Docker that had to forget answers with (a full one with a few less than it keeps): the oldest <paramref name="oldest"/> minutes old.</summary>
    private static List<DockerEvent> Full(double oldest, double newest = 0, int count = DockerEvents.DaemonKeeps)
        => Enumerable.Range(0, count).Select(i => Event("exec_die", oldest - (oldest - newest) * i / (count - 1))).ToList();

    [Fact]
    public void A_day_is_known_when_docker_still_has_what_was_before_it()
    {
        var events = HostEvents.After(null, [Event("start", 30), Event("stop", 25 * 60)], Helper, Now);

        Assert.True(events.SinceUtc < Now - HostEvents.Keep);
        Assert.Equal("start", Assert.Single(events.Events).Action);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(250)] // a full Docker answers with fewer than it keeps, too
    [InlineData(2)]   // and one that was just started has forgotten all before it
    public void An_answer_says_from_when_on_it_is_known(int count)
    {
        var events = HostEvents.After(null, Full(oldest: 6, count: count), Helper, Now);

        Assert.Empty(events.Events); // health probes and the like are not kept
        Assert.Equal(Now.AddMinutes(-6), events.SinceUtc);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(250)]
    public void An_answer_that_overlaps_does_not_make_the_time_before_known(int count)
    {
        var before = HostEvents.After(null, Full(oldest: 6), Helper, Now);

        var later = HostEvents.After(before, Full(oldest: 4, newest: -2, count: count), Helper, Now.AddMinutes(2));

        Assert.Equal(Now.AddMinutes(-6), later.SinceUtc);
    }

    [Fact]
    public void No_answer_with_events_claims_nothing_of_the_past()
        => Assert.Equal(Now, HostEvents.After(HostEvents.After(null, [Event("stop", 60)], Helper, Now.AddMinutes(-5)), [], Helper, Now).SinceUtc);

    [Fact]
    public void More_than_can_be_kept_shortens_the_time_that_is_known()
    {
        var events = HostEvents.After(null, Enumerable.Range(0, HostEvents.Most + 5).Select(i => Event("start", i)).ToList(), Helper, Now);

        Assert.Equal(HostEvents.Most, events.Events.Count);
        Assert.Equal(Now.AddMinutes(-(HostEvents.Most - 1)), events.SinceUtc);
    }

    [Fact]
    public void What_docker_forgot_stays_until_it_is_a_day_old()
    {
        var before = HostEvents.After(null, [Event("die", 23 * 60 + 58), Event("stop", 60), Event("exec_die", 5)], Helper, Now);

        var later = HostEvents.After(before, Full(oldest: 6), Helper, Now);
        Assert.Equal(["stop", "die"], later.Events.Select(e => e.Action));
        Assert.Equal(before.SinceUtc, later.SinceUtc); // the two answers overlap: nothing is missing between them

        var tomorrow = Now.AddMinutes(5);
        Assert.Equal("stop", Assert.Single(HostEvents.After(later, Full(oldest: 1, newest: -5), Helper, tomorrow).Events).Action);
    }

    [Fact]
    public void A_gap_between_two_answers_is_said()
    {
        var before = HostEvents.After(null, [Event("stop", 60)], Helper, Now);

        var later = HostEvents.After(before, Full(oldest: 6), Helper, Now);

        Assert.Equal("stop", Assert.Single(later.Events).Action); // still told ...
        Assert.Equal(Now.AddMinutes(-6), later.SinceUtc);         // ... but what came after it is not known
    }

    [Theory]
    [InlineData(false, "failed to connect to the docker API at tcp://box:2375: lookup box on 127.0.0.11:53: no such host", true)] // Docker 29
    [InlineData(false, "failed to connect to the docker API at unix:///var/run/docker.sock; check if the path is correct and if the daemon is running: dial unix /var/run/docker.sock: connect: no such file or directory", true)]
    [InlineData(true, "Cannot connect to the Docker daemon at tcp://box:2375. Is the docker daemon running?", true)] // words and no event, whatever the exit code
    [InlineData(false, "", true)]
    [InlineData(false, "{\"Type\":\"container\",\"Action\":\"die\"}\nunexpected EOF", true)]
    [InlineData(true, "", false)]
    [InlineData(true, "WARNING: Error loading config file", false)]
    [InlineData(true, "{\"Type\":\"container\",\"Action\":\"die\",\"Actor\":{\"Attributes\":{\"name\":\"connection refused\"}}}", false)]
    public void An_error_is_not_an_empty_day(bool ok, string output, bool problem)
        => Assert.Equal(problem, DockerEvents.Problem(ok, output) is not null);
}
