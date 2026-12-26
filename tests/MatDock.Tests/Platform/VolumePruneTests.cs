using System.Net;
using System.Text.RegularExpressions;
using MatDock.Core.Docker;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>Deleting the unused volumes: only on the environment the page was opened for, and only what it showed.</summary>
public sealed class VolumePruneTests : IDisposable
{
    private readonly MatDockFactory _app = new();
    private readonly long _envId;
    private readonly long _otherId;

    public VolumePruneTests()
    {
        _envId = _app.AddLocalEnvironment("prune-host");
        _otherId = _app.AddLocalEnvironment("other-host");
        _app.Connection.UnusedVolumes = [new DockerUnusedVolume("old_data", false), new DockerUnusedVolume("nas_share", true)];
    }

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> SignInAsync()
    {
        var browser = _app.Browser();
        var html = await browser.GetStringAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    /// <summary>Posts the form of <paramref name="page"/> as the browser would.</summary>
    private static async Task<string> DeleteAsync(HttpClient browser, string page, params (string Key, string Value)[] more)
    {
        var shown = WebUtility.HtmlDecode(Regex.Match(page, "name=\"Shown\"[^>]*value=\"([^\"]*)\"").Groups[1].Value);
        var env = Regex.Match(page, "name=\"Env\"[^>]*value=\"(\\d*)\"").Groups[1].Value;
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", SignIn.AntiforgeryToken(page)), new("Shown", shown), new("Env", env), new("IncludeLocal", "true") };
        form.AddRange(more.Select(m => new KeyValuePair<string, string>(m.Key, m.Value)));
        var response = await browser.PostAsync("/Volumes/Prune", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task It_deletes_what_the_page_showed_on_its_environment_and_no_network_share()
    {
        var browser = await SignInAsync();
        var page = await browser.GetStringAsync($"/Volumes/Prune?Env={_envId}");

        await DeleteAsync(browser, page);

        Assert.Equal(["volume:old_data"], _app.Connection.Removed); // once: not on the other host too
    }

    [Fact]
    public async Task A_volume_that_got_unused_since_is_left_alone()
    {
        var browser = await SignInAsync();
        var page = await browser.GetStringAsync($"/Volumes/Prune?Env={_envId}");
        _app.Connection.UnusedVolumes = [.. _app.Connection.UnusedVolumes, new DockerUnusedVolume("shop_db", false)];

        await DeleteAsync(browser, page);

        Assert.Equal(["volume:old_data"], _app.Connection.Removed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_environment_that_is_gone_or_switched_off_does_not_mean_all_the_others(bool gone)
    {
        var browser = await SignInAsync();
        var page = await browser.GetStringAsync($"/Volumes/Prune?Env={_envId}");
        _app.Db(db =>
        {
            var env = db.Environments.Single(e => e.Id == _envId);
            if (gone)
            {
                db.Environments.Remove(env);
            }

            env.IsEnabled = false;
            return db.SaveChanges();
        });

        var after = await DeleteAsync(browser, page, ("Shown", $"{_otherId}|old_data"));

        Assert.Empty(_app.Connection.Removed);
        Assert.Contains("This environment is not available.", after);
    }
}
