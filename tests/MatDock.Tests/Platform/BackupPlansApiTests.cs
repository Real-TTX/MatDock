using System.Net;
using System.Text;
using System.Text.Json;
using MatDock.Core.Entities;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// The backup plans of MatOS by the API (apiVersion 10): an FTP target, a bundle schedule with a cron, by hand only, a list of stacks and volumes, run
/// now, the bundles with their schedule and volume archives, and the archives of single volumes (list, delete, download).
/// </summary>
public sealed class BackupPlansApiTests
{
    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        Assert.DoesNotContain("s3cret", text);
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    [Fact]
    public async Task An_ftp_target_is_made_read_without_its_password_and_tested()
    {
        using var site = new MatDockFactory();
        var api = site.Api(MatDockFactory.EngineKey);

        var created = await ReadAsync(await api.PostAsync("/api/v1/backup-targets", Json(new
        {
            name = "Nas", type = "ftp", managedBy = "matos", ftpHost = "127.0.0.1", ftpPort = 1, ftpDirectory = "/backups", ftpUsername = "backup",
            ftpPassword = "s3cret", ftpEncryption = "none",
        })), HttpStatusCode.Created);

        var id = created.GetProperty("id").GetInt64();
        Assert.Equal("ftp", created.GetProperty("type").GetString());
        Assert.Equal(1, created.GetProperty("ftpPort").GetInt32());
        Assert.Equal("none", created.GetProperty("ftpEncryption").GetString());
        Assert.True(created.GetProperty("hasFtpPassword").GetBoolean());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("ftpCertificate").ValueKind);

        // Nothing answers on port 1: the test says so, and there is no certificate to pin.
        var test = await ReadAsync(await api.PostAsync($"/api/v1/backup-targets/{id}/test", null));
        Assert.False(test.GetProperty("ok").GetBoolean());
        Assert.StartsWith("FTP:", test.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, test.GetProperty("ftpCertificate").ValueKind);

        var input = await ReadAsync(await api.PostAsync("/api/v1/backup-targets/test", Json(new { id, name = "Nas", ftpHost = "127.0.0.1", ftpPort = 1, ftpEncryption = "none" })));
        Assert.False(input.GetProperty("ok").GetBoolean());
        Assert.True(input.TryGetProperty("ftpCertificate", out _));

        var bad = await api.PostAsync("/api/v1/backup-targets", Json(new { name = "X", type = "ftp", ftpHost = "nas", ftpEncryption = "ssl" }));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task A_plan_is_put_read_and_run_by_hand()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        var api = site.Api(MatDockFactory.EngineKey);

        // By hand only, no stacks and no volumes: a run that does nothing, but runs.
        var put = await ReadAsync(await api.PutAsync("/api/v1/backup-schedules/matos-plan-1", Json(new
        {
            managedBy = "matos", manual = true, stacks = Array.Empty<string>(), volumes = Array.Empty<string>(), retention = 3, keepDaily = 7, keepWeekly = 4, keepMonthly = 12,
        })));
        Assert.True(put.GetProperty("manual").GetBoolean());
        Assert.Equal(JsonValueKind.Null, put.GetProperty("nextRunAt").ValueKind);
        Assert.Equal(0, put.GetProperty("stacks").GetArrayLength());
        Assert.Equal(7, put.GetProperty("keepDaily").GetInt32());
        Assert.Equal(12, put.GetProperty("keepMonthly").GetInt32());
        Assert.False(put.GetProperty("running").GetBoolean());

        var run = await ReadAsync(await api.PostAsync("/api/v1/backup-schedules/matos-plan-1/run", null), HttpStatusCode.Accepted);
        Assert.True(run.GetProperty("started").GetBoolean());

        JsonElement plan = default;
        for (var i = 0; i < 100; i++)
        {
            plan = (await ReadAsync(await api.GetAsync("/api/v1/backup-schedules"))).EnumerateArray().Single(s => s.GetProperty("name").GetString() == "matos-plan-1");
            if (!plan.GetProperty("running").GetBoolean() && plan.GetProperty("lastRunAt").ValueKind != JsonValueKind.Null)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.True(plan.GetProperty("lastRunOk").GetBoolean(), plan.GetProperty("lastStatus").GetString());
        Assert.Equal(0, plan.GetProperty("lastRunBytes").GetInt64());

        var missing = await api.PostAsync("/api/v1/backup-schedules/nope/run", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // An old body on the same name: a daily schedule again, with no list.
        var old = await ReadAsync(await api.PutAsync("/api/v1/backup-schedules/matos-plan-1", Json(new { managedBy = "matos", time = "04:30" })));
        Assert.False(old.GetProperty("manual").GetBoolean());
        Assert.Equal("daily", old.GetProperty("frequency").GetString());
        Assert.Equal(JsonValueKind.Null, old.GetProperty("stacks").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, old.GetProperty("nextRunAt").ValueKind);
    }

    [Fact]
    public async Task Bundles_name_their_schedule_and_their_volume_archives()
    {
        using var site = new MatDockFactory();
        var envId = site.AddLocalEnvironment();
        var api = site.Api(MatDockFactory.EngineKey);
        var (bundleId, archiveId, singleId, scheduleId) = site.Db(db =>
        {
            var task = new ScheduledTask { Name = "matos-plan-2", Action = ScheduleAction.BundleBackup, Trigger = ScheduleTrigger.Manual, EnvironmentId = envId };
            db.ScheduledTasks.Add(task);
            db.SaveChanges();
            var bundle = new StackBackup
            {
                EnvironmentId = envId, EnvironmentName = "local", StackName = "app", Kind = StackBackupKind.Scheduled, Status = StackBackupStatus.Succeeded,
                ManifestFileName = "app.mdbundle.json", SizeBytes = 300, VolumeCount = 1, ScheduledTaskId = task.Id,
            };
            db.StackBackups.Add(bundle);
            db.SaveChanges();
            var archive = new VolumeBackup { SourceEnvironmentId = envId, SourceEnvironmentName = "local", VolumeName = "app_data", FileName = "a.tar", SizeBytes = 200, StackBackupId = bundle.Id };
            var single = new VolumeBackup { SourceEnvironmentId = envId, SourceEnvironmentName = "local", VolumeName = "media", FileName = "m.tar", SizeBytes = 50, ScheduledTaskId = task.Id, Note = "n" };
            db.VolumeBackups.AddRange(archive, single);
            db.SaveChanges();
            return (bundle.Id, archive.Id, single.Id, task.Id);
        });

        var bundles = await ReadAsync(await api.GetAsync("/api/v1/backups"));
        var b = bundles.EnumerateArray().Single();
        Assert.Equal(scheduleId, b.GetProperty("scheduleId").GetInt64());
        Assert.Equal("matos-plan-2", b.GetProperty("scheduleName").GetString());
        var volume = b.GetProperty("volumes").EnumerateArray().Single();
        Assert.Equal((archiveId, "app_data", 200L), (volume.GetProperty("id").GetInt64(), volume.GetProperty("volume").GetString(), volume.GetProperty("sizeBytes").GetInt64()));

        // Only the archives of single volumes are listed.
        var singles = await ReadAsync(await api.GetAsync("/api/v1/volume-backups"));
        var s = singles.EnumerateArray().Single();
        Assert.Equal(singleId, s.GetProperty("id").GetInt64());
        Assert.Equal("scheduled", s.GetProperty("kind").GetString());
        Assert.Equal("matos-plan-2", s.GetProperty("scheduleName").GetString());
        Assert.Equal(envId, s.GetProperty("environmentId").GetInt64());
        Assert.Equal(0, (await ReadAsync(await api.GetAsync("/api/v1/volume-backups?volume=other"))).GetArrayLength());

        // An archive of a bundle goes with its bundle; a single one is deleted; then it is gone.
        Assert.Equal(HttpStatusCode.Conflict, (await api.DeleteAsync($"/api/v1/volume-backups/{archiveId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync($"/api/v1/volume-backups/{singleId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.DeleteAsync($"/api/v1/volume-backups/{singleId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"/api/v1/volume-backups/{singleId}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.PostAsync("/api/v1/volume-backups/999/restore", Json(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync($"/api/v1/volume-backups/{archiveId}/restore", Json(new { volume = "no good!" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync("/api/v1/volumes/no%20good/backups", Json(new { }))).StatusCode);
    }

    [Fact]
    public async Task The_pages_show_a_plan_and_an_ftp_target()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        var api = site.Api(MatDockFactory.EngineKey);
        await ReadAsync(await api.PutAsync("/api/v1/backup-schedules/matos-plan-3", Json(new { manual = true, stacks = new[] { "app" }, volumes = new[] { "media" }, keepWeekly = 4 })));
        var target = await ReadAsync(await api.PostAsync("/api/v1/backup-targets", Json(new { name = "Nas", type = "ftp", ftpHost = "nas", ftpEncryption = "implicit" })), HttpStatusCode.Created);
        var scheduleId = site.Db(db => db.ScheduledTasks.Single(t => t.Name == "matos-plan-3").Id);

        var browser = site.Browser();
        var login = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", login)).StatusCode);

        var list = await (await browser.GetAsync("/Schedules")).Content.ReadAsStringAsync();
        Assert.Contains("By hand only", list);
        Assert.Contains("Stack app &#x2B; volume media", list); // the encoder writes + as &#x2B;

        var edit = await browser.GetAsync($"/Schedules/Edit?id={scheduleId}");
        var html = await edit.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        Assert.Contains("<option value=\"Manual\" selected=\"selected\">", html);
        Assert.Contains("Volumes alone", html);
        Assert.Contains("4 weekly", html);

        var targetPage = await (await browser.GetAsync($"/Settings/BackupTargetEdit?id={target.GetProperty("id").GetInt64()}")).Content.ReadAsStringAsync();
        Assert.Contains("FTP folder", targetPage);
        Assert.Contains("<option value=\"Implicit\" selected=\"selected\">", targetPage);
        var settings = await (await browser.GetAsync("/Settings?tab=backup")).Content.ReadAsStringAsync();
        Assert.Contains("ftps://nas/", settings);
    }

    [Fact]
    public async Task A_stored_archive_is_downloaded_as_it_is()
    {
        using var site = new MatDockFactory();
        var envId = site.AddLocalEnvironment();
        var api = site.Api(MatDockFactory.EngineKey);
        var paths = (MatDock.Core.Configuration.AppPaths)site.Services.GetService(typeof(MatDock.Core.Configuration.AppPaths))!;
        Directory.CreateDirectory(paths.BackupsPath);
        await File.WriteAllTextAsync(Path.Combine(paths.BackupsPath, "1_media_20261129120000_ab12cd34.tar"), "tar bytes");
        var id = site.Db(db =>
        {
            var single = new VolumeBackup { SourceEnvironmentId = envId, SourceEnvironmentName = "local", VolumeName = "media", FileName = "1_media_20261129120000_ab12cd34.tar", SizeBytes = 9 };
            db.VolumeBackups.Add(single);
            db.SaveChanges();
            return single.Id;
        });

        var response = await api.GetAsync($"/api/v1/volume-backups/{id}/download");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("tar bytes", await response.Content.ReadAsStringAsync());
        Assert.Equal("1_media_20261129120000_ab12cd34.tar", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
    }
}
