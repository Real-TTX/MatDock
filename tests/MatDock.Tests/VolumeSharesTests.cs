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

    // ---------------------------------------------------------------- a folder of the host (apiVersion 13)

    [Fact]
    public void A_folder_is_bound_by_the_local_driver()
    {
        var o = Options(new VolumeShareInput { Kind = "folder", FolderPath = " /srv/photos " });
        Assert.Equal(new Dictionary<string, string> { ["type"] = "none", ["o"] = "bind", ["device"] = "/srv/photos" }, o);

        var cmd = VolumeCommands.CreateWithOptions("photos", "local", [("type", "none"), ("o", "bind"), ("device", "/srv/my photos")], [("matdock.managedBy", "matos")]);
        Assert.Contains("--driver local --opt type='none' --opt o='bind' --opt device='/srv/my photos' --label 'matdock.managedBy=matos' 'photos'", cmd);
    }

    [Theory]
    [InlineData("/srv/photos")]
    [InlineData("/mnt/disk1/media")]
    [InlineData("/home/anna/Pictures")]
    [InlineData("/tmp/matdock-test")]
    [InlineData("/var/data")]
    [InlineData("/data/photos")]
    [InlineData("/srv/my photos/2026")]
    [InlineData("/run/desktop/mnt/host/c/Users/anna/photos")]
    public void Folders_of_ones_own_are_taken(string path)
    {
        var (checkedPath, error) = VolumeShares.CheckFolder(path);
        Assert.Null(error);
        Assert.Equal(path, checkedPath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("srv/photos")]
    [InlineData("./photos")]
    [InlineData("C:\\photos")]
    [InlineData("/")]
    [InlineData("/srv/photos/")]
    [InlineData("/srv//photos")]
    [InlineData("/srv/../etc")]
    [InlineData("/srv/./photos")]
    [InlineData("/srv/photos/..")]
    [InlineData("/srv/a,b")]
    [InlineData("/srv/a'b")]
    [InlineData("/srv/a\"b")]
    [InlineData("/srv/a`b")]
    [InlineData("/srv/a\nb")]
    [InlineData("/srv/a\tb")]
    [InlineData("/srv/a\0b")]
    public void A_folder_that_is_not_absolute_and_plain_is_refused(string? path)
        => Assert.NotNull(VolumeShares.CheckFolder(path).Error);

    [Fact]
    public void A_folder_path_has_a_sane_length()
    {
        Assert.Null(VolumeShares.CheckFolder("/srv/" + new string('a', VolumeShares.MaxFolderPathLength - 5)).Error);
        Assert.NotNull(VolumeShares.CheckFolder("/srv/" + new string('a', VolumeShares.MaxFolderPathLength)).Error);
    }

    [Theory]
    [InlineData("/bin")]
    [InlineData("/boot/efi")]
    [InlineData("/dev")]
    [InlineData("/dev/sda1")]
    [InlineData("/etc")]
    [InlineData("/etc/ssh")]
    [InlineData("/lib")]
    [InlineData("/lib64")]
    [InlineData("/lib/modules")]
    [InlineData("/libx32")]
    [InlineData("/proc")]
    [InlineData("/root")]
    [InlineData("/root/.ssh")]
    [InlineData("/run")]
    [InlineData("/run/docker.sock")]
    [InlineData("/run/desktop/mnt/host/c")]
    [InlineData("/run/desktop/mnt/host")]
    [InlineData("/sbin")]
    [InlineData("/sys/fs")]
    [InlineData("/usr")]
    [InlineData("/usr/local/bin")]
    [InlineData("/var/lib/docker")]
    [InlineData("/var/lib/docker/volumes/x/_data")]
    [InlineData("/var/lib/containerd")]
    [InlineData("/var/run")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("/var")]
    [InlineData("/var/lib")]
    public void Places_of_the_system_and_the_folders_that_hold_them_are_refused(string path)
    {
        var error = VolumeShares.CheckFolder(path).Error;
        Assert.NotNull(error);
        Assert.Contains("place of the system", error);
    }

    [Fact]
    public void MatDocks_own_data_is_refused_and_so_is_what_holds_it()
    {
        string[] own = ["/srv/matdock/"];
        Assert.Contains("MatDock's own data", VolumeShares.CheckFolder("/srv/matdock", own).Error);
        Assert.Contains("MatDock's own data", VolumeShares.CheckFolder("/srv/matdock/keys", own).Error);
        Assert.Contains("MatDock's own data", VolumeShares.CheckFolder("/srv", own).Error);
        Assert.Null(VolumeShares.CheckFolder("/srv/matdock2", own).Error);
        Assert.Null(VolumeShares.CheckFolder("/srv/photos", own).Error);

        // Build passes them on.
        Assert.NotNull(VolumeShares.Build(new VolumeShareInput { Kind = "folder", FolderPath = "/srv/matdock/db" }, refusedFolders: own).Error);
    }

    [Fact]
    public void A_folder_is_not_made_read_only_and_takes_no_options()
    {
        Assert.Contains("read-only", VolumeShares.Build(new VolumeShareInput { Kind = "folder", FolderPath = "/srv/photos", ReadOnly = true }).Error);
        Assert.NotNull(VolumeShares.Build(new VolumeShareInput { Kind = "folder", FolderPath = "/srv/photos", Options = "uid=1000" }).Error);
        Assert.NotNull(VolumeShares.Build(new VolumeShareInput { Kind = "folder" }).Error);
        Assert.Equal(VolumeKind.Folder, VolumeShares.KindOf(" Folder "));
        Assert.Equal("folder", VolumeShares.Name(VolumeKind.Folder));
    }

    [Fact]
    public void A_folder_is_read_back_also_when_made_by_hand()
    {
        var made = Options(new VolumeShareInput { Kind = "folder", FolderPath = "/srv/photos" });
        var s = VolumeShares.Read("local", made);
        Assert.Equal((VolumeKind.Folder, "/srv/photos", false, (string?)null), (s.Kind, s.Path, s.ReadOnly, s.Options));
        Assert.False(s.HasPassword);

        // docker volume create -o type=none -o o=bind,ro -o device=/mnt/media (or rbind) made elsewhere.
        var byHand = VolumeShares.Read(null, new Dictionary<string, string> { ["type"] = "none", ["o"] = "rbind,ro", ["device"] = "/mnt/media" });
        Assert.Equal((VolumeKind.Folder, "/mnt/media", true), (byHand.Kind, byHand.Path, byHand.ReadOnly));

        // type=none without bind, or without a device, is something else.
        Assert.Equal(VolumeKind.Other, VolumeShares.Read("local", new Dictionary<string, string> { ["type"] = "none", ["device"] = "/x" }).Kind);
        Assert.Equal(VolumeKind.Other, VolumeShares.Read("local", new Dictionary<string, string> { ["type"] = "none", ["o"] = "bind" }).Kind);
        Assert.Equal(VolumeKind.Other, VolumeShares.Read("other-driver", made).Kind);
    }

    [Fact]
    public void A_folder_that_cannot_be_mounted_is_said_plainly()
    {
        var message = VolumeShares.FolderUnusable("/srv/photos",
            "docker: Error response from daemon: error while mounting volume '/var/lib/docker/volumes/x/_data': failed to mount local volume: mount /srv/photos:/var/lib/docker/volumes/x/_data, flags: 0x1000: no such file or directory.");
        Assert.StartsWith("The folder /srv/photos does not exist on this machine or cannot be used: error while mounting volume", message);
        Assert.EndsWith("no such file or directory.", message);
    }

    [Fact]
    public void The_free_space_is_read_from_df()
    {
        const string local = "Filesystem           1024-blocks    Used Available Capacity Mounted on\noverlay              1055762868 22041732 979997720   2% /data\n";
        Assert.Equal((1055762868L * 1024, 22041732L * 1024, 979997720L * 1024), VolumeShares.ParseDiskFree(local));

        // The name of a share may hold spaces: the numbers are read from the end.
        const string share = "Filesystem 1024-blocks Used Available Capacity Mounted on\r\n//nas/my photos 2000 500 1500 25% /data\r\n";
        Assert.Equal((2000L * 1024, 500L * 1024, 1500L * 1024), VolumeShares.ParseDiskFree(share));

        Assert.Null(VolumeShares.ParseDiskFree(""));
        Assert.Null(VolumeShares.ParseDiskFree("Filesystem 1024-blocks Used Available Capacity Mounted on\n"));
        Assert.Null(VolumeShares.ParseDiskFree("df: /data: No such file or directory"));
    }

    [Fact]
    public void The_free_space_and_the_own_data_mount_are_asked_in_safe_commands()
    {
        Assert.EndsWith("run --rm --label matdock.helper=1 --log-driver none -v 'photos':/data:ro 'busybox' df -kP /data", VolumeCommands.DiskFree("photos", "busybox"));
        Assert.Throws<ArgumentException>(() => VolumeCommands.DiskFree("../x", "busybox"));

        // Named helpers, so one that ran out of time is removed before its volume.
        Assert.Contains("run --rm --label matdock.helper=1 --log-driver none --name 'matdock-space-", VolumeCommands.DiskFree("photos", "busybox", "docker", VolumeCommands.HelperName("space")));
        Assert.Contains("run --rm --label matdock.helper=1 --log-driver none --name 'matdock-test-", VolumeCommands.TestMount("photos", "busybox", "docker", VolumeCommands.HelperName("test")));

        var id = new string('a', 64);
        Assert.EndsWith("docker inspect --type container --format '{{range .Mounts}}{{if eq .Destination \"/data\"}}{{.Type}} {{.Source}}{{end}}{{end}}' " + id,
            VolumeCommands.MountSource(id, "/data"));
        Assert.Throws<ArgumentException>(() => VolumeCommands.MountSource("x; rm -rf /", "/data"));
        Assert.Throws<ArgumentException>(() => VolumeCommands.MountSource(id, "/data' ; x"));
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
    public void A_move_or_a_copy_never_overwrites()
    {
        var web = FileTarget.ForContainer("web-1");
        foreach (var (command, places) in new[]
                 {
                     (VolumeFileCommands.Move("docker", "busybox", "v", "a", "b"), " sh '/data/a' '/data/b'"),
                     (VolumeFileCommands.Copy("docker", "busybox", FileTarget.ForVolume("v"), "a", "b"), " sh '/data/a' '/data/b'"),
                     (VolumeFileCommands.Move("docker", "busybox", web, "a", "b"), " sh '/a' '/b'"),
                     (VolumeFileCommands.Copy("docker", "busybox", web, "a", "b"), " sh '/a' '/b'"),
                 })
        {
            // The target is looked at before anything is written.
            Assert.InRange(command.IndexOf("echo EXISTS", StringComparison.Ordinal), 1, Math.Max(command.IndexOf("mv -- ", StringComparison.Ordinal), command.IndexOf("cp -a -- ", StringComparison.Ordinal)));
            Assert.EndsWith(places, command);
        }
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
        Assert.Contains("run --rm --label matdock.helper=1 --log-driver none -v 'photos':/data 'busybox'", test);
        Assert.Contains("WRITABLE", test);
        Assert.Throws<ArgumentException>(() => VolumeCommands.TestMount("../x", "busybox"));
    }
}
