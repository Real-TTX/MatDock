using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MatDock.Core.Data;

/// <summary>
/// How MatDock runs its SQLite database: in WAL mode, where a reader never stops a writer, and with a wait for a lock (<see cref="BusyTimeoutMs"/>).
/// <para>EF Core writes a single row as one <c>INSERT … RETURNING</c> without a transaction of its own. Its commit comes with the last step of the statement,
/// which Microsoft.Data.Sqlite does not try again (it repeats only the first one). In the old journal mode a commit needs every reader gone, so one page
/// reading at that moment was enough for "database is locked" at once, and an activity entry or the result of a backup was lost.</para>
/// </summary>
public static class SqliteSetup
{
    /// <summary>How long SQLite itself waits for a lock before it answers "database is locked".</summary>
    public const int BusyTimeoutMs = 10_000;

    public static DbContextOptionsBuilder UseMatDockSqlite(this DbContextOptionsBuilder options, string connectionString)
        => options.UseSqlite(connectionString).AddInterceptors(BusyTimeout.Shared);

    /// <summary>
    /// Puts the database into WAL mode and answers the mode it is in then. The mode is kept in the file, so this changes something once. EF Core only does it
    /// for a file it creates, and here <see cref="MigrationLock"/> opens (and so creates) the file first. It stays in the old mode where the file system cannot
    /// do it (some network shares) or another process holds the file; MatDock works there too, a writer then waits for the readers.
    /// </summary>
    public static async Task<string> EnableWalAsync(DatabaseFacade database, CancellationToken ct = default)
    {
        await database.OpenConnectionAsync(ct);
        try
        {
            await using var command = database.GetDbConnection().CreateCommand();
            try
            {
                command.CommandText = "PRAGMA journal_mode=WAL";
                return (string)(await command.ExecuteScalarAsync(ct))!;
            }
            catch (DbException)
            {
                command.CommandText = "PRAGMA journal_mode";
                return (string)(await command.ExecuteScalarAsync(ct))!;
            }
        }
        finally
        {
            await database.CloseConnectionAsync();
        }
    }

    /// <summary>Sets the wait on every connection that opens (it is a setting of the connection, not of the file).</summary>
    private sealed class BusyTimeout : DbConnectionInterceptor
    {
        // One instance for every host, so EF Core builds one set of services.
        public static readonly BusyTimeout Shared = new();

        private static readonly string Pragma = $"PRAGMA busy_timeout={BusyTimeoutMs}";

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var command = connection.CreateCommand();
            command.CommandText = Pragma;
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = Pragma;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
