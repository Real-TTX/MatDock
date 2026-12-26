using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatDock.Core.Entities;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>What the pages say when a host does not answer, or answers that something is gone: the reason, once, and never "there is nothing".</summary>
public sealed class HostAnswersTests : IDisposable
{
    private const string Silent = "Cannot connect to the Docker daemon at tcp://box:2375. Is the docker daemon running?";

    private readonly MatDockFactory _app = new();
    private readonly long _envId;

    public HostAnswersTests() => _envId = _app.AddLocalEnvironment("quiet-host");

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> SignInAsync()
    {
        var browser = _app.Browser();
        var html = await browser.GetStringAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    private void NobodyAnswers()
    {
        _app.Hosts.Respond = _ => Silent;
        _app.Hosts.Fails = _ => true;
        _app.Db(db =>
        {
            var env = db.Environments.Single(e => e.Id == _envId);
            (env.Status, env.LastCheckMessage) = (EnvironmentStatus.Offline, "No route to host");
            return db.SaveChanges();
        });
    }

    [Theory]
    [InlineData("/Containers")]
    [InlineData("/Images")]
    [InlineData("/Networks")]
    [InlineData("/Events")]
    [InlineData("/Events?Type=container&Container=web")]
    [InlineData("/Events?Show=problems")]
    [InlineData("/Networks/Prune")]
    [InlineData("/Networks/Map")]
    public async Task A_list_names_the_host_that_does_not_answer_and_does_not_claim_to_be_empty(string page)
    {
        NobodyAnswers();
        _app.Connection.ListFails = Silent;

        var html = await (await SignInAsync()).GetStringAsync(page);

        UiTests.AssertToolkitRules(page.Split('?')[0], html);
        Assert.Contains($"<a href=\"/Environments/Detail?id={_envId}\">quiet-host</a> does not answer: ", html);
        Assert.DoesNotContain("Nothing matches", html);
        Assert.DoesNotContain("mat-empty__title", html);
        Assert.DoesNotContain("Details:", html);
    }

    [Fact]
    public async Task The_events_are_not_empty_when_only_the_pipe_ended_well()
    {
        _app.Hosts.Respond = c => c.Contains(" events ", StringComparison.Ordinal) ? Silent : null;

        var html = await (await SignInAsync()).GetStringAsync("/Events");

        Assert.Contains("quiet-host</a> does not answer: ", html);
        Assert.DoesNotContain("Nothing happened", html);
    }

    [Theory]
    [InlineData("failed to connect to the docker API at tcp://box:2375: lookup box on 127.0.0.11:53: no such host")] // Docker 29
    [InlineData("failed to connect to the docker API at unix:///var/run/docker.sock; check if the path is correct and if the daemon is running: dial unix /var/run/docker.sock: connect: no such file or directory")]
    [InlineData("something nobody has seen yet")]
    public async Task A_day_nobody_could_read_is_no_quiet_day(string answer)
    {
        _app.Hosts.Respond = c => c.Contains(" events ", StringComparison.Ordinal) ? answer : null;
        _app.Hosts.Fails = c => c.Contains(" events ", StringComparison.Ordinal);
        var browser = await SignInAsync();

        Assert.Contains("quiet-host</a> does not answer: ", await browser.GetStringAsync("/Events"));
        var dashboard = await browser.GetStringAsync("/");
        Assert.Contains("No events could be read yet.", dashboard);
        Assert.DoesNotContain("Nothing happened", dashboard);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // it still counts as online, as nobody has checked it since
    public async Task The_dashboard_does_not_say_that_nothing_runs_where_nobody_knows(bool offline)
    {
        _app.Db(db =>
        {
            db.Stacks.Add(new Stack { Name = "wiki", EnvironmentId = _envId, ComposeYaml = "services: {}", Icon = "book" });
            return db.SaveChanges();
        });
        var browser = await SignInAsync();
        Assert.Contains("No container is running.", await browser.GetStringAsync("/")); // it answered: there is none

        NobodyAnswers();
        _app.Db(db =>
        {
            db.Environments.Single(e => e.Id == _envId).Status = offline ? EnvironmentStatus.Offline : EnvironmentStatus.Online;
            return db.SaveChanges();
        });
        MatDock.Core.Execution.HostChanges.Note(); // the last list is forgotten
        var html = await browser.GetStringAsync("/");

        UiTests.AssertToolkitRules("/", html);
        Assert.DoesNotContain("No container is running.", html);
        Assert.DoesNotContain("Everything is running.", html);
        Assert.Equal(["–", "–"], new[] { "Stacks", "Containers" }.Select(tile =>
            Regex.Match(html, $"mat-stat__label\">{tile}<.*?mat-stat__value\">([^<]*)<", RegexOptions.Singleline).Groups[1].Value).Select(WebUtility.HtmlDecode));
        Assert.Matches("(?s)md-app-tile__name.*?>Unknown<", html);
    }

    [Theory]
    [InlineData("/Volumes/Detail?envId={env}&volume=shop_db", "Volume")]
    [InlineData("/Networks/Detail?envId={env}&network=shop_db", "Network")]
    public async Task A_page_tells_what_is_gone_from_what_could_not_be_read(string page, string what)
    {
        page = page.Replace("{env}", _envId.ToString(), StringComparison.Ordinal);
        var browser = await SignInAsync();
        _app.Connection.Missing.Add("shop_db");
        Assert.Contains("was not found on this host", await browser.GetStringAsync(page));

        _app.Connection.ListFails = Silent;
        var html = await browser.GetStringAsync(page);
        UiTests.AssertToolkitRules(what, html);
        Assert.Contains($"<a href=\"/Environments/Detail?id={_envId}\">quiet-host</a> does not answer: ", html);
        Assert.DoesNotContain("was not found on this host", html);
    }

    /// <summary>The real inspect (EnvironmentConnectionService): only what Docker calls missing is missing.</summary>
    [Theory]
    [InlineData("Error response from daemon: get shop: no such volume", true, false)]
    [InlineData("Error response from daemon: network shop not found", false, true)]
    [InlineData("Error: No such network: shop", false, true)]
    [InlineData("failed to connect to the docker API at tcp://box:2375: lookup box: no such host", false, false)]
    [InlineData("sh: docker: not found", false, false)]
    public async Task Only_what_Docker_calls_missing_is_missing(string answer, bool volume, bool network)
    {
        var service = new MatDock.Core.Environments.EnvironmentConnectionService(new FakeHostSessionFactory { Respond = _ => answer, Fails = _ => true },
            Microsoft.Extensions.Options.Options.Create(new MatDock.Core.Configuration.MatDockOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MatDock.Core.Environments.EnvironmentConnectionService>.Instance);
        var settings = new MatDock.Core.Ssh.SshConnectionSettings { ConnectionType = ConnectionType.Local, Host = "localhost", Username = "" };

        await Check(volume, () => service.InspectVolumeAsync(settings, "shop"));
        await Check(network, () => service.InspectNetworkAsync(settings, "shop"));

        static async Task Check<T>(bool missing, Func<Task<T?>> read) where T : class
        {
            if (missing) { Assert.Null(await read()); }
            else { await Assert.ThrowsAsync<InvalidOperationException>(read); }
        }
    }

    [Fact]
    public async Task The_page_of_an_environment_that_does_not_answer_says_why_and_shows_no_raw_answer()
    {
        NobodyAnswers();

        var html = await (await SignInAsync()).GetStringAsync($"/Environments/Detail?id={_envId}");

        UiTests.AssertToolkitRules("/Environments/Detail", html);
        Assert.Contains("No route to host", html);
        Assert.DoesNotContain("ServerErrors", html);
        Assert.DoesNotContain("Disk usage", html);
    }

    [Fact]
    public async Task A_container_that_is_gone_leads_to_the_list_and_one_that_cannot_be_read_does_not()
    {
        var browser = await SignInAsync();
        foreach (var page in new[] { $"/Containers/ContainerDetail?envId={_envId}&id=0123456789ab", $"/Containers/Edit?envId={_envId}&id=0123456789ab", $"/Stacks/FromContainer?envId={_envId}&id=0123456789ab" })
        {
            var gone = await browser.GetAsync(page);
            Assert.Equal(HttpStatusCode.Redirect, gone.StatusCode);
            Assert.StartsWith("/Containers", SignIn.Path(gone));
            Assert.Contains("This container no longer exists.", await browser.GetStringAsync(SignIn.Path(gone)));
        }

        NobodyAnswers();
        var unread = await browser.GetAsync($"/Containers/ContainerDetail?envId={_envId}&id=0123456789ab");
        Assert.Equal(HttpStatusCode.OK, unread.StatusCode); // nobody knows whether it is gone
        Assert.DoesNotContain("no longer exists", await unread.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_map_says_whose_networks_it_shows_and_offers_the_others()
    {
        var browser = await SignInAsync();
        Assert.DoesNotContain("id=\"map-env\"", await browser.GetStringAsync("/Networks/Map")); // one environment: nothing to choose

        var second = _app.AddLocalEnvironment("second-host");
        var html = await browser.GetStringAsync($"/Networks/Map?EnvId={second}");
        UiTests.AssertToolkitRules("/Networks/Map", html);
        var select = Regex.Match(html, "<select[^>]*id=\"map-env\".*?</select>", RegexOptions.Singleline).Value;
        Assert.Contains("quiet-host", select);
        Assert.Matches($"<option[^>]*(value=\"{second}\"[^>]*selected|selected[^>]*value=\"{second}\")", select);
    }

    [Theory]
    [InlineData("/Stacks/SyncJobs/Edit", "Name is required.", "Repository URL is required.")]
    [InlineData("/Settings/ChannelEdit?handler=Save", "Name is required.")]
    [InlineData("/Containers/Create", "Image is required.")]
    [InlineData("/Networks/Create", "Name is required.")]
    [InlineData("/Volumes/Create", "Name is required.")]
    public async Task An_empty_form_says_once_what_is_missing(string action, params string[] missing)
    {
        var browser = await SignInAsync();
        var form = new Dictionary<string, string> { ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(await browser.GetStringAsync(action.Split('?')[0])) };
        foreach (var field in new[] { "Name", "RepositoryUrl", "Image" })
        {
            form["Input." + field] = string.Empty;
        }

        form["Input.EnvironmentId"] = _envId.ToString();
        var response = await browser.PostAsync(action, new FormUrlEncodedContent(form));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var summary = Regex.Match(await response.Content.ReadAsStringAsync(), "data-validation-summary.*?</ul>", RegexOptions.Singleline).Value;
        Assert.Equal(missing, Regex.Matches(summary, "<a href=\"#[^\"]*\">([^<]+)</a>").Select(m => m.Groups[1].Value));
    }

    [Fact]
    public async Task The_helper_containers_of_MatDock_use_no_image()
    {
        _app.Connection.Images = [new MatDock.Core.Docker.DockerImage { Id = "sha256:aaa", Repository = "busybox", Tag = "latest" }];
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "eeeeeeeeeeee", Names = "matdock-stats", Image = "busybox:latest", State = "running", Status = "Up 1 second", Labels = "matdock.helper=1", Ports = string.Empty }));
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "ffffffffffff", Names = "sleeper", Image = "busybox:latest", State = "running", Status = "Up 1 hour", Labels = string.Empty, Ports = string.Empty }));

        var html = await (await SignInAsync()).GetStringAsync("/Images");

        Assert.Contains(">sleeper<", html);
        Assert.DoesNotContain("matdock-stats", html);
    }

    [Fact]
    public async Task The_helper_containers_of_MatDock_are_nobodys()
    {
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "eeeeeeeeeeee", Names = "matdock-stats", Image = "busybox:latest", State = "running", Status = "Up 1 second", Labels = "matdock.helper=1", Ports = string.Empty, Networks = "shop_net" }));
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "ffffffffffff", Names = "sleeper", Image = "busybox:latest", State = "running", Status = "Up 1 hour", Labels = string.Empty, Ports = string.Empty, Networks = "shop_net" }));
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "dddddddddddd", Names = "halted", Image = "busybox:latest", State = "paused", Status = "Up 1 hour (Paused)", Labels = string.Empty, Ports = string.Empty, Networks = "shop_net" }));
        _app.Hosts.Respond = c => c.Contains("network inspect", StringComparison.Ordinal)
                ? """[{ "Name": "shop_net", "Id": "n1", "Driver": "bridge", "Containers": { "e": { "Name": "matdock-stats", "IPv4Address": "172.20.0.3/16" }, "f": { "Name": "sleeper", "IPv4Address": "172.20.0.2/16" } } }]"""
            : c.Contains("{{.Networks}}", StringComparison.Ordinal) ? "matdock-stats\tshop_net\t1\nsleeper\tshop_net\t\n"
            : c.Contains("volume inspect", StringComparison.Ordinal) ? """[{ "Name": "shop_db", "Driver": "local" }]"""
            : c.Contains("volume ls", StringComparison.Ordinal) ? """{"Name":"shop_db","Driver":"local"}"""
            : c.Contains("{{.Mounts}}", StringComparison.Ordinal) ? "matdock-stats\tshop_db\t1\nsleeper\tshop_db\t\n" : null;
        _app.Connection.Stats = new MatDock.Core.Docker.HostStats { RunningContainers = 3 };
        var browser = await SignInAsync();

        foreach (var page in new[] { "/Networks", "/Networks/Map", $"/Networks/Detail?envId={_envId}&network=shop_net", "/Volumes", $"/Volumes/Detail?envId={_envId}&volume=shop_db", "/api/search?q=e" })
        {
            var html = await browser.GetStringAsync(page);
            Assert.True(html.Contains("sleeper", StringComparison.Ordinal), page + " names the container of the owner");
            Assert.False(html.Contains("matdock-stats", StringComparison.Ordinal), page + " names no helper");
        }

        // Neither do they count: one container runs, whatever "docker ps -q" says.
        Assert.Matches("data-label=\"Containers\"[^>]*>1<", await browser.GetStringAsync("/Environments?view=list"));
    }

    [Fact]
    public async Task Only_a_stack_whose_containers_do_not_run_is_in_the_list_of_the_stopped()
    {
        _app.Db(db =>
        {
            db.Stacks.AddRange(new[] { "wiki", "fresh" }.Select(name => new Stack { Name = name, EnvironmentId = _envId, ComposeYaml = "services: {}" }));
            return db.SaveChanges();
        });
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new
        {
            ID = "aaaaaaaaaaaa", Names = "wiki-web-1", Image = "nginx", State = "exited", Status = "Exited (0) 1 hour ago", Ports = string.Empty,
            Labels = "com.docker.compose.project=wiki,com.docker.compose.service=web",
        }));
        var browser = await SignInAsync();
        async Task<string> Listed(string status)
        {
            var html = await browser.GetStringAsync("/Stacks?view=list&Status=" + status);
            return string.Join(' ', new[] { "fresh", "wiki" }.Where(name => html.Contains($"id=\"stack-{_envId}-{name}\"", StringComparison.Ordinal)));
        }

        Assert.Equal(("wiki", "fresh", ""), (await Listed("stopped"), await Listed("undeployed"), await Listed("unknown")));

        NobodyAnswers();
        MatDock.Core.Execution.HostChanges.Note(); // the last list is forgotten
        Assert.Equal(("", "", "fresh wiki"), (await Listed("stopped"), await Listed("undeployed"), await Listed("unknown")));
    }

    [Fact]
    public async Task A_stopped_service_is_told_and_a_reader_without_the_stacks_is_led_to_the_containers()
    {
        string Line(string id, string service, string state, string status, string project = "shop") => JsonSerializer.Serialize(new
        {
            ID = id, Names = $"{project}-{service}-1", Image = "nginx", State = state, Status = status, Ports = string.Empty,
            Labels = $"com.docker.compose.project={project},com.docker.compose.service={service}",
        });
        _app.Hosts.Containers.AddRange([Line("aaaaaaaaaaaa", "web", "running", "Up 1 hour"), Line("bbbbbbbbbbbb", "worker", "exited", "Exited (0) 1 hour ago"),
            Line("cccccccccccc", "migrate", "exited", "Exited (0) 1 hour ago"), Line("dddddddddddd", "web", "exited", "Exited (0) 1 hour ago", "old")]);
        _app.Hosts.Respond = c => c.Contains("RestartPolicy", StringComparison.Ordinal) ? "bbbbbbbbbbbb0000|unless-stopped\ncccccccccccc0000|no\ndddddddddddd0000|always"
            : c.Contains("compose.project='shop'", StringComparison.Ordinal) ? string.Join("\n", _app.Hosts.Containers.Where(l => l.Contains("project=shop,", StringComparison.Ordinal))) : null;

        var admin = await SignInAsync();
        var html = await admin.GetStringAsync("/");
        Assert.Contains("1 container is stopped: shop-worker-1", html);
        Assert.Contains("href=\"/Stacks?Status=stopped\"", html);
        Assert.Contains("1 stopped", await admin.GetStringAsync($"/Containers/Stack?envId={_envId}&project=shop"));

        SignIn.AddUser(_app, "reader", "UserPass123!", UserRole.User);
        var reader = _app.Browser();
        await SignIn.PostLocalFormAsync(reader, "/Account/Login", await reader.GetStringAsync("/Account/Login"), "reader", "UserPass123!");
        html = await reader.GetStringAsync("/");
        Assert.Contains("1 stack is stopped: old", html);
        Assert.DoesNotContain("/Stacks?Status=stopped", html);
        var link = "/Containers?Status=stopped";
        Assert.Contains($"href=\"{link}\"", html);
        Assert.Contains("old-web-1", await reader.GetStringAsync(link));
    }
}
