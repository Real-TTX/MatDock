using System.Net;
using System.Text.Json;
using MatDock.Core.Configuration;
using MatDock.Core.Entities;
using MatDock.Core.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>The pages of the backups: what they say about their state, what stands in a group, downloads, and a restore that runs on its own.</summary>
public sealed class BackupPagesTests : IDisposable
{
    private readonly MatDockFactory _site = new();
    private readonly long _envId;

    public BackupPagesTests() => _envId = _site.AddLocalEnvironment("pages-host");

    public void Dispose() => _site.Dispose();

    private async Task<HttpClient> AdminAsync()
    {
        var browser = _site.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html)).StatusCode);
        return browser;
    }

    private static async Task<string> TextAsync(HttpClient browser, string url)
    {
        var response = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string page, string url, params (string Key, string Value)[] fields)
    {
        var html = await TextAsync(browser, page);
        var form = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", SignIn.AntiforgeryToken(html)) };
        form.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return await browser.PostAsync(url, new FormUrlEncodedContent(form));
    }

    private void Seed(long environmentId, string environmentName, string? file = null) => _site.Db(db =>
    {
        var bundle = new StackBackup { EnvironmentId = environmentId, EnvironmentName = environmentName, StackName = "shop", Status = StackBackupStatus.Succeeded, ManifestFileName = "shop.json", VolumeCount = 1 };
        db.StackBackups.Add(bundle);
        db.SaveChanges();
        db.VolumeBackups.Add(new VolumeBackup { VolumeName = "shop_db", FileName = file ?? "shop_db.tar", SizeBytes = 100, SourceEnvironmentId = environmentId, SourceEnvironmentName = environmentName, StackBackupId = bundle.Id });
        db.VolumeBackups.Add(new VolumeBackup { VolumeName = "lonely", FileName = "lonely.tar", SizeBytes = 100, SourceEnvironmentId = environmentId, SourceEnvironmentName = environmentName });
        return db.SaveChanges();
    });

    [Fact]
    public async Task The_overview_counts_and_groups_the_volumes_of_a_stack_under_it()
    {
        Seed(_envId, "pages-host");
        _site.Db(db =>
        {
            db.Stacks.Add(new Stack { EnvironmentId = _envId, Name = "shop", ComposeYaml = "services: {}" });
            db.Stacks.Add(new Stack { EnvironmentId = _envId, Name = "bare", ComposeYaml = "services: {}" });
            db.Stacks.Add(new Stack { EnvironmentId = 9999, Name = "of-a-host-that-is-gone", ComposeYaml = "services: {}" });
            return db.SaveChanges();
        });
        var browser = await AdminAsync();
        var html = await TextAsync(browser, "/Backups");

        Assert.Contains("No automatic backups yet.", html);
        Assert.Contains("/Schedules/Edit?action=BundleBackup", html);
        Assert.Contains("2 backups", html); // the stack with its volume is one, the volume of its own the other
        Assert.Matches("Stacks </span>without a backup</span>\\s*<span class=\"mat-stat__value\">1<", html);

        var without = await TextAsync(browser, "/Stacks?view=list&EnvId=0&Backup=none");
        Assert.Contains(">bare<", without);
        Assert.DoesNotContain(">shop<", without);
        Assert.DoesNotContain("of-a-host-that-is-gone", without);
    }

    [Fact]
    public async Task The_details_of_a_backup_show_its_course_and_an_older_one_its_message()
    {
        var (withLog, without) = _site.Db(db =>
        {
            var failed = new StackBackup { EnvironmentId = _envId, EnvironmentName = "pages-host", StackName = "maps", Status = StackBackupStatus.Failed, Message = "short",
                Log = "2026-12-27T03:30:00Z Stopped maps-db-1 (2 s).\n2026-12-27T03:31:00Z tiles: failed after 60 s. <the share did not answer in time>\n" };
            var old = new StackBackup { EnvironmentId = _envId, EnvironmentName = "pages-host", StackName = "maps", Status = StackBackupStatus.Failed, Message = "only this" };
            db.StackBackups.AddRange(failed, old);
            db.SaveChanges();
            return (failed.Id, old.Id);
        });
        var browser = await AdminAsync();

        Assert.Contains($"/Backups/Details?id={withLog}", await TextAsync(browser, "/Backups"));
        var html = await TextAsync(browser, $"/Backups/Details?id={withLog}");
        Assert.Contains("Stopped maps-db-1 (2 s).", html);
        Assert.Contains("&lt;the share did not answer in time&gt;", html);
        Assert.Contains("only this", await TextAsync(browser, $"/Backups/Details?id={without}"));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/Backups/Details?id=999999")).StatusCode);
    }

    [Fact]
    public async Task A_volume_is_downloaded_as_it_is_stored()
    {
        Seed(_envId, "pages-host", "shop_db.tar");
        var folder = _site.Services.GetRequiredService<AppPaths>().BackupsPath;
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "shop_db.tar"), "the archive");
        var id = _site.Db(db => db.VolumeBackups.Single(v => v.VolumeName == "shop_db").Id);

        var response = await (await AdminAsync()).GetAsync($"/Backups?handler=Download&id={id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("shop_db", response.Content.Headers.ContentDisposition!.ToString());
        Assert.Contains("the archive", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_backup_of_a_host_that_is_gone_asks_where_to_put_it()
    {
        Seed(4711, "old-host");
        var id = _site.Db(db => db.VolumeBackups.Single(v => v.VolumeName == "lonely").Id);
        var browser = await AdminAsync();
        var page = $"/Backups/Restore?id={id}";

        var html = await TextAsync(browser, page);
        Assert.Contains("Choose an environment", html);
        Assert.DoesNotContain($"<option value=\"{_envId}\" selected", html); // not silently the first one

        var refused = await PostAsync(browser, page, page, ("Input.EnvironmentId", ""), ("Input.Name", "lonely"));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
    }

    [Fact]
    public async Task The_question_before_a_restore_names_what_is_replaced()
    {
        Seed(_envId, "pages-host");
        var volume = _site.Db(db => db.VolumeBackups.Single(v => v.VolumeName == "lonely").Id);
        var bundle = _site.Db(db => db.StackBackups.Single().Id);
        var browser = await AdminAsync();

        var html = await TextAsync(browser, $"/Backups/Restore?id={volume}");
        Assert.Contains("data-confirm=\"The data in lonely on pages-host is replaced.\"", html);
        Assert.Contains("data-restore-keep=\"Nothing is replaced. If {name} on {env} holds data, the restore stops.\"", html); // the script fills it in for another name
        Assert.Contains("data-own-name=\"lonely\"", html);

        html = await TextAsync(browser, $"/Backups/Restore?bundle={bundle}");
        Assert.Contains("The data in the volumes of shop on pages-host is replaced", html);
    }

    [Fact]
    public async Task A_stack_backup_of_this_MatDock_goes_back_into_its_own_stack_only()
    {
        Seed(_envId, "pages-host");
        var page = $"/Backups/Restore?bundle={_site.Db(db => db.StackBackups.Single().Id)}";
        var browser = await AdminAsync();
        _site.Hosts.Commands.Clear();

        var refused = await PostAsync(browser, page, page, ("Input.EnvironmentId", _envId.ToString()), ("Input.Name", "shop-copy"), ("Input.Overwrite", "true"));

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("This backup goes back into its own stack, shop.", await refused.Content.ReadAsStringAsync());
        Assert.Empty(_site.Hosts.Commands);
    }

    [Fact]
    public async Task A_copy_from_a_file_needs_a_name_a_stack_can_have()
    {
        var folder = _site.Services.GetRequiredService<AppPaths>().BackupsPath;
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "shop.mdbundle.json"), JsonSerializer.Serialize(new { name = "shop", compose = "services: {}", volumes = Array.Empty<object>() }));
        const string page = "/Backups/Restore?targetId=0&fileName=shop.mdbundle.json";

        var refused = await PostAsync(await AdminAsync(), page, page, ("Input.EnvironmentId", _envId.ToString()), ("Input.Name", "R2B-Big"));

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Matches("data-valmsg-for=\"Input.Name\"[^>]*>Lowercase letters, digits, - and _ only", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_restore_runs_as_an_operation_and_does_not_hang_on_the_request()
    {
        Seed(_envId, "pages-host");
        var id = _site.Db(db => db.VolumeBackups.Single(v => v.VolumeName == "lonely").Id);
        var browser = await AdminAsync();
        var page = $"/Backups/Restore?id={id}";
        var html = await TextAsync(browser, page);
        Assert.Contains($"<option value=\"{_envId}\" selected", html.Replace("selected=\"selected\" value", "value"));

        // The token stands in the restore form itself; one of another form on the page does not help the browser.
        var form = html[html.IndexOf("data-confirm-title=\"Restore", StringComparison.Ordinal)..];
        Assert.Contains("__RequestVerificationToken", form[..form.IndexOf("</form>", StringComparison.Ordinal)]);

        var started = await PostAsync(browser, page, page, ("Input.EnvironmentId", _envId.ToString()), ("Input.Name", "lonely"), ("Input.Overwrite", "true"));

        Assert.Equal(HttpStatusCode.Redirect, started.StatusCode);
        var op = System.Web.HttpUtility.ParseQueryString(new Uri("http://x" + SignIn.Path(started)).Query)["op"]!;
        await _site.Services.GetRequiredService<OperationRegistry>().WaitAsync(op);
        var operation = _site.Services.GetRequiredService<OperationRegistry>().Get(op)!;
        Assert.True(operation.IsFinished); // its archive is not there: it failed on its own and says so, with the page to come back to
        Assert.Contains(op, await TextAsync(browser, SignIn.Path(started)));
    }

    [Fact]
    public async Task A_schedule_ticks_names_keeps_one_that_is_gone_and_says_what_is_missing_at_its_field()
    {
        _site.Hosts.Respond = c => c.Contains("volume ls", StringComparison.Ordinal) ? JsonSerializer.Serialize(new { Name = "shop_db", Driver = "local" }) : null;
        var browser = await AdminAsync();
        (string, string)[] valid = [("Input.Name", "Volumes"), ("Input.Action", "Backup"), ("Input.Trigger", "Cron"), ("Input.Cron", "0 3 * * *"), ("Input.EnvironmentId", _envId.ToString())];

        var refused = await PostAsync(browser, "/Schedules/Edit", "/Schedules/Edit?handler=Save", valid);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("Choose at least one volume.", await refused.Content.ReadAsStringAsync());

        var saved = await PostAsync(browser, "/Schedules/Edit", "/Schedules/Edit?handler=Save", [.. valid, ("Input.Volumes", "shop_db"), ("Input.Volumes", "gone_data"), ("Input.RetentionCount", "")]);
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var task = _site.Db(db => db.ScheduledTasks.Single(t => t.Name == "Volumes"));

        var html = await TextAsync(browser, $"/Schedules/Edit?id={task.Id}");
        Assert.Matches("value=\"gone_data\"[^>]*checked", html);
        Assert.Contains("(not found)", html);
        Assert.Contains("value=\"shop_db\"", html);
    }
}
