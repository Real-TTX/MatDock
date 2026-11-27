using MatDock.Core.Volumes;

namespace MatDock.Tests;

/// <summary>The network volumes of the API: SMB and NFS options built and read back, the password never shown, the inventory parsed.</summary>
public class VolumeSharesTests
{
    private static Dictionary<string, string> Options(VolumeShareInput input, string? stored = null)
    {
        var (driver, options, error) = VolumeShares.Build(input, stored);
        Assert.Null(error);
        Assert.Equal("local", driver);
        return options.ToDictionary(o => o.Key, o => o.Value);
    }

    [Fact]
    public void An_smb_share_mounts_with_its_address_user_and_version()
    {
        var o = Options(new VolumeShareInput { Kind = "smb", SmbHost = "nas.local", SmbShare = "photos", SmbPath = "/family/2026/", SmbUsername = "anna", SmbPassword = "s3cret!", SmbDomain = "HOME" });
        Assert.Equal("cifs", o["type"]);
        Assert.Equal("//nas.local/photos/family/2026", o["device"]);
        Assert.Equal("addr=nas.local,username=anna,password=s3cret!,domain=HOME,vers=3.0,file_mode=0777,dir_mode=0777", o["o"]);
    }

    [Fact]
    public void A_share_without_a_user_is_a_guest_and_read_only_adds_ro()
    {
        var o = Options(new VolumeShareInput { Kind = "smb", SmbHost = "10.0.0.5", SmbShare = "public", ReadOnly = true, Options = "uid=1000,file_mode=0644" });
        Assert.Equal("addr=10.0.0.5,guest,vers=3.0,dir_mode=0777,ro,uid=1000,file_mode=0644", o["o"]);
    }

    [Fact]
    public void A_blank_password_takes_the_stored_one()
    {
        var o = Options(new VolumeShareInput { Kind = "smb", SmbHost = "nas", SmbShare = "s", SmbUsername = "u" }, stored: "kept");
        Assert.Contains("password=kept", o["o"]);
    }

    [Theory]
    [InlineData("nas;reboot", "s", "u", "p", null)]
    [InlineData("nas", "a/b", "u", "p", null)]
    [InlineData("nas", "s", "u,x", "p", null)]
    [InlineData("nas", "s", "u", "p,ass", null)]
    [InlineData("nas", "s", "u", "p", "password=x")]
    [InlineData("nas", "s", "u", "p", "username=root")]
    [InlineData("nas", "s", "u", "p", "a b")]
    public void Unsafe_settings_are_refused(string host, string share, string user, string password, string? options)
    {
        var (_, _, error) = VolumeShares.Build(new VolumeShareInput { Kind = "smb", SmbHost = host, SmbShare = share, SmbUsername = user, SmbPassword = password, Options = options });
        Assert.NotNull(error);
    }

    [Fact]
    public void An_nfs_export_mounts_with_its_server_and_version()
    {
        var o = Options(new VolumeShareInput { Kind = "nfs", NfsServer = "192.168.1.9", NfsPath = "/srv/media", NfsVersion = "4.1" });
        Assert.Equal("nfs", o["type"]);
        Assert.Equal(":/srv/media", o["device"]);
        Assert.Equal("addr=192.168.1.9,nfsvers=4.1", o["o"]);
        Assert.NotNull(VolumeShares.Build(new VolumeShareInput { Kind = "nfs", NfsServer = "x", NfsPath = "../etc" }).Error);
    }

    [Fact]
    public void A_local_volume_has_no_options_and_an_unknown_kind_is_refused()
    {
        var (driver, options, error) = VolumeShares.Build(new VolumeShareInput { Kind = "local" });
        Assert.Null(driver);
        Assert.Empty(options);
        Assert.Null(error);
        Assert.NotNull(VolumeShares.Build(new VolumeShareInput { Kind = "s3" }).Error);
    }

    [Fact]
    public void A_share_is_read_back_without_its_password()
    {
        var options = Options(new VolumeShareInput { Kind = "smb", SmbHost = "nas", SmbShare = "photos", SmbPath = "a", SmbUsername = "anna", SmbPassword = "pw", SmbVersion = "2.1", Options = "uid=33" });
        var s = VolumeShares.Read("local", options);
        Assert.Equal(VolumeKind.Smb, s.Kind);
        Assert.Equal(("nas", "photos", "a", "anna", "2.1"), (s.Host, s.Share, s.Path, s.Username, s.Version));
        Assert.True(s.HasPassword);
        Assert.Equal("uid=33", s.Options);
        Assert.Equal("pw", VolumeShares.StoredPassword(options));

        var shown = VolumeShares.Redact(options);
        Assert.DoesNotContain("pw", shown["o"]);
        Assert.Contains("password=***", shown["o"]);
    }

    [Fact]
    public void Kinds_are_told_apart()
    {
        Assert.Equal(VolumeKind.Local, VolumeShares.Read("local", new Dictionary<string, string>()).Kind);
        Assert.Equal(VolumeKind.Nfs, VolumeShares.Read("local", new Dictionary<string, string> { ["type"] = "nfs4", ["o"] = "addr=x", ["device"] = ":/a" }).Kind);
        Assert.Equal(VolumeKind.Other, VolumeShares.Read("rclone", new Dictionary<string, string>()).Kind);
        Assert.Equal(VolumeKind.Other, VolumeShares.Read("local", new Dictionary<string, string> { ["type"] = "tmpfs" }).Kind);
    }

    [Theory]
    [InlineData("0B", 0L)]
    [InlineData("42.43kB", 42430L)]
    [InlineData("49.89MB", 49890000L)]
    [InlineData("1.2GB", 1200000000L)]
    [InlineData("N/A", null)]
    [InlineData("", null)]
    public void Docker_sizes_are_read_in_bytes(string text, long? bytes)
        => Assert.Equal(bytes, VolumeShares.ParseSize(text));

    [Fact]
    public void The_containers_of_a_volume_come_from_their_mounts()
    {
        var users = VolumeShares.ParseMounts("matos-photo-web\tphotos,matos-photo_data,/var/run/docker.sock\nother\tphotos\n\nbroken line\n");
        Assert.Equal(["matos-photo-web", "other"], users["photos"]);
        Assert.Equal(["matos-photo-web"], users["matos-photo_data"]);
        Assert.False(users.ContainsKey("/var/run/docker.sock"));
    }

    [Fact]
    public void The_inspect_answer_is_read_with_labels_and_options()
    {
        const string json = """
            [{"CreatedAt":"2026-11-27T10:00:00Z","Driver":"local","Labels":{"matdock.managedBy":"matos","matdock.description":"Photos"},"Mountpoint":"/var/lib/docker/volumes/photos/_data","Name":"photos","Options":{"device":"//nas/p","o":"addr=nas,username=a,password=b","type":"cifs"},"Scope":"local"},
             {"Driver":"local","Labels":null,"Name":"plain","Options":null}]
            """;
        var volumes = VolumeInventory.ParseInspect(json);
        Assert.Equal(2, volumes.Count);
        Assert.Equal("matos", volumes[0].ManagedBy);
        Assert.Equal("Photos", volumes[0].Description);
        Assert.Equal(VolumeKind.Smb, volumes[0].Settings.Kind);
        Assert.Equal(VolumeKind.Local, volumes[1].Settings.Kind);
        Assert.Empty(VolumeInventory.ParseInspect("not json"));

        var sizes = VolumeInventory.ParseSizes("""[{"Name":"plain","Size":"1.5kB"},{"Name":"photos","Size":"N/A"}]""");
        Assert.Equal(1500L, sizes["plain"]);
        Assert.Null(sizes["photos"]);
    }

    [Fact]
    public void Labels_go_into_the_create_command_quoted()
    {
        var cmd = VolumeCommands.CreateWithOptions("photos", "local", [("type", "cifs"), ("o", "addr=nas,password=a'b")], [("matdock.managedBy", "matos"), ("matdock.description", "Anna's photos")]);
        Assert.Contains("--opt o='addr=nas,password=a'\\''b'", cmd);
        Assert.Contains("--label 'matdock.description=Anna'\\''s photos'", cmd);
        Assert.Throws<ArgumentException>(() => VolumeCommands.CreateWithOptions("v", null, [], [("bad key;", "x")]));
    }
}

/// <summary>The files of a volume never lead out of it: every command of a volume checks where its path really goes.</summary>
public class VolumeFileGuardTests
{
    [Fact]
    public void Reading_checks_the_path_itself_and_writing_the_folder_above()
    {
        var list = VolumeFileCommands.List("docker", "busybox", "photos", "a");
        Assert.Contains("readlink -f", list);
        Assert.Contains("in_root \"$1\" || { echo OUTSIDE", list);
        Assert.Contains("in_root \"$1\"", VolumeFileCommands.Read("docker", "busybox", "photos", "a.txt"));
        Assert.Contains("in_root \"$1\"", VolumeFileCommands.ReadAll("docker", "busybox", FileTarget.ForVolume("photos"), "a.txt"));
        foreach (var write in new[]
                 {
                     VolumeFileCommands.Write("docker", "busybox", "photos", "a.txt"),
                     VolumeFileCommands.MakeDir("docker", "busybox", "photos", "new"),
                     VolumeFileCommands.Delete("docker", "busybox", "photos", "a.txt"),
                     VolumeFileCommands.Move("docker", "busybox", "photos", "a.txt", "b.txt"),
                 })
        {
            Assert.Contains("above \"$1\" || { echo OUTSIDE", write);
        }
    }

    [Fact]
    public void A_move_in_a_volume_never_overwrites()
    {
        var move = VolumeFileCommands.Move("docker", "busybox", "v", "a", "b");
        Assert.Contains("echo EXISTS", move);
        Assert.EndsWith(" sh '/data/a' '/data/b'", move);
    }

    [Fact]
    public void A_container_needs_no_guard()
    {
        var web = FileTarget.ForContainer("web-1");
        Assert.DoesNotContain("readlink", VolumeFileCommands.List("docker", "busybox", web, "etc"));
        Assert.DoesNotContain("readlink", VolumeFileCommands.Delete("docker", "busybox", web, "tmp/x"));
    }

    [Fact]
    public void Stat_says_nothing_is_there_before_it_guards()
    {
        var stat = VolumeFileCommands.Stat("docker", "busybox", "v", "x");
        Assert.True(stat.IndexOf("exit 2", StringComparison.Ordinal) < stat.IndexOf("readlink", StringComparison.Ordinal));
        Assert.Contains("-v 'v':/data:ro", stat);
    }

    [Fact]
    public void A_mount_test_lists_and_writes_in_a_helper()
    {
        var test = VolumeCommands.TestMount("photos", "busybox");
        Assert.Contains("run --rm --log-driver none -v 'photos':/data 'busybox'", test);
        Assert.Contains("WRITABLE", test);
        Assert.Throws<ArgumentException>(() => VolumeCommands.TestMount("../x", "busybox"));
    }
}
