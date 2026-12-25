using MatDock.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatDock.Core.Data;

/// <summary>
/// EF Core context for the SQLite logic database. Enforces the project conventions centrally:
/// PascalCase singular table names, a BIGINT <c>Id</c> primary key, audit columns that are filled
/// automatically, and soft delete (a <c>Remove</c> becomes an <see cref="UpdateState.Deleted"/> update
/// and deleted rows are hidden by a global query filter).
/// </summary>
public class MatDockDbContext : DbContext
{
    private readonly ICurrentUserAccessor _currentUser;

    public MatDockDbContext(DbContextOptions<MatDockDbContext> options, ICurrentUserAccessor currentUser)
        : base(options)
    {
        _currentUser = currentUser;
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserEnvironment> UserEnvironments => Set<UserEnvironment>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<DockerEnvironment> Environments => Set<DockerEnvironment>();
    public DbSet<VolumeBackup> VolumeBackups => Set<VolumeBackup>();
    public DbSet<StackBackup> StackBackups => Set<StackBackup>();
    public DbSet<BackupStep> BackupSteps => Set<BackupStep>();
    public DbSet<BackupTarget> BackupTargets => Set<BackupTarget>();
    public DbSet<BackupSchedule> BackupSchedules => Set<BackupSchedule>();
    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();
    public DbSet<Stack> Stacks => Set<Stack>();
    public DbSet<StackTemplate> StackTemplates => Set<StackTemplate>();
    public DbSet<GitCredential> GitCredentials => Set<GitCredential>();
    public DbSet<SyncJob> SyncJobs => Set<SyncJob>();
    public DbSet<SyncJobItem> SyncJobItems => Set<SyncJobItem>();
    public DbSet<GitRepo> GitRepos => Set<GitRepo>();
    public DbSet<ProxyConnection> ProxyConnections => Set<ProxyConnection>();
    public DbSet<ContainerRegistry> ContainerRegistries => Set<ContainerRegistry>();
    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();
    public DbSet<PushDevice> PushDevices => Set<PushDevice>();
    public DbSet<Docker.MetricSample> MetricSamples => Set<Docker.MetricSample>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<DeviceLink> DeviceLinks => Set<DeviceLink>();
    public DbSet<ScheduledTask> ScheduledTasks => Set<ScheduledTask>();
    public DbSet<ActivityEntry> ActivityEntries => Set<ActivityEntry>();
    public DbSet<ImageScan> ImageScans => Set<ImageScan>();
    public DbSet<StackUpdateRun> StackUpdateRuns => Set<StackUpdateRun>();
    public DbSet<StackDeployment> StackDeployments => Set<StackDeployment>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<UpdatePolicy> UpdatePolicies => Set<UpdatePolicy>();
    public DbSet<UpdateNotice> UpdateNotices => Set<UpdateNotice>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("User");
            e.HasKey(x => x.Id);
            e.Property(x => x.Username).HasMaxLength(128).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(256);
            e.Property(x => x.PasswordHash).HasMaxLength(512);
            e.Property(x => x.Role).HasConversion<int>();
            // Unique only among non-deleted rows, so a username can be reused after a soft delete.
            e.HasIndex(x => x.Username).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.Property(x => x.ExternalSubject).HasMaxLength(200);
            e.HasIndex(x => x.ExternalSubject).IsUnique().HasFilter("\"ExternalSubject\" IS NOT NULL");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<UserSession>(e =>
        {
            e.ToTable("UserSession");
            e.HasKey(x => x.Id);
            e.Property(x => x.Token).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.Token).IsUnique();
            e.Property(x => x.IdToken).HasMaxLength(8000);
            e.Property(x => x.ExternalSessionId).HasMaxLength(256);
            e.HasIndex(x => x.ExternalSessionId);
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.User)
                .WithMany(u => u.Sessions)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<DockerEnvironment>(e =>
        {
            e.ToTable("Environment");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Host).HasMaxLength(255).IsRequired();
            e.Property(x => x.Username).HasMaxLength(128).IsRequired();
            e.Property(x => x.AuthType).HasConversion<int>();
            e.Property(x => x.ConnectionType).HasConversion<int>();
            e.Property(x => x.Status).HasConversion<int>();
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<VolumeBackup>(e =>
        {
            e.ToTable("VolumeBackup");
            e.HasKey(x => x.Id);
            e.Property(x => x.SourceEnvironmentName).HasMaxLength(200);
            e.Property(x => x.VolumeName).HasMaxLength(255).IsRequired();
            e.Property(x => x.FileName).HasMaxLength(300).IsRequired();
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.HasIndex(x => x.VolumeName);
            e.HasIndex(x => x.StackBackupId);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<StackBackup>(e =>
        {
            e.ToTable("StackBackup");
            e.HasKey(x => x.Id);
            e.Property(x => x.EnvironmentName).HasMaxLength(200);
            e.Property(x => x.StackName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.ManifestFileName).HasMaxLength(300);
            e.Property(x => x.BackupTargetName).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.Message).HasMaxLength(1000);
            e.HasIndex(x => new { x.EnvironmentId, x.StackName });
            e.HasIndex(x => x.ScheduledTaskId);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<BackupStep>(e =>
        {
            e.ToTable("BackupStep");
            e.HasKey(x => x.Id);
            e.Property(x => x.RunId).HasMaxLength(32).IsRequired();
            e.Property(x => x.Kind).HasConversion<int>();
            e.Property(x => x.Value).HasMaxLength(300).IsRequired();
        });

        modelBuilder.Entity<BackupTarget>(e =>
        {
            e.ToTable("BackupTarget");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Type).HasConversion<int>();
            e.Property(x => x.SmbHost).HasMaxLength(255);
            e.Property(x => x.SmbShare).HasMaxLength(255);
            e.Property(x => x.SmbDirectory).HasMaxLength(500);
            e.Property(x => x.ResticRepository).HasMaxLength(500);
            e.Property(x => x.WebDavUrl).HasMaxLength(1000);
            e.Property(x => x.WebDavUsername).HasMaxLength(255);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<BackupSchedule>(e =>
        {
            e.ToTable("BackupSchedule");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Cron).HasMaxLength(120).IsRequired();
            e.Ignore(x => x.Volumes);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<Stack>(e =>
        {
            e.ToTable("Stack");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.LastStatus).HasMaxLength(200);
            // The name is the compose project key (host dir + `-p <name>`), unique per environment.
            // Filtered so a name can be reused after a soft delete (same pattern as User.Username).
            e.HasIndex(x => new { x.Name, x.EnvironmentId }).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasIndex(x => x.EnvironmentId);
            e.Property(x => x.GitRepoUrl).HasMaxLength(1000);
            e.Property(x => x.GitReference).HasMaxLength(200);
            e.Property(x => x.GitComposePath).HasMaxLength(500);
            e.Property(x => x.ManagedBy).HasMaxLength(100);
            e.Property(x => x.PinnedServices).HasMaxLength(1000);
            e.Property(x => x.WebhookToken).HasMaxLength(100);
            e.Property(x => x.DeployOptionsJson).HasMaxLength(500);
            e.Property(x => x.GitEnvFile).HasMaxLength(500);
            e.Property(x => x.GitSyncCron).HasMaxLength(100);
            e.Property(x => x.Tags).HasMaxLength(1000);
            e.Property(x => x.GitLastCommit).HasMaxLength(64);
            e.Property(x => x.GitTreeHash).HasMaxLength(64);
            e.HasIndex(x => x.WebhookToken);
            e.HasIndex(x => x.SyncJobId);
            e.Ignore(x => x.IsGitBacked);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<StackTemplate>(e =>
        {
            e.ToTable("StackTemplate");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Category).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<GitCredential>(e =>
        {
            e.ToTable("GitCredential");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.AuthType).HasConversion<int>();
            e.Property(x => x.Username).HasMaxLength(200);
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<SyncJob>(e =>
        {
            e.ToTable("SyncJob");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.GitRepoUrl).HasMaxLength(1000).IsRequired();
            e.Property(x => x.GitReference).HasMaxLength(200);
            e.Property(x => x.Subdirectory).HasMaxLength(500);
            e.Property(x => x.Cron).HasMaxLength(120);
            e.Property(x => x.UpdateMode).HasConversion<int>();
            e.Property(x => x.WebhookToken).HasMaxLength(64).IsRequired();
            e.Property(x => x.LastCommitSha).HasMaxLength(64);
            e.Property(x => x.LastStatus).HasMaxLength(400);
            // The webhook token is the URL secret; look it up by equality, so keep it unique.
            e.HasIndex(x => x.WebhookToken).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<SyncJobItem>(e =>
        {
            e.ToTable("SyncJobItem");
            e.HasKey(x => x.Id);
            e.Property(x => x.ComposePath).HasMaxLength(500).IsRequired();
            e.Property(x => x.StackName).HasMaxLength(200).IsRequired();
            e.Property(x => x.LastStatus).HasMaxLength(400);
            e.HasIndex(x => x.SyncJobId);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<GitRepo>(e =>
        {
            e.ToTable("GitRepo");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Url).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Reference).HasMaxLength(200);
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ProxyConnection>(e =>
        {
            e.ToTable("ProxyConnection");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Provider).HasConversion<int>();
            e.Property(x => x.Url).HasMaxLength(1000).IsRequired();
            e.Property(x => x.ServerName).HasMaxLength(200);
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ContainerRegistry>(e =>
        {
            e.ToTable("ContainerRegistry");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Host).HasMaxLength(255).IsRequired();
            e.Property(x => x.Username).HasMaxLength(200);
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        // Telemetry: no audit columns, no soft delete (MetricsStore folds and trims it).
        modelBuilder.Entity<Docker.MetricSample>(e =>
        {
            e.ToTable("MetricSample");
            e.HasKey(x => x.Id);
            e.Property(x => x.Container).HasMaxLength(255);
            e.HasIndex(x => new { x.EnvironmentId, x.Container, x.TimeUtc });
            e.HasIndex(x => new { x.Hourly, x.TimeUtc });
        });

        modelBuilder.Entity<ApiKey>(e =>
        {
            e.ToTable("ApiKey");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Prefix).HasMaxLength(16).IsRequired();
            e.Property(x => x.KeyHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Scope).HasConversion<int>();
            e.Property(x => x.Client).HasMaxLength(40);
            e.Property(x => x.DeviceName).HasMaxLength(120);
            e.HasIndex(x => x.KeyHash).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasIndex(x => x.UserId);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<DeviceLink>(e =>
        {
            e.ToTable("DeviceLink");
            e.HasKey(x => x.Id);
            e.Property(x => x.DeviceCodeHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.UserCode).HasMaxLength(9).IsRequired();
            e.Property(x => x.Client).HasMaxLength(40).IsRequired();
            e.Property(x => x.DeviceName).HasMaxLength(120).IsRequired();
            e.Property(x => x.State).HasConversion<int>();
            e.HasIndex(x => x.DeviceCodeHash).IsUnique();
            e.HasIndex(x => x.UserCode);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<NotificationChannel>(e =>
        {
            e.ToTable("NotificationChannel");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Type).HasConversion<int>();
            e.Property(x => x.Url).HasMaxLength(500);
            e.Property(x => x.Target).HasMaxLength(200);
            e.HasIndex(x => x.Name);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<PushDevice>(e =>
        {
            e.ToTable("PushDevice");
            e.HasKey(x => x.Id);
            e.Property(x => x.Endpoint).HasMaxLength(1000).IsRequired();
            e.Property(x => x.P256dh).HasMaxLength(200).IsRequired();
            e.Property(x => x.Auth).HasMaxLength(100).IsRequired();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.Endpoint).IsUnique();
            e.HasIndex(x => x.UserId);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ScheduledTask>(e =>
        {
            e.ToTable("ScheduledTask");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Trigger).HasConversion<int>();
            e.Property(x => x.Action).HasConversion<int>();
            e.Property(x => x.Event).HasConversion<int>();
            e.Property(x => x.Cron).HasMaxLength(120);
            e.Property(x => x.OptionsJson).HasMaxLength(2000);
            e.Property(x => x.LastStatus).HasMaxLength(1000);
            e.Property(x => x.SourceKind).HasMaxLength(20);
            e.Property(x => x.ManagedBy).HasMaxLength(100);
            e.HasIndex(x => x.Name);
            e.HasIndex(x => new { x.SourceKind, x.SourceId });
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ImageScan>(e =>
        {
            e.ToTable("ImageScan");
            e.HasKey(x => x.Id);
            e.Property(x => x.ImageRef).HasMaxLength(320).IsRequired();
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasIndex(x => new { x.EnvironmentId, x.ImageRef });
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<ActivityEntry>(e =>
        {
            e.ToTable("ActivityEntry");
            e.HasKey(x => x.Id);
            e.Property(x => x.Actor).HasMaxLength(128).IsRequired();
            e.Property(x => x.Source).HasMaxLength(10).IsRequired();
            e.Property(x => x.Action).HasMaxLength(200).IsRequired();
            e.Property(x => x.Target).HasMaxLength(300);
            e.Property(x => x.Environment).HasMaxLength(128);
            e.Property(x => x.Message).HasMaxLength(500);
            e.HasIndex(x => x.CreateDate);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<UserEnvironment>(e =>
        {
            e.ToTable("UserEnvironment");
            e.HasKey(x => x.Id);
            // One row per user and environment among the non-deleted ones (a soft-deleted row does not block granting it again).
            e.HasIndex(x => new { x.UserId, x.EnvironmentId }).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasIndex(x => x.EnvironmentId);
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<StackUpdateRun>(e =>
        {
            e.ToTable("StackUpdateRun");
            e.HasKey(x => x.Id);
            e.Property(x => x.StackName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Trigger).HasMaxLength(10).IsRequired();
            e.Property(x => x.Outcome).HasConversion<int>();
            e.Property(x => x.Message).HasMaxLength(1000);
            e.HasIndex(x => new { x.StackId, x.CreateDate });
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<Tag>(e =>
        {
            e.ToTable("Tag");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(32).IsRequired().UseCollation("NOCASE");
            e.Property(x => x.Color).HasMaxLength(7);
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<StackDeployment>(e =>
        {
            e.ToTable("StackDeployment");
            e.HasKey(x => x.Id);
            e.Property(x => x.StackName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Trigger).HasMaxLength(20).IsRequired();
            e.Property(x => x.Actor).HasMaxLength(200);
            e.Property(x => x.Options).HasMaxLength(200);
            e.Property(x => x.CommitSha).HasMaxLength(64);
            e.Property(x => x.Summary).HasMaxLength(500);
            e.HasIndex(x => new { x.StackId, x.StartedAt });
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<UpdatePolicy>(e =>
        {
            e.ToTable("UpdatePolicy");
            e.HasKey(x => x.Id);
            e.Property(x => x.Scope).HasConversion<int>();
            e.Property(x => x.Mode).HasConversion<int?>();
            e.Property(x => x.Strategy).HasConversion<int?>();
            e.Property(x => x.VulnerabilityGate).HasConversion<int?>();
            e.Property(x => x.ServiceStrategiesJson).HasMaxLength(4000);
            // One rule per scope among the non-deleted ones.
            e.HasIndex(x => new { x.Scope, x.ScopeId }).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });

        modelBuilder.Entity<UpdateNotice>(e =>
        {
            e.ToTable("UpdateNotice");
            e.HasKey(x => x.Id);
            e.Property(x => x.Service).HasMaxLength(100).IsRequired();
            e.Property(x => x.Target).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.StackId, x.Service, x.Target }).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasQueryFilter(x => x.UpdateState != UpdateState.Deleted);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ApplyAudit();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ApplyAudit();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>Fills audit columns and turns hard deletes into soft deletes.</summary>
    private void ApplyAudit()
    {
        var now = DateTime.UtcNow;
        var userId = _currentUser.UserId;

        foreach (var entry in ChangeTracker.Entries<AuditableEntity>())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.Entity.CreateDate = now;
                    entry.Entity.CreateUserId = userId;
                    entry.Entity.UpdateDate = now;
                    entry.Entity.UpdateUserId = userId;
                    entry.Entity.UpdateState = UpdateState.Created;
                    break;

                case EntityState.Modified:
                    entry.Entity.UpdateDate = now;
                    entry.Entity.UpdateUserId = userId;
                    if (entry.Entity.UpdateState != UpdateState.Deleted)
                    {
                        entry.Entity.UpdateState = UpdateState.Updated;
                    }
                    break;

                case EntityState.Deleted:
                    // Soft delete: keep the row, flag it and hide it via the query filter.
                    entry.State = EntityState.Modified;
                    entry.Entity.UpdateDate = now;
                    entry.Entity.UpdateUserId = userId;
                    entry.Entity.UpdateState = UpdateState.Deleted;
                    break;
            }
        }
    }
}
