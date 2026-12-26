using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatDock.Core.Entities;
using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// A link to a list of one environment (<c>?EnvId=</c>) shows it once and leaves the choice in the menu alone; the list says so and stays with it.
/// </summary>
public sealed partial class EnvViewTests : IClassFixture<EnvViewTests.Site>
{
    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            Home = App.AddLocalEnvironment("home-host");
            Office = App.AddLocalEnvironment("office-host");
            App.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "aaaaaaaaaaaa", Names = "old", Image = "nginx", State = "exited", Status = "Exited (0) 2 days ago", Labels = string.Empty, Ports = string.Empty }));
        }

        public MatDockFactory App { get; }
        public long Home { get; }
        public long Office { get; }

        public void Dispose() => App.Dispose();
    }

    private readonly Site _site;

    public EnvViewTests(Site site) => _site = site;

    private async Task<HttpClient> SignInAsync(string user = MatDockFactory.Admin, string password = MatDockFactory.AdminPassword, long? chosen = null)
    {
        var cookies = new CookieContainer();
        if (chosen is { } id)
        {
            cookies.Add(new Uri("http://localhost"), new Cookie(EnvSelection.Cookie, id.ToString()));
        }

        var browser = _site.App.Browser(cookies);
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html, user, password)).StatusCode);
        return browser;
    }

    private static async Task<(string Html, HttpResponseMessage Response)> GetAsync(HttpClient browser, string path)
    {
        var response = await browser.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadAsStringAsync(), response);
    }

    private static bool SetsTheChoice(HttpResponseMessage response)
        => response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith(EnvSelection.Cookie + "=", StringComparison.Ordinal));

    [Theory]
    [InlineData("/Containers")]
    [InlineData("/Stacks")]
    [InlineData("/Images")]
    [InlineData("/Volumes")]
    [InlineData("/Networks")]
    [InlineData("/Updates")]
    public async Task A_list_of_one_environment_says_so_and_leaves_the_choice_alone(string list)
    {
        var browser = await SignInAsync(chosen: _site.Home);

        var (html, response) = await GetAsync(browser, $"{list}?EnvId={_site.Office}");
        Assert.False(SetsTheChoice(response));
        Assert.Contains("Only office-host", html);
        Assert.Contains("aria-label=\"Back to home-host\"", html);

        var (plain, _) = await GetAsync(browser, list);
        Assert.DoesNotContain("md-env-view", plain);
    }

    [Fact]
    public async Task The_address_of_all_environments_shows_all_of_them_once()
    {
        var (html, response) = await GetAsync(await SignInAsync(chosen: _site.Home), "/Containers?EnvId=0");

        Assert.False(SetsTheChoice(response));
        Assert.Contains("office-host", html);
        Assert.Contains("aria-label=\"Back to home-host\"", html);
    }

    [Fact]
    public async Task Its_search_and_its_actions_stay_with_the_environment()
    {
        var browser = await SignInAsync(); // the switcher shows all
        var (html, _) = await GetAsync(browser, $"/Containers?EnvId={_site.Office}");
        Assert.Contains($"<input type=\"hidden\" name=\"EnvId\" value=\"{_site.Office}\" />", (await GetAsync(browser, $"/Images?EnvId={_site.Office}&Q=x")).Html);
        var prune = WebUtility.HtmlDecode(PruneRegex().Match(html).Groups[1].Value);
        Assert.Contains($"EnvId={_site.Office}", prune);

        _site.App.Hosts.Commands.Clear();
        var response = await browser.PostAsync(prune, new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(html) }));

        // On the one host only, although all are chosen, and back to its list.
        Assert.Single(_site.App.Hosts.Commands, c => c.Contains("container prune", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains($"EnvId={_site.Office}", SignIn.Path(response));
    }

    [Fact]
    public async Task A_choice_that_is_gone_becomes_all_and_an_address_that_is_wrong_does_not()
    {
        var (_, wrong) = await GetAsync(await SignInAsync(chosen: _site.Home), "/Containers?EnvId=999");
        Assert.False(SetsTheChoice(wrong));

        var (_, gone) = await GetAsync(await SignInAsync(chosen: 999), "/Containers");
        Assert.True(SetsTheChoice(gone));
    }

    [Fact]
    public async Task The_address_of_an_environment_a_user_may_not_see_reveals_nothing()
    {
        const string name = "restricted";
        var id = SignIn.AddUser(_site.App, name, "UserPass123!");
        _site.App.Db(db =>
        {
            db.Users.Single(u => u.Id == id).RestrictEnvironments = true;
            db.UserEnvironments.Add(new UserEnvironment { UserId = id, EnvironmentId = _site.Home });
            return db.SaveChanges();
        });

        var (html, _) = await GetAsync(await SignInAsync(name, "UserPass123!"), $"/Containers?EnvId={_site.Office}");
        Assert.DoesNotContain("office-host", html);
    }

    [GeneratedRegex("action=\"(/Containers\\?[^\"]*handler=Prune[^\"]*)\"")]
    private static partial Regex PruneRegex();
}
