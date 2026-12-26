using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>The four pages of a stack are one place: the same heading and tabs, the actions of the whole stack, one table of its containers, and the pages to edit.</summary>
public sealed class StackHomeTests : IClassFixture<StackHomeTests.Site>
{
    private const string Compose = "services:\n  web:\n    image: nginx:1.27\n  worker:\n    image: busybox:1\n";

    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            EnvId = App.AddLocalEnvironment("home-host");
            App.Api(MatDockFactory.EngineKey).PutAsJsonAsync("/api/v1/stacks/shop", new { composeYaml = Compose, envContent = "" }).GetAwaiter().GetResult().EnsureSuccessStatusCode();
            StackId = App.Db(db => db.Stacks.Single(s => s.Name == "shop").Id);
            App.Hosts.Containers.AddRange(
            [
                Container("web000000001", "shop", "web", 1, "running"),
                Container("web000000002", "shop", "web", 2, "exited"),
                Container("wrk000000001", "shop", "worker", 1, "running"),
                Container("blg000000001", "blog", "web", 1, "running"),
                Container("slp000000001", "sleepy", "web", 1, "paused"),
                Container("slp000000002", "sleepy", "web", 2, "paused"),
            ]);
            // The containers of one project, as Docker filters them by its label.
            App.Hosts.Respond = command => Regex.Match(command, "ps -a.*label=com\\.docker\\.compose\\.project='(\\w+)'") is { Success: true } project
                ? string.Join("\n", App.Hosts.Containers.Where(c => c.Contains($"compose.project={project.Groups[1].Value},", StringComparison.Ordinal))) : null;
        }

        public MatDockFactory App { get; }
        public long EnvId { get; }
        public long StackId { get; }

        public void Dispose() => App.Dispose();

        private static string Container(string id, string project, string service, int number, string state)
            => JsonSerializer.Serialize(new
            {
                ID = id, Names = $"{project}-{service}-{number}", Image = "nginx:1.27", State = state, Status = state == "running" ? "Up 1 hour" : state == "paused" ? "Up 1 hour (Paused)" : "Exited (137) 1 hour ago",
                Labels = $"com.docker.compose.project={project},com.docker.compose.service={service}", Ports = string.Empty,
            });
    }

    private readonly Site _site;

    public StackHomeTests(Site site) => _site = site;

    private string Home(string project = "shop") => $"/Containers/Stack?envId={_site.EnvId}&project={project}";

    private async Task<HttpClient> SignInAsync(UserRole role = UserRole.Admin)
    {
        var browser = _site.App.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        var (name, password) = (MatDockFactory.Admin, MatDockFactory.AdminPassword);
        if (role != UserRole.Admin)
        {
            (name, password) = ("home" + Guid.NewGuid().ToString("N")[..8], "UserPass123!");
            SignIn.AddUser(_site.App, name, password, role);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html, name, password)).StatusCode);
        return browser;
    }

    private static async Task<string> GetAsync(HttpClient browser, string url)
    {
        var response = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string page, string url, params (string Key, string Value)[] fields)
    {
        var html = await (await browser.GetAsync(page)).Content.ReadAsStringAsync();
        var data = fields.ToDictionary(f => f.Key, f => f.Value);
        data["__RequestVerificationToken"] = SignIn.AntiforgeryToken(html);
        return await browser.PostAsync(url, new FormUrlEncodedContent(data));
    }

    // ---- one home ----

    [Theory]
    [InlineData("/Containers/Stack?envId={env}&project=shop", "Containers")]
    [InlineData("/Stacks/Edit?id={id}", "Compose")]
    [InlineData("/Stacks/Update?id={id}", "Updates")]
    [InlineData("/Stacks/Deploys?id={id}", "Deploys")]
    public async Task Each_page_of_a_stack_has_the_same_heading_and_tabs(string path, string active)
    {
        path = path.Replace("{env}", _site.EnvId.ToString(), StringComparison.Ordinal).Replace("{id}", _site.StackId.ToString(), StringComparison.Ordinal);
        var html = await GetAsync(await SignInAsync(), path);

        UiTests.AssertToolkitRules(path, html);
        Assert.Contains("<h1>shop</h1>", html);
        Assert.Matches("(?s)id=\"heading-pill\".*?mat-pill.*?</span>", html);
        Assert.Contains("<p class=\"mat-page__sub\">home-host</p>", html);
        var tabs = Regex.Matches(Regex.Match(html, "<nav class=\"mat-tabs\" aria-label=\"Stack\">.*?</nav>", RegexOptions.Singleline).Value, "<a class=\"mat-tab.*?</a>", RegexOptions.Singleline)
            .Select(m => m.Value).ToList();
        Assert.Equal(["Containers", "Compose", "Updates", "Deploys"], tabs.Select(t => Regex.Match(t, "<span>([^<]+)</span>").Groups[1].Value));
        Assert.Contains($"<span>{active}</span>", Assert.Single(tabs, t => t.Contains("aria-current=\"page\"", StringComparison.Ordinal)));
        Assert.Matches("(?s)<a[^>]*href=\"/Stacks\"[^>]*mat-nav__item is-active|<a[^>]*mat-nav__item is-active[^>]*href=\"/Stacks\"|<a href=\"/Stacks\" class=\"mat-nav__item is-active", html);
    }

    [Fact]
    public async Task A_project_MatDock_did_not_deploy_has_only_its_containers()
    {
        var html = await GetAsync(await SignInAsync(), Home("blog"));

        Assert.Contains(">External</span>", html);
        Assert.Contains("<span>Containers</span></a>", html);
        Assert.DoesNotContain("<span>Compose</span>", html);
        Assert.DoesNotContain("<span>Redeploy</span>", html);
        Assert.Contains("Adopt into MatDock", html);
    }

    [Fact]
    public async Task The_lists_and_the_search_lead_to_the_containers_of_the_stack()
    {
        var browser = await SignInAsync();
        var home = Home();

        Assert.Contains($"href=\"{WebUtility.HtmlEncode(home)}\"", WebUtility.HtmlDecode(await GetAsync(browser, "/Stacks?view=list")).Replace("&", "&amp;", StringComparison.Ordinal));
        Assert.Contains(home, WebUtility.HtmlDecode(await GetAsync(browser, "/Updates")));
        Assert.Contains(home, Regex.Unescape(await GetAsync(browser, "/api/search?q=shop")));
    }

    [Theory]
    [InlineData(2, 2, "Up 1 hour", "running")]
    [InlineData(1, 1, "Exited (0) 1 hour ago", "exited")]   // a job that is done does not make the stack a partial one
    [InlineData(1, 2, "Exited (1) 1 hour ago", "exited")]
    public void A_container_that_did_its_job_is_not_missing(int running, int total, string status, string state)
        => Assert.Equal((running, total, 0), StackHome.Count([new DockerContainer { State = "running", Status = "Up 1 hour" }, new DockerContainer { State = state, Status = status }]));

    [Theory]
    [InlineData("unless-stopped", 1)]
    [InlineData("always", 1)]
    [InlineData("no", 0)]
    [InlineData("on-failure", 0)]
    [InlineData(null, 0)]
    public void A_service_that_somebody_stopped_is_said_and_a_job_that_is_done_is_not(string? policy, int stopped)
        => Assert.Equal((1, 1, stopped), StackHome.Count([new DockerContainer { State = "running", Status = "Up 1 hour" },
            new DockerContainer { State = "exited", Status = "Exited (0) 1 hour ago", RestartPolicy = policy }]));

    [Theory]
    [InlineData("exited", "Exited (143) 1 hour ago", null, 1, 1)]
    [InlineData("exited", "Exited (130) 1 hour ago", "always", 1, 1)]
    [InlineData("paused", "Up 1 hour (Paused)", null, 2, 0)]
    [InlineData("created", "Created", null, 2, 0)]
    public void One_that_was_asked_to_stop_is_stopped_and_a_paused_one_is_missing(string state, string status, string? policy, int total, int stopped)
        => Assert.Equal((1, total, stopped), StackHome.Count([new DockerContainer { State = "running", Status = "Up 1 hour" },
            new DockerContainer { State = state, Status = status, RestartPolicy = policy }]));

    [Theory]
    [InlineData("Paused", "paused")]
    [InlineData("Paused", "paused", "exited")]
    [InlineData("Partial 1/2", "paused", "running")]
    [InlineData("Stopped", "exited")]
    public void A_stack_of_which_nothing_runs_is_paused_when_something_is(string word, params string[] states)
        => Assert.Equal(word, StackHome.Status(states.Select(s => new DockerContainer { State = s, Status = s == "exited" ? "Exited (0) 1 hour ago" : "Up 1 hour" }).ToList()).Word);

    [Fact]
    public async Task A_paused_stack_is_called_so_everywhere_and_goes_on_by_unpause()
    {
        var browser = await SignInAsync();
        var home = await GetAsync(browser, Home("sleepy"));
        Assert.Matches("(?s)id=\"heading-pill\".*?>Paused<", home);
        Assert.Contains("<span>Unpause</span>", home);
        Assert.DoesNotContain("<span>Start</span>", home); // neither for the stack nor for its service

        foreach (var view in new[] { "list", "gallery" })
        {
            var list = await GetAsync(browser, $"/Stacks?view={view}&Status=paused");
            Assert.Contains("aria-label=\"Unpause sleepy\"", list);
            Assert.DoesNotContain("aria-label=\"Start sleepy\"", list);
            Assert.DoesNotContain("aria-label=\"Stop shop\"", list);
        }

        Assert.DoesNotContain("sleepy-web-1", await GetAsync(browser, "/Stacks?Status=stopped"));
        var dashboard = await GetAsync(browser, "/");
        Assert.Contains("1 stack is paused: sleepy", dashboard);
        Assert.Contains("href=\"/Stacks?Status=paused\"", dashboard);
        Assert.DoesNotContain("stopped: sleepy", dashboard);

        var fields = new[] { ("envId", _site.EnvId.ToString()), ("project", "sleepy"), ("verb", "Unpause") };
        foreach (var (page, back) in new[] { (Home("sleepy") + "&handler=Stack", Home("sleepy")), ("/Stacks?handler=Unpause", "/Stacks") })
        {
            _site.App.Hosts.Commands.Clear();
            Assert.Equal(back, SignIn.Path(await PostAsync(browser, Home("sleepy"), page, fields)));
            Assert.Contains(_site.App.Hosts.Commands, c => c.Contains("--filter status=paused", StringComparison.Ordinal) && c.Contains(" unpause ", StringComparison.Ordinal) && c.Contains("'sleepy'", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Restart", true)]
    [InlineData("Stop", true)]
    [InlineData("Start", true)]
    [InlineData("Down", true)]
    [InlineData("ProjectRestart", false)]
    [InlineData("ProjectStop", false)]
    [InlineData("ProjectStart", false)]
    public async Task What_Docker_prints_is_on_the_list_only_when_an_action_failed(string handler, bool managed)
    {
        const string Said = "433eb5cd30ec";
        var browser = await SignInAsync();
        var hosts = _site.App.Hosts;
        var respond = hosts.Respond;
        var fields = managed ? new[] { ("id", _site.StackId.ToString()) } : [("envId", _site.EnvId.ToString()), ("project", "blog")];
        async Task<string> RunAsync(string output, bool fails)
        {
            var verb = handler.Replace("Project", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
            bool Runs(string command) => Regex.IsMatch(command, managed ? $"\\$ov \\$ef {verb}" : $"docker {verb} \\$ids");
            hosts.Respond = c => Runs(c) ? output : respond?.Invoke(c);
            hosts.PartlyFails = c => fails && Runs(c) ? "exit status 1" : null;
            try
            {
                await PostAsync(browser, "/Stacks", "/Stacks?handler=" + handler, fields);
                return await GetAsync(browser, "/Stacks");
            }
            finally
            {
                (hosts.Respond, hosts.PartlyFails) = (respond, null);
            }
        }

        Assert.DoesNotContain(Said, await RunAsync(Said, fails: false));
        Assert.Matches("(?s)<pre class=\"mat-code md-output\">[^<]*" + Said, await RunAsync(Said, fails: true));

        // MatDock's own restart is told in the message, for which the page waits (matdock.js).
        Assert.Contains($"data-toast=\"{MatDock.Core.Stacks.SelfHandover.Marker}", await RunAsync(MatDock.Core.Stacks.SelfHandover.Marker + ".", fails: false));
    }

    // ---- the containers ----

    [Fact]
    public async Task A_service_with_several_containers_is_a_group_and_one_with_a_single_container_a_row()
    {
        var html = await GetAsync(await SignInAsync(), Home());

        Assert.Single(Regex.Matches(html, "<table class=\"mat-table\""));
        Assert.Contains("web · 2 containers", html);
        Assert.DoesNotContain("worker ·", html);
        Assert.Contains("2 of 3 containers are running.", html);
        Assert.Contains($"/Containers/Scale?envId={_site.EnvId}&project=shop&service=worker", html);
        Assert.Contains("aria-label=\"Start web\"", html); // one of the two is stopped
    }

    [Fact]
    public async Task The_whole_stack_is_stopped_from_its_page()
    {
        var browser = await SignInAsync();
        _site.App.Hosts.Commands.Clear();

        var post = await PostAsync(browser, Home(), Home() + "&handler=Stack", ("envId", _site.EnvId.ToString()), ("project", "shop"), ("verb", "Stop"));

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal(Home(), SignIn.Path(post));
        Assert.Contains(_site.App.Hosts.Commands, c => c.Contains("shop", StringComparison.Ordinal) && Regex.IsMatch(c, "\\bstop\\b"));
    }

    [Theory]
    [InlineData(UserRole.User)]
    [InlineData(UserRole.Viewer)]
    public async Task Whoever_does_not_manage_stacks_sees_the_containers_and_changes_nothing(UserRole role)
    {
        var browser = await SignInAsync(role);
        var html = await GetAsync(browser, Home());
        Assert.Contains("shop-web-1", html);
        Assert.DoesNotContain("handler=Stack", html);
        Assert.DoesNotContain("aria-label=\"Stack\"", html);
        Assert.DoesNotContain("/Containers/Scale", html);

        _site.App.Hosts.Commands.Clear();
        foreach (var verb in new[] { "Stop", "Down", "Deploy", "Backup", "Unpause" })
        {
            var post = await PostAsync(browser, Home(), Home() + "&handler=Stack", ("envId", _site.EnvId.ToString()), ("project", "shop"), ("verb", verb));
            Assert.StartsWith("/Account/AccessDenied", SignIn.Path(post));
        }

        foreach (var page in new[] { $"/Containers/Scale?envId={_site.EnvId}&project=shop&service=web", $"/Containers/Edit?envId={_site.EnvId}&id=web000000001", $"/Stacks/Image?id={_site.StackId}&service=web" })
        {
            Assert.StartsWith("/Account/AccessDenied", SignIn.Path(await browser.GetAsync(page)));
            Assert.StartsWith("/Account/AccessDenied", SignIn.Path(await PostAsync(browser, Home(), page)));
        }

        Assert.DoesNotContain(_site.App.Hosts.Commands, c => Regex.IsMatch(c, "\\b(stop|down|--scale|rename|update)\\b"));
    }

    // ---- scale ----

    [Fact]
    public async Task The_scale_page_starts_with_the_present_number_and_sets_another()
    {
        var browser = await SignInAsync();
        var page = $"/Containers/Scale?envId={_site.EnvId}&project=shop&service=web";
        var html = await GetAsync(browser, page);
        UiTests.AssertToolkitRules(page, html);
        Assert.Matches("name=\"Replicas\"[^>]*value=\"2\"|value=\"2\"[^>]*name=\"Replicas\"", html);
        Assert.Contains("0 stops the service.", html);

        _site.App.Hosts.Commands.Clear();
        var post = await PostAsync(browser, page, page, ("Replicas", "3"));
        Assert.Equal(Home(), SignIn.Path(post));
        Assert.Contains(_site.App.Hosts.Commands, c => c.Contains("--scale \"$3=$4\"", StringComparison.Ordinal) && c.Contains("'web' 3 ", StringComparison.Ordinal));

        _site.App.Hosts.Commands.Clear();
        foreach (var bad in new[] { "", "-1", "101", "x" })
        {
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(browser, page, page, ("Replicas", bad))).StatusCode); // the form again
        }

        Assert.DoesNotContain(_site.App.Hosts.Commands, c => c.Contains("--scale", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/Containers/Scale?envId={_site.EnvId}&project=blog&service=web")).StatusCode); // not managed
    }

    // ---- the editor ----

    [Fact]
    public async Task The_editor_starts_with_the_compose_file_and_asks_before_text_is_lost()
    {
        var browser = await SignInAsync();
        var html = await GetAsync(browser, $"/Stacks/Edit?id={_site.StackId}");

        Assert.Contains("data-guard=", html);
        Assert.DoesNotContain("data-guard=\"dirty\"", html);
        Assert.True(html.IndexOf("docker-compose.yml", StringComparison.Ordinal) < html.IndexOf("<span>Details</span>", StringComparison.Ordinal));
        Assert.Matches("<input type=\"hidden\"[^>]*name=\"Input.Name\"|<input[^>]*name=\"Input.Name\"[^>]*type=\"hidden\"", html); // the name is not edited here
        Assert.Contains($"/Stacks/Copy?id={_site.StackId}", html);
        foreach (var page in new[] { "/Stacks/Edit", "/Apps/Edit", "/Stacks/SyncJobs/Edit", "/Updates/Rules" })
        {
            Assert.Contains("data-guard=", await GetAsync(browser, page));
        }
    }

    [Fact]
    public async Task Check_answers_a_script_in_place_and_a_form_with_the_page()
    {
        var browser = await SignInAsync();
        var page = await GetAsync(browser, $"/Stacks/Edit?id={_site.StackId}");
        FormUrlEncodedContent Form() => new(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page),
            ["Input.Id"] = _site.StackId.ToString(), ["Input.Name"] = "shop", ["Input.EnvironmentId"] = _site.EnvId.ToString(), ["Input.Source"] = "inline",
            ["Input.ComposeYaml"] = Compose + "# checked\n",
        });

        var request = new HttpRequestMessage(HttpMethod.Post, $"/Stacks/Edit?id={_site.StackId}&handler=Check") { Content = Form() };
        request.Headers.Accept.ParseAdd("application/json");
        var answer = await (await browser.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("Compose accepts the file.", answer.GetProperty("message").GetString());

        var html = await (await browser.PostAsync($"/Stacks/Edit?id={_site.StackId}&handler=Check", Form())).Content.ReadAsStringAsync();
        Assert.Contains("Compose accepts the file.", html);
        Assert.Contains("# checked", html);               // what was typed is still there ...
        Assert.Contains("data-guard=\"dirty\"", html);    // ... and not saved
        Assert.DoesNotContain("# checked", _site.App.Db(db => db.Stacks.Single(s => s.Id == _site.StackId).ComposeYaml));
    }
}
