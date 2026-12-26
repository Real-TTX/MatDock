using MatDock.Core.Activity;
using MatDock.Core.Backups;
using MatDock.Core.Configuration;
using MatDock.Core.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatDock.Tests.Platform;

/// <summary>
/// The database under several writers and readers at once, as the app sets it up (Program, DbBootstrapper). EF Core writes a single row as one
/// <c>INSERT … RETURNING</c> without a transaction of its own, whose commit Microsoft.Data.Sqlite does not try again: without WAL any reader at that
/// moment made it fail at once with "database is locked", and the entry was lost.
/// </summary>
public class SqliteConcurrencyTests
{
    [Fact]
    public async Task An_entry_is_written_while_someone_reads()
    {
        await using var site = new MatDockFactory();
        await RecordAsync(site, "before");

        // A page (a chart, the self-backup) in the middle of reading.
        using var scope = site.Services.CreateScope();
        var reading = scope.ServiceProvider.GetRequiredService<MatDockDbContext>().ActivityEntries.AsNoTracking().AsAsyncEnumerable().GetAsyncEnumerator();
        Assert.True(await reading.MoveNextAsync());
        await RecordAsync(site, "meanwhile");
        await reading.DisposeAsync();

        Assert.Equal(1, site.Db(db => db.ActivityEntries.Count(e => e.Action == "meanwhile")));
    }

    [Fact]
    public async Task No_entry_is_lost_with_many_writers_and_readers()
    {
        const int writers = 8, each = 25;
        await using var site = new MatDockFactory();
        await RecordAsync(site, "before");
        using var stop = new CancellationTokenSource();

        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var scope = site.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MatDockDbContext>();
                await db.ActivityEntries.AsNoTracking().ToListAsync();
                await db.MetricSamples.AsNoTracking().ToListAsync();
            }
        })).ToList();

        // What the sampler does: many rows in one save.
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var scope = site.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MatDockDbContext>();
                db.MetricSamples.AddRange(Enumerable.Range(0, 50).Select(i => new MatDock.Core.Docker.MetricSample { EnvironmentId = 1, Container = "c" + i, TimeUtc = DateTime.UtcNow }));
                await db.SaveChangesAsync();
                await Task.Delay(20);
            }
        });

        try
        {
            await Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
            {
                for (var i = 0; i < each; i++)
                {
                    await RecordAsync(site, $"writer {w} · {i}");
                }
            })));
        }
        finally
        {
            await stop.CancelAsync();
        }

        await Task.WhenAll([.. readers, sampler]);
        Assert.Equal(writers * each, site.Db(db => db.ActivityEntries.Count(e => e.Action.StartsWith("writer "))));
    }

    [Fact]
    public async Task The_database_of_the_app_is_in_wal_mode()
    {
        await using var site = new MatDockFactory();
        Assert.Equal("wal", site.Db(db => db.Database.SqlQueryRaw<string>("PRAGMA journal_mode").AsEnumerable().Single()));
    }

    [Fact]
    public async Task A_database_from_before_becomes_wal_at_the_start_and_keeps_its_rows()
    {
        await WithOldFileAsync(async options =>
        {
            await using var db = new MatDockDbContext(options, new FakeCurrentUser(1));
            await RecordAsync(db, "old");

            Assert.Equal("wal", await SqliteSetup.EnableWalAsync(db.Database));
            Assert.Equal("wal", await SqliteSetup.EnableWalAsync(db.Database));
            Assert.Equal("old", (await db.ActivityEntries.AsNoTracking().SingleAsync()).Action);
        });
    }

    [Fact]
    public async Task Without_wal_a_writer_waits_for_the_reader()
    {
        await WithOldFileAsync(async options =>
        {
            await using var db = new MatDockDbContext(options, new FakeCurrentUser(1));
            await using var other = new MatDockDbContext(options, new FakeCurrentUser(1));
            await RecordAsync(db, "before");

            var reading = other.ActivityEntries.AsNoTracking().AsAsyncEnumerable().GetAsyncEnumerator();
            Assert.True(await reading.MoveNextAsync());
            var writing = Task.Run(() => RecordAsync(db, "meanwhile"));
            await Task.Delay(500);
            Assert.False(writing.IsCompleted);
            await reading.DisposeAsync();
            await writing;
            Assert.Equal(2, await other.ActivityEntries.CountAsync());
        });
    }

    [Fact]
    public async Task Copies_of_the_running_database_hold_what_is_only_in_the_wal()
    {
        const string passphrase = "correct horse battery";
        await using var site = new MatDockFactory();
        await RecordAsync(site, "just now");
        var paths = site.Services.GetRequiredService<AppPaths>();
        Assert.True(new FileInfo(paths.DatabasePath + "-wal").Length > 0);

        var root = Path.Combine(Path.GetTempPath(), "matdock-walcopy-" + Guid.NewGuid().ToString("N"));
        try
        {
            // The files as an archive of the volume holds them.
            var copy = new AppPaths(root);
            copy.EnsureCreated();
            foreach (var suffix in new[] { "", "-wal" })
            {
                await using var source = new FileStream(paths.DatabasePath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                await using var target = File.Create(copy.DatabasePath + suffix);
                await source.CopyToAsync(target);
            }

            Assert.Equal(1, CountOf(copy.DatabasePath, "just now"));

            // The backup of MatDock itself, taking the place of a database that left files next to it.
            using (var scope = site.Services.CreateScope())
            {
                var data = await scope.ServiceProvider.GetRequiredService<SelfBackupService>().CreateAsync(passphrase);
                var (ok, message) = await ActivatorUtilities.CreateInstance<SelfBackupService>(scope.ServiceProvider, copy)
                    .PrepareRestoreAsync(new MemoryStream(data), passphrase);
                Assert.True(ok, message);
            }

            await File.WriteAllTextAsync(copy.DatabasePath + "-wal", "of the old one");
            await File.WriteAllTextAsync(copy.DatabasePath + "-journal", "of the old one");
            Assert.NotNull(SelfBackupRestore.ApplyPending(copy));
            Assert.Equal([copy.DatabasePath], Directory.GetFiles(root, "matdock.db*"));
            Assert.Equal(1, CountOf(copy.DatabasePath, "just now"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static long CountOf(string file, string action)
    {
        using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM ActivityEntry WHERE Action = $action";
        command.Parameters.AddWithValue("$action", action);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>A database in the old journal mode, opened the way the app opens it.</summary>
    private static async Task WithOldFileAsync(Func<DbContextOptions<MatDockDbContext>, Task> work)
    {
        var file = Path.Combine(Path.GetTempPath(), "matdock-old-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var builder = new DbContextOptionsBuilder<MatDockDbContext>();
            builder.UseMatDockSqlite($"Data Source={file};Pooling=False");
            await using (var db = new MatDockDbContext(builder.Options, new FakeCurrentUser(1)))
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=DELETE");
            }

            await work(builder.Options);
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                File.Delete(file + suffix);
            }
        }
    }

    private static Task RecordAsync(MatDockDbContext db, string action)
        => new ActivityLogService(db).RecordAsync("tester", "api", action, null, null, ok: true, null);

    private static async Task RecordAsync(MatDockFactory site, string action)
    {
        using var scope = site.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ActivityLogService>().RecordAsync("tester", "api", action, null, null, ok: true, null);
    }
}
