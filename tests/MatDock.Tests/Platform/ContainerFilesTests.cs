using System.Net;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>The file explorer of a container: reached from the container, called by its name, and the name does not get in the way of a new file's.</summary>
public sealed class ContainerFilesTests : IDisposable
{
    private const string Id = "3f2a9c41d7e0b5a61c2e8f4d9b7a6c5e4d3c2b1a0f9e8d7c6b5a4f3e2d1c0b9a";

    private readonly MatDockFactory _app = new();
    private readonly long _envId;

    public ContainerFilesTests() => _envId = _app.AddLocalEnvironment("files-host");

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> SignInAsync()
    {
        var browser = _app.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    [Fact]
    public async Task The_explorer_is_called_by_the_container_name_and_keeps_it()
    {
        var browser = await SignInAsync();
        var url = $"/Containers/Files?envId={_envId}&container={Id}&containerName=plex&path=config";
        var html = await (await browser.GetAsync(url)).Content.ReadAsStringAsync();

        Assert.Contains("<title>Files &#xB7; plex", html);
        Assert.Contains($"container={Id}&amp;containerName=plex", html); // the links on to the editor and the folders

        var response = await browser.PostAsync($"/Containers/Files?handler=NewFile", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(html),
            ["envId"] = _envId.ToString(), ["volume"] = string.Empty, ["container"] = Id, ["containerName"] = "plex", ["path"] = "config", ["name"] = "notes.txt",
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("containerName=plex", SignIn.Path(response));
        Assert.Contains(_app.Hosts.Commands, c => c.Contains(Id, StringComparison.Ordinal) && c.Contains("config/notes.txt", StringComparison.Ordinal));
    }

    private async Task<(HttpResponseMessage Response, HttpClient Browser)> PostAsync(string handler, HttpContent? file = null, params (string Key, string Value)[] fields)
    {
        var browser = await SignInAsync();
        var html = await (await browser.GetAsync($"/Volumes/Files?envId={_envId}&volume=data&path=config")).Content.ReadAsStringAsync();
        var form = new MultipartFormDataContent();
        foreach (var (key, value) in fields.Concat([("__RequestVerificationToken", SignIn.AntiforgeryToken(html)), ("envId", _envId.ToString()), ("volume", "data"), ("path", "config")]))
        {
            form.Add(new StringContent(value), key);
        }

        if (file is not null)
        {
            form.Add(file, "file", "a.txt");
            form.Add(new StringContent("second"), "file", "../b.txt");
        }

        _app.Hosts.Commands.Clear();
        return (await browser.PostAsync($"/Volumes/Files?handler={handler}", form), browser);
    }

    [Fact]
    public async Task Several_files_are_uploaded_at_once_into_the_folder()
    {
        var (response, browser) = await PostAsync("Upload", new StringContent("first"));

        Assert.Contains(_app.Hosts.Commands, c => c.Contains("config/a.txt", StringComparison.Ordinal));
        Assert.Contains(_app.Hosts.Commands, c => c.Contains("config/b.txt", StringComparison.Ordinal)); // the folder of the sender does not count
        Assert.Contains("2 files uploaded.", await (await browser.GetAsync(SignIn.Path(response))).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_file_that_fails_does_not_hold_up_the_others_and_is_named()
    {
        _app.Hosts.Respond = c => c.Contains("config/a.txt", StringComparison.Ordinal) ? "No space left on device" : null;
        _app.Hosts.Fails = c => c.Contains("config/a.txt", StringComparison.Ordinal);

        var (response, browser) = await PostAsync("Upload", new StringContent("first"));

        Assert.Contains(_app.Hosts.Commands, c => c.Contains("config/b.txt", StringComparison.Ordinal));
        Assert.Contains("1 of 2 files uploaded. a.txt: ", await (await browser.GetAsync(SignIn.Path(response))).Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/backup/old", "backup/old/app.ini")]
    [InlineData("/", "app.ini")]
    public async Task An_entry_moves_into_another_folder(string folder, string expected)
    {
        var (response, _) = await PostAsync("Move", null, ("target", "config/app.ini"), ("folder", folder));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(_app.Hosts.Commands, c => c.Contains("mv -- ", StringComparison.Ordinal) && c.Contains("config/app.ini", StringComparison.Ordinal) && c.Contains($"/{expected}'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("../../etc", "config/app.ini")]
    [InlineData("/backup", "../app.ini")]
    [InlineData("/backup", "")]
    public async Task Nothing_moves_out_of_the_volume(string folder, string target)
    {
        await PostAsync("Move", null, ("target", target), ("folder", folder));

        Assert.DoesNotContain(_app.Hosts.Commands, c => c.Contains("mv -- ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("app.ini", "app-copy.ini")]
    [InlineData("data", "data-copy")]
    [InlineData(".env", ".env-copy")]
    public void A_copy_keeps_the_ending(string name, string copy) => Assert.Equal(copy, MatDock.Web.Pages.Volumes.FilesModel.CopyName(name));

    [Theory]
    [InlineData("/Containers/Logs?EnvId={env}&id=plexid000001", "Logs", "Containers", "plex", "Logs")]
    [InlineData("/Containers/Logs?EnvId={env}&stack=media", "Logs", "Stacks", "media", "Logs")]
    [InlineData("/Terminal?envId={env}&container=plexid000001&containerName=plex", "Shell", "Containers", "plex", "Shell")]
    [InlineData("/Terminal?envId={env}&container=plexid000001", "Shell", "Containers", "plex", "Shell")]
    [InlineData("/Terminal?envId={env}", "Shell", "Environments", "files-host", "Shell")]
    [InlineData("/Volumes/Files?envId={env}&volume=data", "Files", "Volumes", "data", "Files")]
    [InlineData("/Volumes/FileEdit?envId={env}&volume=data&path=conf/app.ini", null, "Volumes", "data", "conf", "app.ini")]
    public async Task A_page_of_a_container_a_volume_or_a_host_is_called_by_its_name(string path, string? word, params string[] steps)
    {
        _app.Hosts.Containers.Add("{\"ID\":\"plexid000001\",\"Names\":\"plex\",\"Image\":\"plex\",\"State\":\"running\",\"Status\":\"Up 1 hour\",\"Labels\":\"\",\"Ports\":\"\"}");
        path = path.Replace("{env}", _envId.ToString(), StringComparison.Ordinal);
        var html = await (await (await SignInAsync()).GetAsync(path)).Content.ReadAsStringAsync();

        UiTests.AssertToolkitRules(path, html);
        Assert.Contains(word is null ? "<h1>app.ini</h1>" : $"<h1>{steps[^2]}</h1>", html);
        Assert.Contains(word is null ? "<title>app.ini" : $"<title>{word} &#xB7; {steps[^2]}", html);
        var crumbs = System.Text.RegularExpressions.Regex.Match(html, "<nav class=\"mat-crumbs\".*?</nav>", System.Text.RegularExpressions.RegexOptions.Singleline).Value;
        Assert.Equal(["MatDock", .. steps], System.Text.RegularExpressions.Regex.Matches(crumbs, ">([^<>/]*[A-Za-z][^<>/]*)<").Select(m => m.Groups[1].Value.Trim()).ToArray());
    }

    [Fact]
    public async Task Without_a_name_the_short_id_stands_in()
    {
        var browser = await SignInAsync();
        var html = await (await browser.GetAsync($"/Containers/Files?envId={_envId}&container={Id}")).Content.ReadAsStringAsync();
        Assert.Contains("<title>Files &#xB7; " + Id[..12] + " ", html);
    }
}
