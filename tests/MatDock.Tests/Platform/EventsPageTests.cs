using System.Net;
using MatDock.Core.Docker;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>The events of the engines: the command keeps its filters out of the shell, the parser reads every type, the page filters and links.</summary>
public sealed class EventsPageTests : IClassFixture<EventsPageTests.Site>
{
    private const string Output = """
        {"Type":"container","Action":"start","Actor":{"ID":"runnerid0001aaaa","Attributes":{"name":"runner","image":"nginx:1.27"}},"time":1761300000,"timeNano":1761300000000000000}
        {"Type":"container","Action":"exec_start: pg_isready -U shop","Actor":{"ID":"dbid00000001bbbb","Attributes":{"name":"db","image":"postgres:17"}},"time":1761300030,"timeNano":1761300030000000000}
        {"Type":"container","Action":"die","Actor":{"ID":"runnerid0001aaaa","Attributes":{"name":"runner","image":"nginx:1.27","exitCode":"137"}},"time":1761300060,"timeNano":1761300060000000000}
        {"Type":"container","Action":"health_status: unhealthy","Actor":{"ID":"dbid00000001bbbb","Attributes":{"name":"db","image":"postgres:17"}},"time":1761300090,"timeNano":1761300090000000000}
        {"Type":"image","Action":"pull","Actor":{"ID":"redis:7","Attributes":{"name":"redis"}},"time":1761300120,"timeNano":1761300120000000000}
        {"Type":"network","Action":"connect","Actor":{"ID":"netid0000001","Attributes":{"name":"shop_default","container":"runnerid0001aaaa","type":"bridge"}},"time":1761300180,"timeNano":1761300180000000000}
        {"Type":"volume","Action":"create","Actor":{"ID":"shop_data","Attributes":{"driver":"local"}},"time":1761300240,"timeNano":1761300240000000000}
        {"Type":"container","Action":"create","Actor":{"ID":"helperid0001","Attributes":{"name":"matdock-stats","image":"busybox","matdock.helper":"1"}},"time":1761300300,"timeNano":1761300300000000000}
        {"Type":"network","Action":"disconnect","Actor":{"ID":"netid0000001","Attributes":{"name":"shop_default","container":"helperid0001","type":"bridge"}},"time":1761300301,"timeNano":1761300301000000000}
        {"Type":"container","Action":"destroy","Actor":{"ID":"helperid0001","Attributes":{"name":"matdock-stats","image":"busybox","matdock.helper":"1"}},"time":1761300302,"timeNano":1761300302000000000}
        not json
        """;

    /// <summary>The first event of <see cref="Output"/>, in the page an hour ago.</summary>
    private static readonly DateTime First = new(2025, 10, 24, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = DateTime.UtcNow.AddHours(-1);

    private static string Recent(string output)
        => System.Text.RegularExpressions.Regex.Replace(output, "\"time(Nano)?\":(17613[0-9]{5})([0-9]*)",
            m => $"\"time{m.Groups[1].Value}\":{long.Parse(m.Groups[2].Value) + (long)(Start - First).TotalSeconds}{m.Groups[3].Value}");

    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            EnvId = App.AddLocalEnvironment("events-host");
            App.Hosts.Respond = command => command.Contains(" events --since ", StringComparison.Ordinal) ? Recent(Output) : null;
        }

        public MatDockFactory App { get; }
        public long EnvId { get; }

        public void Dispose() => App.Dispose();
    }

    private readonly Site _site;

    public EventsPageTests(Site site) => _site = site;

    private async Task<HttpClient> SignInAsync()
    {
        var browser = _site.App.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    [Fact]
    public void The_command_takes_only_known_filters()
    {
        var command = DockerEvents.Command("docker", 24, "container", "die", "runner");
        Assert.Contains(" events --since 24h --until 0s --filter type=container --filter event=die --filter container='runner' --format '{{json .}}'", command);
        Assert.EndsWith("'{{json .}}'", command); // nothing behind it in a pipe: the exit code is the one of Docker
        Assert.Contains("--since 8760h", DockerEvents.Command("docker", null, null, null, null));

        var hostile = DockerEvents.Command("docker", 9999, "container; id", "die; id", "x'; id");
        Assert.Contains("--since 168h", hostile);
        Assert.DoesNotContain("--filter", hostile);
    }

    [Fact]
    public void The_parser_reads_every_type_newest_first()
    {
        var events = DockerEvents.Parse(Output);

        Assert.Equal(10, events.Count);
        Assert.Equal(["volume", "network", "image", "container", "container", "container", "container"], events.Skip(3).Select(e => e.Type));
        var probe = events.Single(e => e.IsProbe);
        Assert.Equal(("exec_start", "pg_isready -U shop"), (probe.Action, probe.Attributes["exec_start"]));

        var volume = events[3];
        Assert.Equal("shop_data", volume.Name);
        var network = events[4];
        Assert.Equal(("shop_default", "runnerid0001aaaa"), (network.Name, network.Container));

        var unhealthy = events.Single(e => e.Action == "health_status");
        Assert.True(unhealthy.IsProblem);
        Assert.Equal("health: unhealthy", unhealthy.Label);

        var died = events.Single(e => e.Action == "die");
        Assert.True(died.IsProblem);
        Assert.Equal("137", died.ExitCode);
        Assert.False(events.Single(e => e.Action == "start").IsProblem);

        Assert.Equal(new DateTime(2025, 10, 24, 10, 0, 0, DateTimeKind.Utc), events[^1].TimeUtc);
        Assert.Equal(2, DockerEvents.Matching(events, "postgres").Count);

        // A die right after a kill is the end of a stop, not a problem.
        var stopped = DockerEvents.Parse("""
            {"Type":"container","Action":"kill","Actor":{"ID":"abc","Attributes":{"name":"web","signal":"15"}},"timeNano":1761300000000000000}
            {"Type":"container","Action":"die","Actor":{"ID":"abc","Attributes":{"name":"web","exitCode":"137"}},"timeNano":1761300010000000000}
            """);
        Assert.False(stopped.Single(e => e.Action == "die").IsProblem);
    }

    [Fact]
    public async Task The_page_lists_the_events_and_links_to_the_objects()
    {
        var html = await (await (await SignInAsync()).GetAsync($"/Events?EnvId={_site.EnvId}")).Content.ReadAsStringAsync();

        // Not the health probe, nor what the network reports of a start; the helper container of MatDock itself neither.
        Assert.Contains("5 events", html);
        Assert.Contains($"/Containers/ContainerDetail?envId={_site.EnvId}&amp;id=runnerid0001aaaa", html);
        Assert.Contains($"/Volumes/Detail?envId={_site.EnvId}&amp;volume=shop_data", html);
        Assert.Contains("exit code 137", html);
        Assert.Contains("Container unhealthy", html);
        Assert.Contains("Image pulled", html);
        Assert.Matches("Today|Yesterday", html); // the head of the day: a row has the time alone
        Assert.DoesNotContain("matdock-stats", html);

        var networks = await (await (await SignInAsync()).GetAsync($"/Events?EnvId={_site.EnvId}&Type=network")).Content.ReadAsStringAsync();
        Assert.Contains("Network connected", networks);
        Assert.Contains($"/Networks/Detail?envId={_site.EnvId}&amp;network=shop_default", networks);
    }

    [Fact]
    public async Task The_filters_narrow_the_list()
    {
        var browser = await SignInAsync();

        var problems = await (await browser.GetAsync($"/Events?EnvId={_site.EnvId}&Show=problems")).Content.ReadAsStringAsync();
        Assert.Contains("2 events", problems);

        var search = await (await browser.GetAsync($"/Events?EnvId={_site.EnvId}&Q=redis")).Content.ReadAsStringAsync();
        Assert.Contains("1 event<", search);

        // The probes of health checks only with "Everything".
        var everything = await (await browser.GetAsync($"/Events?EnvId={_site.EnvId}&Show=all")).Content.ReadAsStringAsync();
        Assert.Contains("10 events", everything);
        Assert.Contains("matdock-stats", everything);
        Assert.DoesNotContain("id=helperid0001", everything); // removed since: there is no page of it
        Assert.Contains("pg_isready -U shop", everything);

        var images = await browser.GetStringAsync($"/Events?EnvId={_site.EnvId}&Type=image");
        Assert.Contains("1 event<", images);
        Assert.Contains("Image pulled", images);

        foreach (var container in new[] { "runner", "runnerid0001" })
        {
            var one = await browser.GetStringAsync($"/Events?EnvId={_site.EnvId}&Container={container}");
            Assert.Contains("2 events", one);
            Assert.DoesNotContain("Container unhealthy", one);
        }
    }

    /// <summary>Docker had to forget what was before an hour ago: every view of a longer time says so, also a filtered one, and one it covers does not.</summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("&Type=container", true)]
    [InlineData("&Container=nobody", true)]
    [InlineData("&Show=all", true)]
    [InlineData("&Type=network&Hours=6", true)]
    [InlineData("&Hours=168", true)]
    [InlineData("&Hours=1", false)]
    public async Task From_when_on_the_events_are_known_is_said_whatever_the_filters(string query, bool said)
    {
        var html = await (await SignInAsync()).GetStringAsync($"/Events?EnvId={_site.EnvId}{query}");
        Assert.Equal(said, html.Contains("may be missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_long_list_has_pages()
    {
        using var app = new MatDockFactory();
        var env = app.AddLocalEnvironment("busy-host");
        app.Hosts.Respond = command => command.Contains(" events --since ", StringComparison.Ordinal)
            ? string.Join("\n", Enumerable.Range(0, 60).Select(i => $$$"""{"Type":"container","Action":"start","Actor":{"ID":"id{{{i:000}}}","Attributes":{"name":"box{{{i:000}}}"}},"time":{{{DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60 + i}}}}"""))
            : null;
        var browser = app.Browser();
        var login = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        await SignIn.PostLocalFormAsync(browser, "/Account/Login", login);

        var first = await (await browser.GetAsync($"/Events?EnvId={env}")).Content.ReadAsStringAsync();
        Assert.Contains("60 events", first);
        Assert.Contains("box059", first);
        Assert.DoesNotContain("box009", first);
        var second = await (await browser.GetAsync($"/Events?EnvId={env}&p=2")).Content.ReadAsStringAsync();
        Assert.Contains("box009", second);
        Assert.DoesNotContain("box059", second);
    }

    [Fact]
    public async Task The_menu_leads_to_the_events()
    {
        var browser = await SignInAsync();
        var dashboard = await (await browser.GetAsync("/")).Content.ReadAsStringAsync();
        Assert.Contains("href=\"/Events\"", dashboard);
    }
}
