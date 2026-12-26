using MatDock.Core.Configuration;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MatDock.Web.Infrastructure;

/// <summary>Applies EF Core migrations and seeds the first administrator on an empty database.</summary>
public static class DbBootstrapper
{
    public static async Task InitializeAsync(IServiceProvider services, ILogger logger)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;

        var db = provider.GetRequiredService<MatDockDbContext>();
        if (await MigrationLock.ReleaseStaleAsync(db.Database))
        {
            logger.LogWarning("Removed a migration lock left behind by a process that was stopped while it migrated the database.");
        }

        var mode = await SqliteSetup.EnableWalAsync(db.Database);
        if (mode != "wal")
        {
            logger.LogWarning("The database is in journal mode {Mode}, not WAL (the file system cannot do it, or another process holds the file): writing waits for reading.", mode);
        }

        await db.Database.MigrateAsync();

        // A .env written by an older MatDock is still plain text in the database: encrypt it now (the interceptor does it from here on).
        var encrypted = await MatDock.Core.Security.StackSecretsInterceptor.EncryptExistingAsync(db);
        if (encrypted > 0)
        {
            logger.LogInformation("Encrypted the .env of {Count} stack(s) in the database.", encrypted);
        }

        var users = provider.GetRequiredService<UserService>();
        var options = provider.GetRequiredService<IOptions<MatDockOptions>>().Value;
        var environment = provider.GetRequiredService<IHostEnvironment>();

        // Seed the initial administrator only on a fresh database AND only when explicitly enabled
        // (headless/automated deployments). Otherwise the first-run setup wizard creates the admin.
        if (options.Admin.Seed && await users.CountAsync() == 0)
        {
            var admin = options.Admin;
            await users.CreateAsync(admin.Username, admin.DisplayName, admin.Password, UserRole.Admin, mustChangePassword: true);
            logger.LogWarning(
                "Seeded initial administrator '{Username}'. The initial password must be changed on first login.",
                admin.Username);
        }

        // Local/dev only (never in Production): a ready-to-use test account so testing never touches
        // the real admin. Automatic — no configuration flag needed. It is the test account of every Mat app.
        if (environment.IsDevelopment() && !await users.UsernameExistsAsync(TestAccount.Username))
        {
            await users.CreateAsync(TestAccount.Username, "Admin", TestAccount.Password, UserRole.Admin, mustChangePassword: false);
            logger.LogWarning("Seeded local test account '{Username}' / '{Password}' (Development only).", TestAccount.Username, TestAccount.Password);
        }
    }

    /// <summary>The test account of the development stack – the same in every Mat app.</summary>
    internal static class TestAccount
    {
        public const string Username = "admin@example.com";
        public const string Password = "Start12345";
    }
}
