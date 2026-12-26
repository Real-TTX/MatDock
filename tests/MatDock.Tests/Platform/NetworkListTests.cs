using System.Net;
using MatDock.Core.Entities;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// The networks of a host: a network with a running container is in use, one only stopped containers are on is said so and never ticked by itself, Docker's own
/// are never offered; what is deleted is exactly what was ticked and still may go.
/// </summary>
public sealed class NetworkListTests : IClassFixture<NetworkListTests.Site>
{
    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            EnvId = App.AddLocalEnvironment("net-host");
            App.Hosts.Respond = command => command.Contains("network inspect", StringComparison.Ordinal) ? Inspect
                : command.Contains("{{.Networks}}", StringComparison.Ordinal) ? "live-web\tlive_net\nsleeping-web\tsleeping_net\nhosted\thost"
                : null;
        }

        public MatDockFactory App { get; }
        public long EnvId { get; }

        public void Dispose() => App.Dispose();
    }

    private static string Network(string name, string driver = "bridge", string containers = "")
        => $$"""
            { "Name": "{{name}}", "Id": "{{name}}-id", "Driver": "{{driver}}", "Created": "2026-12-01T10:00:00Z", "Labels": {}, "Containers": { {{containers}} } }
            """;

    private static readonly string Inspect = "[" + string.Join(',',
        Network("bridge"), Network("host", "host"), Network("none", "null"), Network("empty_net"), Network("sleeping_net"),
        Network("live_net", containers: """
            "c1": { "Name": "live-web", "IPv4Address": "172.20.0.2/16" }
            """)) + "]";

    private readonly Site _site;

    public NetworkListTests(Site site) => _site = site;

    private async Task<HttpClient> SignInAsync(UserRole role = UserRole.Admin)
    {
        var browser = _site.App.Browser();
        var html = await browser.GetStringAsync("/Account/Login");
        var (user, password) = (MatDockFactory.Admin, MatDockFactory.AdminPassword);
        if (role != UserRole.Admin)
        {
            (user, password) = ("net-" + role, "UserPass123!");
            SignIn.AddUser(_site.App, user, password, role);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html, user, password)).StatusCode);
        return browser;
    }

    private string Value(string network) => $"{_site.EnvId}|{network}";

    [Fact]
    public async Task The_list_says_what_uses_a_network_and_offers_only_the_unused_ones()
    {
        var browser = await SignInAsync();

        var all = await browser.GetStringAsync("/Networks");
        Assert.Contains(">live-web</a>", all);
        Assert.Contains(">sleeping-web</a>", all); // a stopped container keeps its network
        Assert.Contains("aria-label=\"Delete empty_net\"", all);
        Assert.DoesNotContain("aria-label=\"Delete live_net\"", all);
        Assert.DoesNotContain("aria-label=\"Delete sleeping_net\"", all);
        Assert.DoesNotContain("aria-label=\"Delete bridge\"", all);
        Assert.True(all.IndexOf("network=live_net", StringComparison.Ordinal) < all.IndexOf("network=bridge", StringComparison.Ordinal)); // Docker's own last

        var unused = await browser.GetStringAsync("/Networks?Status=unused");
        Assert.Contains("network=empty_net", unused);
        Assert.DoesNotContain("network=live_net", unused);
        Assert.DoesNotContain("network=bridge", unused);
    }

    [Fact]
    public async Task Prune_ticks_the_empty_ones_and_only_offers_those_of_stopped_containers()
    {
        var page = await (await SignInAsync()).GetStringAsync("/Networks/Prune");

        Assert.Matches($"value=\"{_site.EnvId}\\|empty_net\"[^>]*checked", page);
        Assert.Contains("Only used by stopped containers", page);
        Assert.Contains($"value=\"{Value("sleeping_net")}\"", page);
        Assert.DoesNotMatch($"value=\"{_site.EnvId}\\|sleeping_net\"[^>]*checked", page);
        Assert.DoesNotContain(Value("live_net"), page);
        Assert.DoesNotContain(Value("bridge"), page);
        Assert.Contains("Delete 1 network<", page);
    }

    [Fact]
    public async Task Prune_deletes_what_was_ticked_but_nothing_in_use_and_nothing_of_Docker()
    {
        var browser = await SignInAsync();
        var page = await browser.GetStringAsync("/Networks/Prune");
        _site.App.Connection.Removed.Clear();

        var post = await browser.PostAsync("/Networks/Prune", new FormUrlEncodedContent(new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", SignIn.AntiforgeryToken(page)),
            new("ids", Value("sleeping_net")), new("ids", Value("live_net")), new("ids", Value("bridge")), new("ids", "999|empty_net"),
        }));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Equal(["network:sleeping_net"], _site.App.Connection.Removed);
        Assert.Contains("live_net: in use now, or gone", await post.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Two_networks_of_one_name_are_told_apart_by_their_id()
    {
        using var app = new MatDockFactory();
        var env = app.AddLocalEnvironment("twin-host");
        var twins = "[" + Network("twin").Replace("twin-id", "aaaaaaaaaaaa1111", StringComparison.Ordinal) + "," + Network("twin").Replace("twin-id", "bbbbbbbbbbbb2222", StringComparison.Ordinal) + "]";
        app.Hosts.Respond = command => command.Contains("network inspect", StringComparison.Ordinal) ? twins : null;
        var browser = app.Browser();
        await SignIn.PostLocalFormAsync(browser, "/Account/Login", await browser.GetStringAsync("/Account/Login"));

        var page = await browser.GetStringAsync("/Networks/Prune");
        Assert.Contains($"value=\"{env}|aaaaaaaaaaaa1111\"", page);
        var post = await browser.PostAsync("/Networks/Prune", new FormUrlEncodedContent(new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", SignIn.AntiforgeryToken(page)), new("ids", $"{env}|bbbbbbbbbbbb2222"),
        }));

        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Equal(["network:bbbbbbbbbbbb2222"], app.Connection.Removed);
    }

    [Fact]
    public async Task Prune_offers_nothing_when_the_stopped_containers_could_not_be_read()
    {
        _site.App.Hosts.Fails = command => command.Contains("{{.Networks}}", StringComparison.Ordinal);
        try
        {
            var page = await (await SignInAsync()).GetStringAsync("/Networks/Prune");

            Assert.DoesNotContain("name=\"ids\"", page);
            Assert.Contains("net-host</a> does not answer: ", page);
        }
        finally
        {
            _site.App.Hosts.Fails = null;
        }
    }

    [Fact]
    public async Task Connecting_is_for_admins_and_not_for_a_network_of_Docker()
    {
        var address = $"/Networks/Connect?envId={_site.EnvId}&network=";

        Assert.StartsWith("/Account/AccessDenied", SignIn.Path(await (await SignInAsync(UserRole.User)).GetAsync(address + "live_net")));
        var admin = await SignInAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(address + "live_net")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(address + "bridge")).StatusCode);
    }
}
