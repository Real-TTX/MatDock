using System.Net;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>A dead end in the browser is a page of the app that keeps its status; everything that is not a page answers as before.</summary>
public sealed class ErrorPageTests(MatDockFactory site) : IClassFixture<MatDockFactory>
{
    private async Task<HttpClient> AdminAsync()
    {
        var browser = site.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    private static Task<HttpResponseMessage> OpenAsync(HttpClient browser, string path, HttpMethod? method = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path) { Content = content };
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
        return browser.SendAsync(request);
    }

    [Theory]
    [InlineData("/Nope")]
    [InlineData("/Containers/Nope")]
    public async Task An_unknown_address_shows_a_page_with_a_way_back(string path)
    {
        var response = await OpenAsync(await AdminAsync(), path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("class=\"mat-auth\"", html);
        Assert.Contains("Not found", html);
        Assert.Contains("Back to the dashboard", html);
    }

    [Theory]
    [InlineData("/api/nope")]
    [InlineData("/ui/nope")]
    [InlineData("/css/nope.css")]
    public async Task What_is_no_page_keeps_its_bare_answer(string path)
    {
        var response = await OpenAsync(await AdminAsync(), path);

        Assert.True((int)response.StatusCode >= 400);
        Assert.DoesNotContain("mat-auth", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_script_that_asks_for_no_page_gets_none()
    {
        var response = await (await AdminAsync()).GetAsync("/Nope"); // no Accept: text/html

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_form_without_its_token_is_refused_with_a_page_and_changes_nothing()
    {
        var response = await OpenAsync(await AdminAsync(), "/Apps/Edit", HttpMethod.Post,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["Input.Name"] = "forged", ["Input.ComposeYaml"] = "services: {}" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Not accepted", await response.Content.ReadAsStringAsync());
        Assert.False(site.Db(db => db.StackTemplates.Any(t => t.Name == "forged")));
    }

    [Fact]
    public async Task A_page_of_the_app_still_asks_a_stranger_to_sign_in()
    {
        var response = await OpenAsync(site.Browser(), "/Containers");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/Account/Login", SignIn.Path(response));
    }

    [Theory]
    [InlineData("/Stacks/Edit?id=999", "/Stacks", "This stack no longer exists.")]
    [InlineData("/Schedules/Edit?id=999", "/Schedules", "This schedule no longer exists.")]
    [InlineData("/Apps/Edit?id=999", "/Apps", "This template no longer exists.")]
    [InlineData("/GitRepos/Edit?id=999", "/GitRepos", "This repository no longer exists.")]
    public async Task A_link_to_something_deleted_leads_to_its_list_which_says_so(string path, string list, string message)
    {
        var browser = await AdminAsync();

        var response = await OpenAsync(browser, path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(list, SignIn.Path(response));
        var html = await (await browser.GetAsync(list)).Content.ReadAsStringAsync();
        var shown = html.IndexOf(message, StringComparison.Ordinal);
        Assert.True(shown > 0, $"{list} does not say it");
        Assert.Contains("mat-alert--danger", html[Math.Max(0, shown - 400)..shown]); // as something that went wrong, not as "done"
    }
}
