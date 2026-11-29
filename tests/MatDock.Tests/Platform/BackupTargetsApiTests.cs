using System.Net;
using System.Text;
using System.Text.Json;
using MatDock.Core.Entities;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// Backup targets by the API: made, read without a password or key, changed (blank keeps a secret, the type stays), tested, refused while backups
/// or a schedule use them, deleted.
/// </summary>
public sealed class BackupTargetsApiTests
{
    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        Assert.DoesNotContain("s3cret", text);
        Assert.DoesNotContain("PRIVATE KEY", text);
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    [Fact]
    public async Task An_sftp_target_is_made_and_read_without_its_secrets()
    {
        using var site = new MatDockFactory();
        var api = site.Api(MatDockFactory.EngineKey);

        var created = await ReadAsync(await api.PostAsync("/api/v1/backup-targets", Json(new
        {
            name = "Box", type = "sftp", managedBy = "matos", sftpHost = "box.example.com", sftpPort = 2222, sftpDirectory = "/backups",
            sftpUsername = "backup", sftpPassword = "s3cret",
        })), HttpStatusCode.Created);

        var id = created.GetProperty("id").GetInt64();
        Assert.Equal("sftp", created.GetProperty("type").GetString());
        Assert.Equal("matos", created.GetProperty("managedBy").GetString());
        Assert.Equal(2222, created.GetProperty("sftpPort").GetInt32());
        Assert.True(created.GetProperty("hasSftpPassword").GetBoolean());
        Assert.False(created.GetProperty("hasSftpPrivateKey").GetBoolean());

        var row = site.Db(db => db.BackupTargets.Single(t => t.Id == id));
        Assert.NotNull(row.EncryptedSftpPassword);
        Assert.NotEqual("s3cret", row.EncryptedSftpPassword);

        var list = await ReadAsync(await api.GetAsync("/api/v1/backup-targets"));
        Assert.Equal("Box", list.EnumerateArray().Single().GetProperty("name").GetString());
        Assert.Equal(0, list.EnumerateArray().Single().GetProperty("backupCount").GetInt32());
    }

    [Fact]
    public async Task A_change_keeps_a_blank_secret_and_the_type()
    {
        using var site = new MatDockFactory();
        var api = site.Api(MatDockFactory.EngineKey);
        var created = await ReadAsync(await api.PostAsync("/api/v1/backup-targets", Json(new
        {
            name = "Dav", type = "webdav", webDavUrl = "https://cloud.example.com/dav/Backups", webDavUsername = "me", webDavPassword = "s3cret",
        })), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        var stored = site.Db(db => db.BackupTargets.Single(t => t.Id == id).EncryptedWebDavPassword);

        var changed = await ReadAsync(await api.PutAsync($"/api/v1/backup-targets/{id}", Json(new
        {
            name = "Cloud", webDavUrl = "https://cloud.example.com/dav/Other", webDavUsername = "me",
        })));
        Assert.Equal("Cloud", changed.GetProperty("name").GetString());
        Assert.Equal("https://cloud.example.com/dav/Other", changed.GetProperty("webDavUrl").GetString());
        Assert.Equal(stored, site.Db(db => db.BackupTargets.Single(t => t.Id == id).EncryptedWebDavPassword));

        var otherType = await api.PutAsync($"/api/v1/backup-targets/{id}", Json(new { name = "Cloud", type = "smb", smbHost = "h", smbShare = "s" }));
        Assert.Equal(HttpStatusCode.BadRequest, otherType.StatusCode);
    }

    [Fact]
    public async Task Invalid_input_is_refused_with_the_reason()
    {
        using var site = new MatDockFactory();
        var api = site.Api(MatDockFactory.EngineKey);

        var noType = await api.PostAsync("/api/v1/backup-targets", Json(new { name = "x", type = "dropbox" }));
        Assert.Equal(HttpStatusCode.BadRequest, noType.StatusCode);
        Assert.Contains("type must be", await noType.Content.ReadAsStringAsync());

        var noSecret = await api.PostAsync("/api/v1/backup-targets", Json(new { name = "x", type = "sftp", sftpHost = "h", sftpUsername = "u" }));
        Assert.Equal(HttpStatusCode.BadRequest, noSecret.StatusCode);
        Assert.Contains("password or a private key", await noSecret.Content.ReadAsStringAsync());

        var badKey = await api.PostAsync("/api/v1/backup-targets", Json(new { name = "x", type = "sftp", sftpHost = "h", sftpUsername = "u", sftpPrivateKey = "nonsense" }));
        Assert.Equal(HttpStatusCode.BadRequest, badKey.StatusCode);
    }

    [Fact]
    public async Task A_test_of_an_unreachable_server_says_why()
    {
        using var site = new MatDockFactory();
        var api = site.Api(MatDockFactory.EngineKey);

        var result = await ReadAsync(await api.PostAsync("/api/v1/backup-targets/test", Json(new
        {
            name = "x", type = "sftp", sftpHost = "127.0.0.1", sftpPort = 9, sftpUsername = "u", sftpPassword = "s3cret",
        })));
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.StartsWith("SFTP:", result.GetProperty("message").GetString());

        var invalid = await ReadAsync(await api.PostAsync("/api/v1/backup-targets/test", Json(new { name = "x", type = "webdav", webDavUrl = "nas" })));
        Assert.False(invalid.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task A_target_in_use_is_not_deleted()
    {
        using var site = new MatDockFactory();
        var api = site.Api(MatDockFactory.EngineKey);
        var created = await ReadAsync(await api.PostAsync("/api/v1/backup-targets", Json(new
        {
            name = "NAS", type = "smb", smbHost = "nas", smbShare = "backups",
        })), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        var envId = site.AddLocalEnvironment();

        site.Db(db =>
        {
            db.StackBackups.Add(new StackBackup { StackName = "app", EnvironmentId = envId, BackupTargetId = id, BackupTargetName = "NAS", Status = StackBackupStatus.Succeeded });
            return db.SaveChanges();
        });
        var refused = await api.DeleteAsync($"/api/v1/backup-targets/{id}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("1 backup", await refused.Content.ReadAsStringAsync());

        site.Db(db =>
        {
            db.StackBackups.RemoveRange(db.StackBackups);
            db.ScheduledTasks.Add(new ScheduledTask { Name = "nightly", OptionsJson = $"{{\"BackupTargetId\":{id}}}" });
            return db.SaveChanges();
        });
        var bySchedule = await api.DeleteAsync($"/api/v1/backup-targets/{id}");
        Assert.Equal(HttpStatusCode.Conflict, bySchedule.StatusCode);
        Assert.Contains("nightly", await bySchedule.Content.ReadAsStringAsync());

        site.Db(db =>
        {
            db.ScheduledTasks.RemoveRange(db.ScheduledTasks);
            return db.SaveChanges();
        });
        Assert.Equal(HttpStatusCode.NoContent, (await api.DeleteAsync($"/api/v1/backup-targets/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"/api/v1/backup-targets/{id}")).StatusCode);
    }
}
