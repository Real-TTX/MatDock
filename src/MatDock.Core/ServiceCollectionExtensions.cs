using Microsoft.Extensions.DependencyInjection.Extensions;
using MatDock.Core.Auth;
using MatDock.Core.Environments;
using MatDock.Core.Security;
using MatDock.Core.Ssh;
using MatDock.Core.Users;
using Microsoft.Extensions.DependencyInjection;

namespace MatDock.Core;

/// <summary>
/// Registers the MatDock domain/services. The hosting layer is still responsible for the
/// infrastructure that needs configuration: the <c>MatDockDbContext</c> (connection string),
/// Data Protection, options binding, <c>AppPaths</c> and <c>ICurrentUserAccessor</c>.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMatDockCore(this IServiceCollection services)
    {
        // Stateless helpers.
        services.AddSingleton(_ => new Auth.LoginThrottle());
        services.AddSingleton(_ => new Docker.HostMetricsHistory());
        services.AddSingleton<Docker.MetricsSnapshot>();
        services.AddScoped<Docker.MetricsStore>();
        services.AddScoped<Security.ApiKeyService>();
        services.TryAddSingleton<Notifications.IMailRelaySource, Notifications.NoMailRelay>();
        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton<StackSecretsInterceptor>();
        services.AddSingleton<ISshClientFactory, SshNetClientFactory>();
        services.AddSingleton<Execution.IHostSessionFactory, Execution.HostSessionFactory>();
        services.AddSingleton(_ => new Execution.SelfContainer());
        services.AddSingleton<Backups.IBackupStorageFactory, Backups.BackupStorageFactory>();

        // Per-request services (depend on the scoped DbContext).
        services.AddScoped<AuthService>();
        services.AddScoped<SessionService>();
        services.AddScoped<UserService>();
        // Apps a person signs in from (ThixDock): the sign-in of a device, its key and the check of every call.
        services.AddScoped<Devices.DeviceSignInService>();
        services.AddScoped<Devices.ConnectedAppService>();
        services.AddScoped<EnvironmentService>();
        services.AddScoped<IEnvironmentConnectionService, EnvironmentConnectionService>();
        services.AddScoped<Volumes.VolumeMigrationService>();
        services.AddScoped<Backups.BackupJournal>();
        services.AddScoped<Backups.BackupRecovery>();
        services.AddScoped<Volumes.VolumeRestorer>();
        services.AddScoped<Volumes.VolumeBackupService>();
        services.AddScoped<Volumes.VolumeFileService>();
        services.AddScoped<Volumes.VolumeInventory>();
        services.AddScoped<Networks.NetworkInventory>();
        services.AddScoped<Backups.BackupTargetService>();
        services.AddScoped<Backups.BundleBackupService>();
        services.AddScoped<Containers.ContainerService>();
        services.AddScoped<Stacks.DeploymentHistory>();
        services.AddScoped<Stacks.TagService>();
        services.AddScoped<Stacks.StackService>();
        services.AddScoped<Templates.StackTemplateService>();
        services.AddScoped<Git.GitCredentialService>();
        services.AddSingleton<Git.GitRepositoryService>();
        services.AddScoped<Git.GitRepoService>();
        services.AddScoped<Sync.SyncJobRunner>();
        services.AddScoped<Sync.SyncJobService>();
        services.AddScoped<Notifications.NotificationSettingsService>();
        services.AddScoped<Notifications.NotificationChannelService>();
        // Web Push to the devices of the users (the installed app on a phone): the key pair once per installation, the sending only to public addresses.
        services.AddSingleton<Notifications.WebPush.WebPushKeys>();
        services.AddScoped<Notifications.WebPush.WebPushService>();
        services.AddHttpClient(Notifications.WebPush.WebPushService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                ConnectCallback = Notifications.WebPush.PublicNetwork.ConnectCallback("The push address does not lead to a public server."),
                AllowAutoRedirect = false,
            });
        services.AddScoped<Notifications.INotificationService, Notifications.NotificationService>();
        services.AddSingleton<Proxies.IProxyProvider, Proxies.CaddyProxyProvider>();
        services.AddSingleton<Proxies.IProxyProvider, Proxies.MatcadProxyProvider>();
        services.AddScoped<Proxies.ProxyConnectionService>();
        services.AddSingleton<Registries.RegistryApiClient>();
        services.AddScoped<Registries.RegistryService>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.PruneVolumesAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.PruneImagesAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.PruneNetworksAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.SummaryAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.HealthAlertAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.BackupAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.SyncAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.BundleBackupAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.UpdateStacksAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.ScanImagesAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.ResticMaintenanceAction>();
        services.AddScoped<Schedules.IScheduleAction, Schedules.SelfBackupAction>();
        services.AddScoped<Schedules.IScheduleAction, Stacks.GitSyncAction>();
        services.AddScoped<Schedules.IScheduleAction>(sp => new Schedules.StackPowerAction(sp.GetRequiredService<Environments.EnvironmentService>(), sp.GetRequiredService<Stacks.StackService>(), Entities.ScheduleAction.StartStacks));
        services.AddScoped<Schedules.IScheduleAction>(sp => new Schedules.StackPowerAction(sp.GetRequiredService<Environments.EnvironmentService>(), sp.GetRequiredService<Stacks.StackService>(), Entities.ScheduleAction.StopStacks));
        services.AddScoped<Stacks.GitSyncSchedules>();
        services.AddScoped<Backups.SelfBackupService>();
        services.AddSingleton<Schedules.ScheduleRuns>();
        services.AddScoped<Schedules.ScheduleService>();
        services.AddScoped<Schedules.ScheduleUnificationMigrator>();
        services.AddScoped<Updates.UpdateService>();
        services.AddScoped<Docker.DockerSystemService>();
        services.AddScoped<Updates.UpdatePolicyService>();
        services.AddScoped<Updates.UpdateAutomation>();
        services.AddSingleton<Updates.UpdateAutomationState>();
        services.AddScoped<Activity.ActivityLogService>();
        services.AddScoped<Images.ImageService>();
        services.AddScoped<Images.ImageScanService>();
        services.AddSingleton<Updates.UpdateCheckCache>();
        services.AddSingleton<Updates.HostUpdateCache>();
        services.AddScoped<Updates.HostUpdateService>();
        services.AddSingleton<Schedules.IScheduleEventBus, Schedules.ScheduleEventBus>();
        services.AddSingleton<Operations.OperationRegistry>();
        services.AddMemoryCache();
        services.AddScoped<Status.InstanceStatusService>();
        services.AddHttpClient();

        return services;
    }
}
