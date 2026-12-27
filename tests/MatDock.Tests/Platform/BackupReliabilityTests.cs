using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MatDock.Core.Backups;
using MatDock.Core.Containers;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// What a backup and a restore promise: an app is held still once and as a whole, an archive is checked before anything changes, a restore that does not work
/// goes back, and what a stopped MatDock left open is settled by the next one.
/// </summary>
public sealed class BackupReliabilityTests : IDisposable
{
    private const string Web = "aaaaaaaaaaaa";
    private const string Database = "bbbbbbbbbbbb";
    private static readonly string Archive = "the data" + new string('\0', 512 - 8 + 1024);

    private readonly MatDockFactory _app = new();
    private readonly long _envId;
    private readonly IServiceScope _scope;
    private readonly DockerEnvironment _env;
    private Func<string, string?>? _more;

    public BackupReliabilityTests()
    {
        _envId = _app.AddLocalEnvironment("box");
        _app.Hosts.StreamResults = true;
        _app.Hosts.Containers.Add(Line(Database, "shop-db-1", "db"));
        _app.Hosts.Containers.Add(Line(Web, "shop-web-1", "web"));
        _app.Hosts.Respond = c => _more?.Invoke(c)
            ?? (c.Contains("depends_on", StringComparison.Ordinal) ? $"{Database}00|shop/db|\n{Web}00|shop/web|db:service_healthy:true\n"
                : c.Contains(".Mounts", StringComparison.Ordinal) ? Mount(c.Contains(Web, StringComparison.Ordinal) ? "shop_files" : "shop_db")
                : c.Contains(" ps ", StringComparison.Ordinal) ? string.Join("\n", _app.Hosts.Containers)
                : c.Contains(" -cf - ", StringComparison.Ordinal) ? Archive
                : null);
        _scope = _app.Services.CreateScope();
        _env = _scope.ServiceProvider.GetRequiredService<EnvironmentService>().GetAsync(_envId).GetAwaiter().GetResult()!;
    }

    private BundleBackupService Bundles => _scope.ServiceProvider.GetRequiredService<BundleBackupService>();

    private MatDockDbContext Db => _scope.ServiceProvider.GetRequiredService<MatDockDbContext>();

    private List<string> Ran => _app.Hosts.Commands;

    public void Dispose()
    {
        _scope.Dispose();
        _app.Dispose();
    }

    private static string Line(string id, string name, string service) => JsonSerializer.Serialize(new
    {
        ID = id, Names = name, Image = "shop:1", State = "running", Status = "Up 1 hour",
        Labels = $"com.docker.compose.project=shop,com.docker.compose.service={service}",
    });

    private static string Mount(string volume) => $$"""[{"Type":"volume","Name":"{{volume}}","Destination":"/data","RW":true}]""";

    private int At(string part) => Ran.FindIndex(c => c.Contains(part, StringComparison.Ordinal));

    private int Count(string part) => Ran.Count(c => c.Contains(part, StringComparison.Ordinal));

    private string FileOf(VolumeBackup backup) => Directory.GetFiles(Path.Combine(_app.Services.GetRequiredService<Core.Configuration.AppPaths>().BackupsPath), backup.FileName).Single();

    private async Task<long> BackUpAsync()
    {
        var result = await Bundles.CreateBundleAsync(_env, "shop", null, stopContainers: true);
        Assert.True(result.Ok, result.Message);
        return result.BackupId!.Value;
    }

    [Fact]
    public async Task The_whole_app_is_stopped_once_the_web_before_its_database_and_started_the_other_way_round()
    {
        var id = await BackUpAsync();

        Assert.Equal(1, Count($"stop '{Web}'") + Count($"stop {Web}"));
        Assert.Equal(1, Count($"stop '{Database}'") + Count($"stop {Database}"));
        var order = Ran.Where(c => c.Contains(" stop ", StringComparison.Ordinal) || c.Contains(" start ", StringComparison.Ordinal) || c.Contains(" -cf - ", StringComparison.Ordinal))
            .Select(c => c.Contains(" -cf - ", StringComparison.Ordinal) ? "tar" : (c.Contains(" stop ", StringComparison.Ordinal) ? "stop " : "start ") + (c.Contains(Web, StringComparison.Ordinal) ? "web" : "db")).ToList();
        Assert.Equal(["stop web", "stop db", "tar", "tar", "start db", "start web"], order);

        var backup = (await Bundles.GetBundleAsync(id))!;
        Assert.True(backup.Consistent);
        Assert.Equal(2, backup.VolumeCount);
        Assert.Empty(await Db.BackupSteps.ToListAsync());

        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Archive)));
        Assert.All(await Db.VolumeBackups.ToListAsync(), v => Assert.Equal(expected, v.Sha256));
    }

    [Fact]
    public async Task A_container_that_does_not_stop_is_started_again_too_and_the_backup_does_not_claim_one_moment()
    {
        _app.Hosts.Fails = c => c.Contains(" stop ", StringComparison.Ordinal) && c.Contains(Database, StringComparison.Ordinal);
        var id = await BackUpAsync();

        var backup = (await Bundles.GetBundleAsync(id))!;
        Assert.False(backup.Consistent);
        Assert.Contains("could not be stopped", backup.Message);
        Assert.Contains(Ran, c => c.Contains(" start ", StringComparison.Ordinal) && c.Contains(Database, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_target_that_does_not_answer_is_said_and_stops_nothing()
    {
        var target = new BackupTarget { Name = "NAS", Type = BackupTargetType.Ftp, FtpHost = "127.0.0.1", FtpPort = 9 };
        Db.BackupTargets.Add(target);
        await Db.SaveChangesAsync();

        var result = await Bundles.CreateBundleAsync(_env, "shop", target, stopContainers: true);

        Assert.False(result.Ok);
        Assert.Contains("'NAS' cannot be reached", result.Message);
        Assert.Contains("Nothing was backed up", result.Message);
        Assert.Equal(-1, At(" stop "));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_damaged_archive_is_found_before_the_app_is_stopped_or_data_changed(bool cut)
    {
        var id = await BackUpAsync();
        var file = FileOf(await Db.VolumeBackups.OrderBy(v => v.Id).LastAsync());
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[3] ^= 1;
        await File.WriteAllBytesAsync(file, cut ? bytes[..700] : bytes);
        Ran.Clear();

        var (ok, message, _) = await Bundles.RestoreAsync(id, _env, backupCurrentFirst: false);

        Assert.False(ok);
        Assert.Contains("is damaged", message);
        Assert.Contains("Nothing was changed.", message);
        Assert.Equal(-1, At(" stop "));
        Assert.Equal(-1, At("rm -rf /to/"));
        Assert.Equal(-1, At("mkdir \"$O.part\""));
        Assert.Equal(2, Count("mv \"$O\" \"$O.part\"; fi;")); // both unpacked copies are taken away again
        Assert.Empty(await Db.BackupSteps.ToListAsync());
    }

    /// <summary>The file of a backup of the stack with these volumes in its compose file.</summary>
    private async Task<string> BackUpWithAsync(string volumes, string web = "")
    {
        Db.Stacks.Add(new Stack { Name = "shop", EnvironmentId = _envId, ComposeYaml = $"services:\n  web:\n    image: shop:1\n{web}volumes:\n{volumes}" });
        await Db.SaveChangesAsync();
        var file = (await Bundles.GetBundleAsync(await BackUpAsync()))!.ManifestFileName;
        Ran.Clear();
        return file;
    }

    [Fact]
    public async Task A_copy_under_another_name_gets_volumes_of_its_own()
    {
        var file = await BackUpWithAsync("  db:\n  files:\n");

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: true, volumesOnly: true);

        Assert.True(ok, message);
        Assert.Contains(Ran, c => c.Contains("shop2_db", StringComparison.Ordinal));
        Assert.Contains(Ran, c => c.Contains("shop2_files", StringComparison.Ordinal));
        Assert.DoesNotContain(Ran, c => c.Contains("shop_db", StringComparison.Ordinal) || c.Contains("shop_files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_copy_never_replaces_a_volume_it_shares_with_the_original()
    {
        _more = c => c.Contains(".Mounts", StringComparison.Ordinal) && c.Contains(Web, StringComparison.Ordinal) ? Mount("photos") : null;
        var file = await BackUpWithAsync("  db:\n  photos: {external: true}\n");

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: true);

        Assert.False(ok);
        Assert.Contains("'photos'", message);
        Assert.Contains("Nothing was changed.", message);
        Assert.Empty(Ran);
    }

    [Theory]
    [InlineData("  db: {name: shop_db}\n  files:\n", "'db'")]
    [InlineData("  db:\n  files: {external: true, name: shop_files}\n", "'files'")]
    [InlineData("  db:\n  files:\n  cache: {name: shared_cache}\n", "'cache'")] // not in the backup, but mounted by the copy too
    [InlineData("  db: {driver_opts: {type: cifs, device: //nas/shop}}\n  files:\n", "'db'")]
    [InlineData("  db:\n", "'shop_files'")] // nothing in the file says where the copy would look for it
    public async Task A_copy_that_would_share_a_volume_with_the_original_is_refused(string volumes, string named)
    {
        var file = await BackUpWithAsync(volumes);

        foreach (var overwrite in new[] { true, false })
        {
            var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: overwrite);

            Assert.False(ok);
            Assert.Contains(named, message);
            Assert.EndsWith("Nothing was changed.", message);
        }

        Assert.Empty(Ran);
    }

    [Theory]
    [InlineData("/srv/app:/data", false)]
    [InlineData("/srv/app:/data:ro", true)]
    [InlineData("./app:/data", true)]
    public async Task A_copy_that_would_write_to_a_folder_of_the_original_is_refused(string mount, bool possible)
    {
        var file = await BackUpWithAsync("  db:\n  files:\n", $"    volumes: [\"{mount}\"]\n");

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: true, volumesOnly: true);

        Assert.True(ok == possible, message);
        if (!possible)
        {
            Assert.Equal("A copy would write to the same place on the host, '/srv/app'. Restore the backup as 'shop'. Nothing was changed.", message);
            Assert.Empty(Ran);
        }
    }

    [Fact]
    public async Task A_volume_without_a_name_does_not_stop_a_copy_and_is_said()
    {
        var nameless = new string('a', 64);
        _more = c => c.Contains(".Mounts", StringComparison.Ordinal) && c.Contains(Web, StringComparison.Ordinal) ? Mount(nameless) : null;
        var file = await BackUpWithAsync("  db:\n");

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: true);

        Assert.True(ok, message);
        Assert.StartsWith("Restored 1 volume(s);", message);
        Assert.EndsWith("Not restored: 1 volume(s) without a name.", message);
        Assert.DoesNotContain(Ran, c => c.Contains(nameless, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_copy_whose_container_name_is_taken_is_refused_before_anything_changes()
    {
        var file = await BackUpWithAsync("  db:\n  files:\n", "    container_name: shop-web-1\n");

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: false);

        Assert.False(ok);
        Assert.Equal("The compose file names a container 'shop-web-1', and box has one already. Restore the backup as 'shop'. Nothing was changed.", message);
        Assert.DoesNotContain(Ran, c => !c.Contains(" ps ", StringComparison.Ordinal)); // it only looked
        Assert.Single(await Db.Stacks.ToListAsync());
    }

    [Fact]
    public async Task A_deploy_that_fails_after_a_restore_says_why()
    {
        var file = await BackUpWithAsync("  db:\n  files:\n");
        _more = c => c.Contains(" up -d", StringComparison.Ordinal) ? " Network shop2_default  Creating\nError response from daemon: port is already allocated" : null;
        _app.Hosts.PartlyFails = c => c.Contains(" up -d", StringComparison.Ordinal) ? "exit status 1" : null;

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: true);

        Assert.False(ok);
        Assert.Equal("Restored 2 volume(s); deploy failed: Error response from daemon: port is already allocated.", message);
    }

    [Fact]
    public async Task A_copy_does_not_take_the_name_of_an_app_that_is_there()
    {
        var file = await BackUpWithAsync("  db:\n  files:\n");
        _app.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = "cccccccccccc", Names = "shop2-db-1", Image = "x", State = "exited", Status = "Exited (0) 1 hour ago", Labels = "com.docker.compose.project=shop2" }));

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, "shop2", overwriteVolumes: true);

        Assert.False(ok);
        Assert.Equal("A stack named 'shop2' already exists on box. Choose another name. Nothing was changed.", message);
        Assert.DoesNotContain(Ran, c => !c.Contains(" ps ", StringComparison.Ordinal)); // it only looked

        // A host that does not say what is there gets no copy.
        _app.Hosts.Fails = _ => true;
        await Assert.ThrowsAnyAsync<Exception>(() => Bundles.RestoreBundleAsync(null, file, _env, "shop3", overwriteVolumes: true));
        Assert.DoesNotContain(Ran, c => !c.Contains(" ps ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("R2B-Big")]
    [InlineData("a b")]
    public async Task A_name_that_no_stack_can_have_is_refused_before_anything_changes(string name)
    {
        var file = await BackUpWithAsync("  db:\n  files:\n");

        var (ok, message) = await Bundles.RestoreBundleAsync(null, file, _env, name, overwriteVolumes: false);

        Assert.False(ok);
        Assert.Contains($"Invalid stack name '{name}'", message);
        Assert.Empty(Ran);
    }

    [Fact]
    public async Task A_restore_that_fails_at_the_second_volume_puts_both_back_and_starts_the_app()
    {
        var id = await BackUpAsync();
        Ran.Clear();
        var swaps = 0;
        _app.Hosts.Fails = c => c.Contains("mkdir \"$O.part\"", StringComparison.Ordinal) && ++swaps == 2;

        var (ok, message, _) = await Bundles.RestoreAsync(id, _env, backupCurrentFirst: false);

        Assert.False(ok);
        Assert.Contains("Nothing was changed.", message);
        Assert.Equal(2, Count("mv \"$O\" \"$O.part\"; fi;"));
        Assert.True(At(" start ") > Ran.FindLastIndex(c => c.Contains("mv \"$O\" \"$O.part\"; fi;", StringComparison.Ordinal)));
        Assert.Equal(-1, At("cd /to && rm -rf"));
        Assert.Empty(await Db.BackupSteps.ToListAsync());
    }

    [Fact]
    public async Task Data_that_cannot_be_put_back_now_keeps_the_app_stopped_until_the_recovery_did_it()
    {
        var id = await BackUpAsync();
        Ran.Clear();
        _app.Hosts.Fails = c => c.Contains("mkdir \"$O.part\"", StringComparison.Ordinal) || c.Contains("mv \"$O\" \"$O.part\"; fi;", StringComparison.Ordinal);

        var (ok, message, _) = await Bundles.RestoreAsync(id, _env, backupCurrentFirst: false);
        Assert.False(ok);
        Assert.Contains("MatDock keeps trying", message);
        Assert.Equal(-1, At(" start "));

        // Until then nobody else touches the data.
        Assert.Contains("right now", (await Bundles.CreateBundleAsync(_env, "shop", null, stopContainers: true)).Message);
        Assert.Contains("right now", (await Bundles.RestoreAsync(id, _env, backupCurrentFirst: false)).Message);

        var recovery = _scope.ServiceProvider.GetRequiredService<BackupRecovery>();
        Assert.True(await recovery.SettleAsync() > 0);
        Assert.Equal(-1, At(" start "));

        _app.Hosts.Fails = null;
        Assert.Equal(0, await recovery.SettleAsync());
        Assert.Equal(2, Count(" start "));
    }

    [Fact]
    public async Task What_a_stopped_MatDock_left_open_is_settled()
    {
        var good = await BackUpAsync();
        var kept = await Db.VolumeBackups.FirstAsync();
        var half = Path.Combine(_app.Services.GetRequiredService<Core.Configuration.AppPaths>().BackupsPath, "1_shop_db_20261225010101_0011aabb.tar");
        await File.WriteAllTextAsync(half, "half");
        Db.StackBackups.Add(new StackBackup { EnvironmentId = _envId, EnvironmentName = "box", StackName = "shop", Status = StackBackupStatus.Running });
        Db.BackupSteps.AddRange(
            Step(BackupStepKind.StartContainer, Web), Step(BackupStepKind.StartContainer, Database),
            Step(BackupStepKind.RemoveArchive, Path.GetFileName(half)), Step(BackupStepKind.RemoveArchive, kept.FileName),
            Step(BackupStepKind.RemoveHelper, "matdock-backup-001122334455"));
        await Db.SaveChangesAsync();
        Ran.Clear();

        var recovery = _scope.ServiceProvider.GetRequiredService<BackupRecovery>();
        Assert.Equal(1, await recovery.CloseInterruptedAsync());
        Assert.Equal(0, await recovery.SettleAsync());

        Assert.False(File.Exists(half));
        Assert.True(File.Exists(FileOf(kept)));
        Assert.True(At($"rm -f 'matdock-backup-001122334455'") >= 0);
        var starts = Ran.Where(c => c.Contains(" start ", StringComparison.Ordinal)).ToList();
        Assert.Contains(Database, starts[0]);
        Assert.Contains(Web, starts[1]);

        var interrupted = (await Bundles.GetBundlesAsync()).Single(b => b.Id != good);
        Assert.Equal(StackBackupStatus.Failed, interrupted.Status);
        Assert.Equal(BackupRecovery.InterruptedMessage, interrupted.Message);
        Assert.Null((await Bundles.DeleteBundleAsync(interrupted.Id)).Error);

        BackupStep Step(BackupStepKind kind, string value) => new() { RunId = "another", EnvironmentId = _envId, Kind = kind, Value = value, CreateDate = DateTime.UtcNow };
    }

    /// <summary>What Docker says about the state of the containers after a start.</summary>
    private void States(Func<string, string> of) => _more = c => c.Contains("{{.State.Status}}", StringComparison.Ordinal)
        ? string.Join("\n", new[] { Web, Database }.Where(id => c.Contains(id, StringComparison.Ordinal)).Select(id => $"{id}00|{of(id)}")) : null;

    [Fact]
    public async Task A_container_that_ends_right_after_its_start_is_started_again()
    {
        States(id => id == Web && Count($"start '{Web}'") < 2 ? "exited|1" : "running|0");

        var result = await Bundles.CreateBundleAsync(_env, "shop", null, stopContainers: true);

        Assert.True(result.Ok, result.Message);
        Assert.Null(result.AppDown);
        Assert.Equal(2, Count($"start '{Web}'"));
        Assert.Equal(1, Count($"start '{Database}'"));
        Assert.Empty(await Db.BackupSteps.ToListAsync());
    }

    [Fact]
    public async Task An_app_that_does_not_come_back_is_said_with_its_reason_and_left_to_the_recovery()
    {
        States(id => id == Web ? "exited|137" : "running|0");

        var result = await Bundles.CreateBundleAsync(_env, "shop", null, stopContainers: true);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("Could not be started again yet: shop-web-1 (it stopped again with exit code 137). MatDock keeps trying.", result.AppDown);
        Assert.Contains(result.AppDown!, result.Message);
        Assert.Contains("exit code 137", (await Bundles.GetBundleAsync(result.BackupId!.Value))!.Log);
        Assert.Equal(Web, Assert.Single(await Db.BackupSteps.ToListAsync()).Value);

        // It is tried on until it runs, not only started once more.
        var recovery = _scope.ServiceProvider.GetRequiredService<BackupRecovery>();
        Assert.Equal(1, await recovery.SettleAsync());
        Assert.Equal(1, await recovery.SettleAsync());
        Assert.Equal(5, Count($"start '{Web}'"));
        States(_ => "running|0");
        Assert.Equal(0, await recovery.SettleAsync());
        Assert.Empty(await Db.BackupSteps.ToListAsync());
    }

    [Fact]
    public async Task A_container_that_ends_after_every_start_is_not_started_for_days()
    {
        States(_ => "exited|1");
        for (var i = 0; i < 2; i++) // left by two backups after each other
        {
            Db.BackupSteps.Add(new BackupStep { EnvironmentId = _envId, Kind = BackupStepKind.StartContainer, Value = Web, CreateDate = DateTime.UtcNow });
        }

        await Db.SaveChangesAsync();
        var recovery = _scope.ServiceProvider.GetRequiredService<BackupRecovery>();

        for (var i = 1; i < BackupRecovery.MaxQuits; i++)
        {
            Assert.Equal(2, await recovery.SettleAsync());
        }

        Assert.Equal(0, await recovery.SettleAsync());
    }

    [Fact]
    public async Task A_restore_that_failed_while_the_recovery_was_on_its_way_goes_back_before_the_app_starts()
    {
        Db.BackupSteps.Add(new BackupStep { EnvironmentId = _envId, Kind = BackupStepKind.StartContainer, Value = Web, CreateDate = DateTime.UtcNow });
        await Db.SaveChangesAsync();
        var left = false;
        _more = c =>
        {
            if (!left && c.Contains("version", StringComparison.Ordinal))
            {
                left = true;
                _app.Db(db =>
                {
                    db.BackupSteps.Add(new BackupStep { EnvironmentId = _envId, Kind = BackupStepKind.UndoRestore, Value = "shop_db|0123456789ab", CreateDate = DateTime.UtcNow });
                    return db.SaveChanges();
                });
            }

            return c.Contains("{{.State.Status}}", StringComparison.Ordinal) ? $"{Web}00|running|0" : null;
        };

        Assert.Equal(1, await _scope.ServiceProvider.GetRequiredService<BackupRecovery>().SettleAsync());
        Assert.True(left);
        Assert.Equal(0, Count($"start '{Web}'"));
        Assert.Equal(0, await _scope.ServiceProvider.GetRequiredService<BackupRecovery>().SettleAsync());
        Assert.Equal(1, Count($"start '{Web}'"));
    }

    [Fact]
    public async Task Nothing_is_started_into_a_restore_that_runs()
    {
        States(_ => "running|0");
        Db.BackupSteps.Add(new BackupStep { EnvironmentId = _envId, Kind = BackupStepKind.StartContainer, Value = Web, CreateDate = DateTime.UtcNow });
        await Db.SaveChangesAsync();
        var recovery = _scope.ServiceProvider.GetRequiredService<BackupRecovery>();

        using (BackupJournal.Exchange(_envId))
        {
            Assert.Equal(1, await recovery.SettleAsync());
            Assert.Equal(0, Count($"start '{Web}'"));
        }

        Assert.Equal(0, await recovery.SettleAsync());
        Assert.Equal(1, Count($"start '{Web}'"));
    }

    [Fact]
    public async Task A_volume_that_broke_on_the_way_is_tried_once_more_and_the_course_is_kept()
    {
        var tars = 0;
        _app.Hosts.Fails = c => c.Contains(" -cf - ", StringComparison.Ordinal) && ++tars == 1;

        var result = await Bundles.CreateBundleAsync(_env, "shop", null, stopContainers: true);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(3, tars);
        var backup = (await Bundles.GetBundleAsync(result.BackupId!.Value))!;
        Assert.Equal(2, backup.VolumeCount);
        var course = BackupLog.Read(backup.Log).Select(l => l.Text).ToList();
        Assert.StartsWith("Stopped shop-web-1, shop-db-1", course[0]);
        Assert.Contains(course, l => l.Contains("failed after", StringComparison.Ordinal) && l.Contains("could not be read", StringComparison.Ordinal));
        Assert.Contains(course, l => l.EndsWith("tried once more.", StringComparison.Ordinal));
        Assert.Contains(course, l => l.StartsWith("Started the app again", StringComparison.Ordinal));
        Assert.Equal("Done.", course[^1]);
        // The app was down once, for both tries.
        Assert.Equal(1, Count($"start '{Web}'"));
    }

    [Fact]
    public async Task Every_volume_that_failed_says_why()
    {
        _app.Hosts.Fails = c => c.Contains(" -cf - ", StringComparison.Ordinal) && c.Contains("shop_db", StringComparison.Ordinal);

        var result = await Bundles.CreateBundleAsync(_env, "shop", null, stopContainers: true);

        Assert.False(result.Ok);
        Assert.StartsWith("1 of 2 volume(s) backed up, missing: shop_db. shop_db: Error: the volume could not be read", result.Message);
        Assert.Equal(2, Count(" start "));
    }

    [Fact]
    public async Task An_app_is_started_again_after_its_limit_although_the_backup_still_runs()
    {
        var journal = _scope.ServiceProvider.GetRequiredService<BackupJournal>();
        var settings = _scope.ServiceProvider.GetRequiredService<EnvironmentService>().BuildSettings(_env);
        var pause = await AppPause.StopAsync(journal, _app.Hosts, settings, "docker", _envId, "shop", ["shop_db"], null, 30, default);
        Assert.Equal(["shop-web-1", "shop-db-1"], pause.Names);

        pause.LimitTo(TimeSpan.FromMilliseconds(50));
        for (var i = 0; i < 400 && await Db.BackupSteps.AsNoTracking().AnyAsync(); i++)
        {
            await Task.Delay(25);
        }

        Assert.NotNull(pause.EndedEarlyUtc);
        Assert.Empty(await Db.BackupSteps.AsNoTracking().ToListAsync()); // a MatDock that ends now must not start what was stopped on purpose since
        Assert.Null(await pause.StartAsync());
        Assert.Equal(2, Count(" start ")); // not a second time: somebody may have stopped one on purpose since
        Assert.Empty(await Db.BackupSteps.ToListAsync());
        Assert.NotNull(VolumeBackupService.EndedEarly(pause));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_app_that_does_not_start_at_the_limit_is_the_recoverys_at_once(bool forGood)
    {
        States(id => id == Web ? "exited|1" : "running|0");
        var journal = _scope.ServiceProvider.GetRequiredService<BackupJournal>();
        var settings = _scope.ServiceProvider.GetRequiredService<EnvironmentService>().BuildSettings(_env);
        var pause = await AppPause.StopAsync(journal, _app.Hosts, settings, "docker", _envId, "shop", ["shop_db"], null, 30, default);

        pause.LimitTo(TimeSpan.FromMilliseconds(20));
        for (var i = 0; i < 400 && await Db.BackupSteps.AsNoTracking().CountAsync() == 2; i++)
        {
            await Task.Delay(25);
        }

        var left = Assert.Single(await Db.BackupSteps.AsNoTracking().ToListAsync());
        Assert.Equal(Web, left.Value);
        Assert.True(BackupJournal.IsLeft(await Db.BackupSteps.AsNoTracking().SingleAsync(s => s.Id == left.Id)));
        if (!forGood)
        {
            States(_ => "running|0");
        }

        for (var (i, open) = (0, 1); open > 0 && i < BackupRecovery.MaxQuits; i++)
        {
            using var other = _app.Services.CreateScope();
            open = await other.ServiceProvider.GetRequiredService<BackupRecovery>().SettleAsync();
        }

        var starts = Count(" start ");
        Assert.Equal(forGood ? "Could not be started again: shop-web-1 (it stopped again with exit code 1). Start them by hand." : null, await pause.StartAsync());
        Assert.Equal(starts, Count(" start ")); // it is somebody's again: they may have stopped it on purpose
        Assert.Empty(await Db.BackupSteps.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task A_step_of_this_process_that_nobody_holds_is_settled_and_one_that_is_held_is_not()
    {
        var held = await _scope.ServiceProvider.GetRequiredService<BackupJournal>().OpenAsync(_envId, BackupStepKind.StartContainer, Database);
        held.CreateDate = DateTime.UtcNow.AddHours(-1);
        Db.BackupSteps.Add(new BackupStep { RunId = BackupJournal.Run, EnvironmentId = _envId, Kind = BackupStepKind.StartContainer, Value = Web, CreateDate = DateTime.UtcNow.AddMinutes(-5) });
        await Db.SaveChangesAsync();
        Ran.Clear();

        Assert.Equal(0, await _scope.ServiceProvider.GetRequiredService<BackupRecovery>().SettleAsync());

        Assert.Equal(1, Count($"start '{Web}'"));
        Assert.Equal(0, Count($"start '{Database}'"));
        Assert.Equal(held.Id, Assert.Single(await Db.BackupSteps.ToListAsync()).Id);
    }

    [Fact]
    public async Task Too_little_room_for_a_restore_is_said_before_anything_changes()
    {
        var id = await BackUpAsync();
        Ran.Clear();
        _more = c => c.Contains("df -kP", StringComparison.Ordinal) ? "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/sda1 100 99 1 99% /data"
            : c.Contains("du -sk", StringComparison.Ordinal) ? "0\t/data" : null;

        var (ok, message, _) = await Bundles.RestoreAsync(id, _env, backupCurrentFirst: false);

        Assert.False(ok);
        Assert.Contains("not enough free space", message);
        Assert.Equal(-1, At(" stop "));
    }

    [Fact]
    public void An_archive_of_an_older_backup_must_at_least_end_as_a_tar()
    {
        using var whole = new TarMeter();
        foreach (var part in Encoding.UTF8.GetBytes(Archive).Chunk(700))
        {
            whole.Add(part);
        }

        Assert.Null(whole.Problem(null, null));
        Assert.NotNull(whole.Problem(null, 99));

        using var cut = new TarMeter();
        cut.Add(Encoding.UTF8.GetBytes(Archive)[..1024]);
        Assert.NotNull(cut.Problem(null, null));
    }

    [Fact]
    public async Task A_transfer_has_no_limit_but_fails_when_nothing_moves()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        await pipe.Writer.WriteAsync(new byte[10]);
        await Assert.ThrowsAsync<TimeoutException>(() => StreamPump.CopyAsync(pipe.Reader.AsStream(), Stream.Null, TimeSpan.FromMilliseconds(100), null));
    }

    [Fact]
    public void Containers_that_need_each_other_in_a_circle_still_get_an_order()
    {
        DockerContainer[] both = [new() { Id = Web, Name = "a" }, new() { Id = Database, Name = "b" }];
        Assert.Equal(2, ContainerQuiesce.StopOrder(both, $"{Web}|p/a|b:x:true\n{Database}|p/b|a:x:true").Count);
        Assert.Equal(both, ContainerQuiesce.StopOrder(both, string.Empty));
    }
}
