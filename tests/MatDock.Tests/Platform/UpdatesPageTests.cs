using System.Net;
using System.Net.Http.Json;
using MatDock.Core.Entities;
using MatDock.Core.Updates;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>The Updates pages: the overview of the stacks with their rules, the form of a rule at its three scopes, and the key figure of the dashboard.</summary>
public sealed class UpdatesPageTests : IClassFixture<UpdatesPageTests.Site>
{
    private const string Compose = "services:\n  web:\n    image: localhost:1/app:1.2.0\n  db:\n    image: localhost:1/db:16\n";

    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            EnvId = App.AddLocalEnvironment("rules-host");
            var put = App.Api(MatDockFactory.EngineKey).PutAsJsonAsync("/api/v1/stacks/shop", new { composeYaml = Compose }).GetAwaiter().GetResult();
            put.EnsureSuccessStatusCode();
            StackId = App.Db(db => db.Stacks.Single(s => s.Name == "shop").Id);
        }

        public MatDockFactory App { get; }
        public long EnvId { get; }
        public long StackId { get; }

        public void Dispose() => App.Dispose();
    }

    private readonly Site _site;

    public UpdatesPageTests(Site site) => _site = site;

    private async Task<HttpClient> AdminAsync()
    {
        var browser = _site.App.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    private async Task<HttpResponseMessage> SaveRuleAsync(HttpClient browser, string query, params (string Key, string Value)[] fields)
    {
        var page = await (await browser.GetAsync("/Updates/Rules?" + query)).Content.ReadAsStringAsync();
        // Every field of the page, as a browser sends them: one that is not given stands on "not set".
        var data = System.Text.RegularExpressions.Regex.Matches(page, "name=\"(Input\\.[^\"]+)\"").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).Distinct().ToDictionary(f => f, _ => string.Empty);
        foreach (var (key, value) in fields)
        {
            data[key] = value;
        }

        data["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page);
        return await browser.PostAsync("/Updates/Rules?" + query, new FormUrlEncodedContent(data));
    }

    /// <summary>Only these fields: a browser leaves out what the page hides.</summary>
    private static async Task<HttpResponseMessage> SaveOnlyAsync(HttpClient browser, string query, params (string Key, string Value)[] fields)
    {
        var page = await browser.GetStringAsync("/Updates/Rules?" + query);
        return await browser.PostAsync("/Updates/Rules?" + query,
            new FormUrlEncodedContent(fields.Append(("__RequestVerificationToken", SignIn.AntiforgeryToken(page))).Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))));
    }

    [Theory]
    [InlineData("")]    // not set, under a rule that is off
    [InlineData("Off")]
    [InlineData("Notify")]
    public async Task What_the_page_hides_stays_as_it_was_stored(string mode)
    {
        var browser = await AdminAsync();
        var query = $"scope=Stack&id={_site.StackId}";
        await SaveRuleAsync(browser, query, ("Input.Mode", "Auto"), ("Input.Strategy", "Minor"), ("Input.PreBackup", "false"), ("Input.WindowStartHour", "2"), ("Input.WindowEndHour", "4"),
            ("Input.CheckEveryHours", "12"), ("Input.MinAgeHours", "48"), ("Input.ServiceStrategies[db]", "Pinned"));
        try
        {
            Assert.Equal(HttpStatusCode.Redirect, (await SaveOnlyAsync(browser, query, ("Input.Mode", mode))).StatusCode);

            var row = Row(UpdatePolicyScope.Stack, _site.StackId)!;
            Assert.Equal(mode, row.Mode?.ToString() ?? string.Empty);
            Assert.Equal((UpdateStrategy.Minor, false, 2, 4, 12, 48), (row.Strategy, row.PreBackup, row.WindowStartHour, row.WindowEndHour, row.CheckEveryHours, row.MinAgeHours));
            Assert.Equal(UpdateStrategy.Pinned, UpdatePolicies.ServiceStrategies(row.ServiceStrategiesJson)["db"]);
        }
        finally
        {
            await SaveRuleAsync(browser, query);
        }

        Assert.Null(Row(UpdatePolicyScope.Stack, _site.StackId)); // sent empty, it is taken back
    }

    private UpdatePolicy? Row(UpdatePolicyScope scope, long id)
        => _site.App.Db(db => db.UpdatePolicies.SingleOrDefault(p => p.Scope == scope && p.ScopeId == id));

    [Fact]
    public async Task The_default_rule_is_saved_shown_again_and_taken_back_by_an_empty_form()
    {
        var browser = await AdminAsync();

        var save = await SaveRuleAsync(browser, "scope=Global", ("Input.Mode", "Notify"), ("Input.Strategy", "Minor"), ("Input.WindowStartHour", "2"), ("Input.WindowEndHour", "4"),
            ("Input.CheckEveryHours", "12"), ("Input.Rollback", "false"));
        Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);

        var row = Row(UpdatePolicyScope.Global, 0)!;
        Assert.Equal((UpdateMode.Notify, UpdateStrategy.Minor, 2, 4, 12, false), (row.Mode, row.Strategy, row.WindowStartHour, row.WindowEndHour, row.CheckEveryHours, row.Rollback));
        Assert.Null(row.PreBackup); // left on "not set"

        var again = await (await browser.GetAsync("/Updates/Rules?scope=Global")).Content.ReadAsStringAsync();
        Assert.Matches("<option[^>]*value=\"Notify\"[^>]*selected|<option[^>]*selected[^>]*value=\"Notify\"", again);
        Assert.Matches("<option[^>]*value=\"Minor\"[^>]*selected|<option[^>]*selected[^>]*value=\"Minor\"", again);

        await SaveRuleAsync(browser, "scope=Global");
        Assert.Null(Row(UpdatePolicyScope.Global, 0));
    }

    [Fact]
    public async Task A_stack_rule_keeps_a_strategy_per_service_and_ignores_services_it_does_not_have()
    {
        var browser = await AdminAsync();
        var page = await (await browser.GetAsync($"/Updates/Rules?scope=Stack&id={_site.StackId}")).Content.ReadAsStringAsync();
        Assert.Contains("Input.ServiceStrategies[web]", page);
        Assert.Contains("Input.ServiceStrategies[db]", page);

        await SaveRuleAsync(browser, $"scope=Stack&id={_site.StackId}", ("Input.Mode", "Auto"), ("Input.ServiceStrategies[db]", "Pinned"), ("Input.ServiceStrategies[web]", ""),
            ("Input.ServiceStrategies[ghost]", "Latest"));

        var row = Row(UpdatePolicyScope.Stack, _site.StackId)!;
        Assert.Equal(UpdateMode.Auto, row.Mode);
        var strategies = UpdatePolicies.ServiceStrategies(row.ServiceStrategiesJson);
        Assert.Equal(new[] { "db" }, strategies.Keys);
        Assert.Equal(UpdateStrategy.Pinned, strategies["db"]);

        await SaveRuleAsync(browser, $"scope=Stack&id={_site.StackId}");
    }

    [Fact]
    public async Task A_bad_rule_shows_why_on_the_form_and_is_not_saved()
    {
        var browser = await AdminAsync();

        var response = await SaveRuleAsync(browser, $"scope=Environment&id={_site.EnvId}", ("Input.WindowStartHour", "3"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // the form again ...
        Assert.Contains("start and an end hour", await response.Content.ReadAsStringAsync()); // ... with the reason
        Assert.Null(Row(UpdatePolicyScope.Environment, _site.EnvId));
    }

    [Theory]
    [InlineData("scope=Environment&id=9999")]
    [InlineData("scope=Stack&id=9999")]
    public async Task A_rule_for_something_that_is_not_there_is_not_found(string query)
    {
        var browser = await AdminAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/Updates/Rules?" + query)).StatusCode);
    }

    [Fact]
    public async Task The_overview_lists_the_stack_with_the_rule_that_applies_to_it()
    {
        var browser = await AdminAsync();
        await SaveRuleAsync(browser, $"scope=Environment&id={_site.EnvId}", ("Input.Mode", "Auto"), ("Input.Strategy", "Latest"));
        try
        {
            var html = await (await browser.GetAsync("/Updates")).Content.ReadAsStringAsync();

            Assert.Contains("rules-host", html);
            Assert.Contains($"/Containers/Stack?envId={_site.EnvId}&amp;project=shop", html);
            Assert.Contains("1 stack is not checked yet.", html);
            Assert.Matches("mat-pill--ok\">Auto</span>\\s*<span class=\"mat-muted\">Latest", html); // from the rule of the environment
            Assert.Contains($"/Updates/Rules?scope=Stack&id={_site.StackId}", html);
        }
        finally
        {
            await SaveRuleAsync(browser, $"scope=Environment&id={_site.EnvId}");
        }
    }

    [Fact]
    public async Task Checking_all_starts_a_background_run_the_page_follows()
    {
        var browser = await AdminAsync();
        var page = await (await browser.GetAsync("/Updates")).Content.ReadAsStringAsync();

        var post = await browser.PostAsync("/Updates?handler=Check", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page),
        }));

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Contains("op=", SignIn.Path(post));
        var followed = await (await browser.GetAsync(SignIn.Path(post))).Content.ReadAsStringAsync();
        Assert.Matches("mat-card__title\">Check(ing|ed)", followed); // still at it, or already through
        Assert.Contains("data-live-done=\"reload\"", followed); // at its end the page reads itself again: the rows and the buttons are of now
    }

    [Fact]
    public async Task The_page_of_a_stack_shows_the_last_look_at_once_and_looks_again_only_when_asked()
    {
        var browser = await AdminAsync();
        var hosts = _site.App.Hosts;
        int Looks() { lock (hosts.Commands) { return hosts.Commands.Count(c => c.Contains("com.docker.compose.project='shop'", StringComparison.Ordinal)); } }
        int Usage() { lock (hosts.Commands) { return hosts.Commands.Count(c => c.Contains(" stats ", StringComparison.Ordinal)); } }
        var usageBefore = Usage();
        var page = await (await browser.GetAsync($"/Stacks/Update?id={_site.StackId}")).Content.ReadAsStringAsync();
        var running = "{\"ID\":\"c0ffee000001\",\"Names\":\"shop-web-1\",\"Image\":\"localhost:1/app:1.2.0\",\"State\":\"running\",\"Status\":\"Up 3 hours\","
                      + "\"Labels\":\"com.docker.compose.project=shop,com.docker.compose.service=web\",\"Ports\":\"\"}";
        lock (hosts.Commands) { hosts.Containers.Add(running); }
        try
        {
            await LooksAsync(browser, page, hosts, Looks, Usage, usageBefore);
        }
        finally
        {
            lock (hosts.Commands) { hosts.Containers.Remove(running); }
        }
    }

    [Theory]
    [InlineData("2.0.0", "No updates. 1 stack has a newer version.")]
    [InlineData(null, "The stack is up to date.")]
    public async Task The_overview_does_not_call_a_stack_up_to_date_that_has_a_newer_version(string? newer, string says)
    {
        var browser = await AdminAsync();
        var cache = _site.App.Services.GetRequiredService<UpdateCheckCache>();
        cache.Set(_site.EnvId, "shop", new StackUpdateReport([new ImageUpdateStatus("web", "localhost:1/app:1.2.0", "sha256:a", "sha256:a", UpdateAvailable: false, Note: null, NewerTag: newer)], null, NewerTags: true));
        cache.SetPlan(_site.EnvId, "shop", new StackUpdatePlan([], null));
        try
        {
            Assert.Contains(says, await browser.GetStringAsync("/Updates"));
        }
        finally
        {
            cache.Clear(_site.EnvId, "shop");
        }
    }

    [Fact]
    public async Task The_overview_lists_a_stack_MatDock_did_not_deploy_under_the_rule_of_its_environment()
    {
        var browser = await AdminAsync();
        var hosts = _site.App.Hosts;
        var running = "{\"ID\":\"b10600000001\",\"Names\":\"blog-web-1\",\"Image\":\"localhost:1/blog:latest\",\"State\":\"running\",\"Status\":\"Up 3 hours\","
                      + "\"Labels\":\"com.docker.compose.project=blog,com.docker.compose.service=web\",\"Ports\":\"\"}";
        lock (hosts.Commands) { hosts.Containers.Add(running); }
        MatDock.Core.Execution.HostChanges.Note(); // the container list the overview reads is of before
        try
        {
            var html = await (await browser.GetAsync("/Updates")).Content.ReadAsStringAsync();

            Assert.Contains($"/Containers/Stack?envId={_site.EnvId}&amp;project=blog", html);
            Assert.Contains(">External</span>", html);
            Assert.Contains($"/Updates/Rules?scope=Environment&id={_site.EnvId}\" class=\"mat-btn mat-btn--ghost mat-btn--icon mat-btn--sm\" data-tip=\"Rule of rules-host", html);
            Assert.Contains($"/Updates/Rules?scope=Stack&id={_site.StackId}", html); // the managed one beside it, as before

            // Looked at by hand: the answer names the project, and the look is kept for the overview.
            var check = await browser.PostAsync("/Updates?handler=CheckProject", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["envId"] = _site.EnvId.ToString(),
                ["project"] = "blog",
                ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(html),
            }));
            Assert.Equal(HttpStatusCode.Redirect, check.StatusCode);
            var after = await (await browser.GetAsync("/Updates")).Content.ReadAsStringAsync();
            Assert.Contains("blog on rules-host: up to date.", after);

            // A managed stack is not reached through the handlers of a discovered one.
            var managed = await browser.PostAsync("/Updates?handler=UpdateProject", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["envId"] = _site.EnvId.ToString(),
                ["project"] = "shop",
                ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(after),
            }));
            Assert.DoesNotContain("op=", SignIn.Path(managed));
        }
        finally
        {
            lock (hosts.Commands) { hosts.Containers.Remove(running); }
            MatDock.Core.Execution.HostChanges.Note();
        }
    }

    private async Task LooksAsync(HttpClient browser, string page, FakeHostSessionFactory hosts, Func<int> Looks, Func<int> Usage, int usageBefore)
    {
        // Whatever was known before (another test may have checked): "Check now" takes a look now, with the container that runs.
        await browser.PostAsync($"/Stacks/Update?id={_site.StackId}&handler=Check", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page),
        }));
        var looks = Looks();
        Assert.True(looks > 0);

        var first = await (await browser.GetAsync($"/Stacks/Update?id={_site.StackId}")).Content.ReadAsStringAsync();
        Assert.Contains("Checked ", first);
        Assert.Equal(looks, Looks()); // the page shows that look: no host and no registry

        var second = await (await browser.GetAsync($"/Stacks/Update?id={_site.StackId}")).Content.ReadAsStringAsync();
        Assert.Equal(looks, Looks()); // opened again: the last look, no host and no registry
        Assert.Contains("Checked ", second);

        var recheck = await browser.PostAsync($"/Stacks/Update?id={_site.StackId}&handler=Check", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(second),
        }));
        Assert.Equal(HttpStatusCode.Redirect, recheck.StatusCode);
        Assert.True(Looks() > looks); // "Check now" asks again
        Assert.Equal(usageBefore, Usage()); // and none of it waits for docker stats
    }

    [Fact]
    public async Task The_dashboard_shows_the_key_figure_to_an_administrator()
    {
        var browser = await AdminAsync();

        var html = await (await browser.GetAsync("/")).Content.ReadAsStringAsync();

        Assert.Matches("<a class=\"mat-stat[^\"]*\" href=\"/Updates\">", html);
    }
}
