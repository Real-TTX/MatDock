using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// A folder of the host as a volume by the API (apiVersion 13): made with the local driver's bind and mounted once, refused when it is not there (and removed
/// again) or a place of the system, read back as kind folder, tested, changed while no container uses it, and the free space of the filesystem of a volume.
/// </summary>
public sealed class FolderVolumesApiTests
{
    private const string FolderVolume = """
        [{"CreatedAt":"2026-12-04T10:00:00Z","Driver":"local","Labels":{"matdock.managedBy":"matos","matdock.description":"Photos"},"Mountpoint":"/var/lib/docker/volumes/photos/_data","Name":"photos","Options":{"device":"/srv/photos","o":"bind","type":"none"},"Scope":"local"}]
        """;

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static List<string> Commands(MatDockFactory site)
    {
        lock (site.Hosts.Commands)
        {
            return [.. site.Hosts.Commands];
        }
    }

    [Fact]
    public async Task A_folder_is_made_mounted_once_and_read_back()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        var created = false;
        site.Hosts.Fails = cmd => cmd.Contains("volume inspect 'photos'", StringComparison.Ordinal) && !created;
        site.Hosts.Respond = cmd =>
        {
            if (cmd.Contains(" volume create ", StringComparison.Ordinal))
            {
                created = true;
            }

            return cmd.Contains("volume ls -q", StringComparison.Ordinal) ? (created ? FolderVolume : "[]")
                : cmd.Contains("WRITABLE", StringComparison.Ordinal) ? "WRITABLE 3"
                : null;
        };
        var api = site.Api(MatDockFactory.EngineKey);

        var volume = await ReadAsync(await api.PostAsync("/api/v1/volumes", Json(new { name = "photos", kind = "folder", folderPath = "/srv/photos", description = "Photos", managedBy = "matos" })),
            HttpStatusCode.Created);
        Assert.Equal("folder", volume.GetProperty("kind").GetString());
        Assert.Equal("/srv/photos", volume.GetProperty("folderPath").GetString());
        Assert.Equal("matos", volume.GetProperty("managedBy").GetString());
        Assert.False(volume.GetProperty("readOnly").GetBoolean());
        Assert.Equal(JsonValueKind.Null, volume.GetProperty("smbHost").ValueKind);

        var commands = Commands(site);
        var create = Assert.Single(commands, c => c.Contains(" volume create ", StringComparison.Ordinal));
        Assert.Contains("--driver local --opt type='none' --opt o='bind' --opt device='/srv/photos' --label 'matdock.managedBy=matos' --label 'matdock.description=Photos' 'photos'", create);
        var mount = commands.FindIndex(c => c.Contains("WRITABLE", StringComparison.Ordinal));
        Assert.True(mount > commands.IndexOf(create), "The folder is mounted once after it is made.");
        Assert.Contains("-v 'photos':/data", commands[mount]);
        Assert.DoesNotContain(commands, c => c.Contains(" volume rm ", StringComparison.Ordinal) || c.Contains("mkdir", StringComparison.Ordinal));

        // GET /volumes and GET /volumes/{name} say the same.
        var list = await ReadAsync(await api.GetAsync("/api/v1/volumes"));
        Assert.Equal("/srv/photos", list.EnumerateArray().Single().GetProperty("folderPath").GetString());
        var one = await ReadAsync(await api.GetAsync("/api/v1/volumes/photos"));
        Assert.Equal("folder", one.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_folder_that_is_not_there_is_refused_and_its_volume_removed()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        site.Hosts.Fails = cmd => cmd.Contains("volume inspect 'photos'", StringComparison.Ordinal) || cmd.Contains("WRITABLE", StringComparison.Ordinal);
        site.Hosts.Respond = cmd => cmd.Contains("WRITABLE", StringComparison.Ordinal)
            ? "docker: Error response from daemon: error while mounting volume '/var/lib/docker/volumes/photos/_data': failed to mount local volume: mount /srv/nope:/var/lib/docker/volumes/photos/_data, flags: 0x1000: no such file or directory."
            : null;
        var api = site.Api(MatDockFactory.EngineKey);

        var response = await api.PostAsync("/api/v1/volumes", Json(new { name = "photos", kind = "folder", folderPath = "/srv/nope", managedBy = "matos" }));
        var body = await ReadAsync(response, HttpStatusCode.BadRequest);
        var message = body.GetProperty("error").GetString()!;
        Assert.StartsWith("The folder /srv/nope does not exist on this machine or cannot be used:", message);
        Assert.Contains("no such file or directory", message);

        var commands = Commands(site);
        var rm = commands.FindIndex(c => c.Contains(" volume rm 'photos'", StringComparison.Ordinal));
        Assert.True(rm > commands.FindIndex(c => c.Contains("WRITABLE", StringComparison.Ordinal)), "The volume is removed again after the failed mount.");
    }

    [Theory]
    [InlineData("/etc", "place of the system")]
    [InlineData("/var", "place of the system")]
    [InlineData("/srv/../etc", "..")]
    [InlineData("srv/photos", "absolute")]
    [InlineData("/srv/a,b", "comma")]
    public async Task A_folder_of_the_system_or_a_crooked_path_is_refused_before_anything_is_made(string path, string reason)
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        site.Hosts.Fails = cmd => cmd.Contains("volume inspect", StringComparison.Ordinal);
        var api = site.Api(MatDockFactory.EngineKey);

        var body = await ReadAsync(await api.PostAsync("/api/v1/volumes", Json(new { name = "photos", kind = "folder", folderPath = path })), HttpStatusCode.BadRequest);
        Assert.Contains(reason, body.GetProperty("error").GetString());
        Assert.DoesNotContain(Commands(site), c => c.Contains(" volume create ", StringComparison.Ordinal));

        var test = await ReadAsync(await api.PostAsync("/api/v1/volumes/test", Json(new { kind = "folder", folderPath = path })));
        Assert.False(test.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain(Commands(site), c => c.Contains(" volume create ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_read_only_folder_is_refused_with_a_reason()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        var api = site.Api(MatDockFactory.EngineKey);

        var body = await ReadAsync(await api.PostAsync("/api/v1/volumes", Json(new { name = "photos", kind = "folder", folderPath = "/srv/photos", readOnly = true })),
            HttpStatusCode.BadRequest);
        Assert.Contains("read-only", body.GetProperty("error").GetString());
        Assert.DoesNotContain(Commands(site), c => c.Contains(" volume create ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_is_tested_in_a_throwaway_volume()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        site.Hosts.Respond = cmd => cmd.Contains("WRITABLE", StringComparison.Ordinal) ? "WRITABLE 1" : null;
        var api = site.Api(MatDockFactory.EngineKey);

        var test = await ReadAsync(await api.PostAsync("/api/v1/volumes/test", Json(new { kind = "folder", folderPath = "/srv/photos" })));
        Assert.True(test.GetProperty("ok").GetBoolean(), test.ToString());
        Assert.Equal("Mounted: 1 entry at the top, writable.", test.GetProperty("message").GetString());

        var commands = Commands(site);
        var create = Assert.Single(commands, c => c.Contains(" volume create ", StringComparison.Ordinal));
        Assert.Contains("--opt device='/srv/photos' --label 'matdock.test=true' 'matdock-test-", create);
        Assert.Contains(commands, c => c.Contains(" volume rm 'matdock-test-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_folder_of_a_volume_no_container_uses_is_changed()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        site.Hosts.Respond = cmd => cmd.Contains("volume ls -q", StringComparison.Ordinal) ? FolderVolume
            : cmd.Contains("WRITABLE", StringComparison.Ordinal) ? "WRITABLE 0"
            : null;
        var created = false;
        site.Hosts.Fails = cmd =>
        {
            created |= cmd.Contains(" volume create ", StringComparison.Ordinal);
            return cmd.Contains("volume inspect 'photos'", StringComparison.Ordinal) && !created;
        };
        var api = site.Api(MatDockFactory.EngineKey);

        // Another mark may not change it, and the kind stays.
        await ReadAsync(await api.PutAsync("/api/v1/volumes/photos", Json(new { folderPath = "/srv/photos2" })), HttpStatusCode.Conflict);
        await ReadAsync(await api.PutAsync("/api/v1/volumes/photos", Json(new { managedBy = "matos", kind = "nfs", nfsServer = "nas", nfsPath = "/x" })), HttpStatusCode.BadRequest);

        await ReadAsync(await api.PutAsync("/api/v1/volumes/photos", Json(new { managedBy = "matos", folderPath = "/srv/photos2", description = "Photos" })));
        var commands = Commands(site);
        var rm = commands.FindIndex(c => c.Contains(" volume rm 'photos'", StringComparison.Ordinal));
        var create = commands.FindIndex(c => c.Contains(" volume create ", StringComparison.Ordinal));
        Assert.True(rm >= 0 && create > rm, "Removed, then made again with the same name.");
        Assert.Contains("--opt device='/srv/photos2'", commands[create]);
    }

    [Fact]
    public async Task The_free_space_of_a_volume_is_read_with_df()
    {
        using var site = new MatDockFactory();
        site.AddLocalEnvironment();
        site.Hosts.Respond = cmd => cmd.Contains("df -kP", StringComparison.Ordinal)
            ? "Filesystem           1024-blocks    Used Available Capacity Mounted on\n/dev/sdb1            1000000    250000    750000  25% /data\n"
            : null;
        site.Hosts.Fails = cmd => cmd.Contains("volume inspect 'missing'", StringComparison.Ordinal) || cmd.Contains("'broken':/data:ro", StringComparison.Ordinal);
        var api = site.Api(MatDockFactory.EngineKey);

        var space = await ReadAsync(await api.GetAsync("/api/v1/volumes/photos/space"));
        Assert.Equal(1000000L * 1024, space.GetProperty("totalBytes").GetInt64());
        Assert.Equal(250000L * 1024, space.GetProperty("usedBytes").GetInt64());
        Assert.Equal(750000L * 1024, space.GetProperty("freeBytes").GetInt64());
        Assert.Contains(Commands(site), c => c.EndsWith("-v 'photos':/data:ro 'busybox' df -kP /data", StringComparison.Ordinal));

        // A missing volume is not made by the helper: 404 before it runs.
        await ReadAsync(await api.GetAsync("/api/v1/volumes/missing/space"), HttpStatusCode.NotFound);
        Assert.DoesNotContain(Commands(site), c => c.Contains("'missing':/data", StringComparison.Ordinal));

        await ReadAsync(await api.GetAsync("/api/v1/volumes/broken/space"), HttpStatusCode.BadGateway);
        await ReadAsync(await api.GetAsync("/api/v1/volumes/no%20good/space"), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_api_version_is_13_or_later()
    {
        using var site = new MatDockFactory();
        var status = await ReadAsync(await site.Api(MatDockFactory.EngineKey).GetAsync("/api/v1/status"));
        Assert.True(status.GetProperty("apiVersion").GetInt32() >= 13, "Folder volumes came with apiVersion 13.");
    }
}
