using MatDock.Core.Configuration;
using MatDock.Core.Containers;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MatDock.Web.Support;

/// <summary>
/// The readings of a host that the dashboard and the environments show (load, memory, disk; the events of the last day), through
/// <see cref="StaleCache"/>: a page shows the last reading at once and a new one is taken in the background, so one slow host does not hold up the
/// page of all of them. A reading runs in its own scope, as it may outlive the request that asked for it.
/// </summary>
public sealed class HostReadings(IServiceScopeFactory scopes, IMemoryCache cache, HostMetricsHistory history, ILogger<HostReadings> logger)
{
    private static readonly TimeSpan StatsFresh = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EventsFresh = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);

    /// <summary>How long a page waits for the first reading of a host before it shows it without.</summary>
    public static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(3);

    /// <summary>Load, memory and disk of <paramref name="env"/>; empty while the first reading is still on its way or the host does not answer.</summary>
    public async Task<HostStats> StatsAsync(DockerEnvironment env, CancellationToken ct)
        => await StaleCache.GetAsync(cache, "hoststats:" + env.Id, StatsFresh, Keep, FirstWait, async loadCt =>
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var stats = await services.GetRequiredService<IEnvironmentConnectionService>()
                .GetHostStatsAsync(services.GetRequiredService<EnvironmentService>().BuildSettings(env), loadCt);
            history.Add(env.Id, stats);
            return stats;
        }, logger, ct) ?? new HostStats();

    /// <summary>
    /// A reading of <paramref name="env"/> at most <paramref name="fresh"/> old (the live Task Manager of MatOS, <c>GET /api/v1/host</c>), with the time it was
    /// taken; the last one is answered at once while the next is read. Empty, with no time, while the first is on its way or the host does not answer.
    /// </summary>
    public async Task<(HostStats Stats, DateTime? AtUtc)> LiveStatsAsync(DockerEnvironment env, TimeSpan fresh, CancellationToken ct)
    {
        var reading = await StaleCache.GetAsync(cache, "hostlive:" + env.Id, fresh, Keep, FirstWait, async loadCt =>
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var stats = await services.GetRequiredService<IEnvironmentConnectionService>()
                .GetHostStatsAsync(services.GetRequiredService<EnvironmentService>().BuildSettings(env), loadCt);
            history.Add(env.Id, stats);
            return new LiveReading(stats, DateTime.UtcNow);
        }, logger, ct, retryAfter: TimeSpan.FromSeconds(5));
        return reading is null ? (new HostStats(), null) : (reading.Stats, reading.AtUtc);
    }

    private sealed record LiveReading(HostStats Stats, DateTime AtUtc);

    /// <summary>How long a page waits for the first container list of a host (after a change by MatDock it is a first one again).</summary>
    public static readonly TimeSpan ContainersWait = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The containers of <paramref name="env"/> with their usage (without the short-lived ones MatDock itself runs, <see cref="HelperContainers"/>), for the pages that give an overview (the dashboard, the app tiles): the last list is
    /// shown while a new one is read, so the dashboard does not wait for <c>docker ps</c> of every host on each visit. After something MatDock changed
    /// (<see cref="HostChanges"/>) the list is read anew. Empty while the first one is on its way or the host does not answer.
    /// </summary>
    public async Task<IReadOnlyList<DockerContainer>> ContainersAsync(DockerEnvironment env, CancellationToken ct) => await ReadContainersAsync(env, ct) ?? [];

    /// <summary>
    /// The containers of <paramref name="env"/> for a page that says something about them: null while nobody knows, so that it does not claim that there are none.
    /// Of a host that did not answer the last check the last list counts for nothing.
    /// </summary>
    public async Task<IReadOnlyList<DockerContainer>?> KnownContainersAsync(DockerEnvironment env, CancellationToken ct)
        => env.IsEnabled && env.Status is not (EnvironmentStatus.Offline or EnvironmentStatus.Error) ? await ReadContainersAsync(env, ct) : null;

    /// <summary>How many of <see cref="KnownContainersAsync"/> run; null while that is not known.</summary>
    public async Task<int?> RunningAsync(DockerEnvironment env, CancellationToken ct) => (await KnownContainersAsync(env, ct))?.Count(c => c.IsRunning);

    private Task<IReadOnlyList<DockerContainer>?> ReadContainersAsync(DockerEnvironment env, CancellationToken ct)
        => StaleCache.GetAsync<IReadOnlyList<DockerContainer>>(cache, HostChanges.Key("hostcontainers", env.Id), StatsFresh, Keep, ContainersWait, async loadCt =>
        {
            using var scope = scopes.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<ContainerService>().ListAsync(env, loadCt, includeStats: true)).Where(c => !c.IsHelper).ToList();
        }, logger, ct);

    /// <summary>
    /// The size of every volume of <paramref name="env"/> by its name. Docker reads the whole disk for it, so the list of volumes does not wait: the last
    /// sizes are shown while new ones are read, and none while the first reading is on its way.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long?>> VolumeSizesAsync(DockerEnvironment env, CancellationToken ct)
        => await StaleCache.GetAsync<IReadOnlyDictionary<string, long?>>(cache, "volumesizes:" + env.Id, TimeSpan.FromMinutes(5), TimeSpan.FromHours(6), TimeSpan.FromSeconds(2), async loadCt =>
        {
            using var scope = scopes.CreateScope();
            var volumes = await scope.ServiceProvider.GetRequiredService<MatDock.Core.Volumes.VolumeInventory>().ListAsync(env, sizes: true, loadCt);
            return volumes.ToDictionary(v => v.Name, v => v.SizeBytes);
        }, logger, ct) ?? new Dictionary<string, long?>();

    /// <summary>
    /// The important events of the last day on <paramref name="env"/> (<see cref="HostEvents"/>); null while the first reading is on its way or the host does
    /// not answer. The sampler of the hosts asks every few minutes, so that Docker has not forgotten what happened between two visits.
    /// </summary>
    public async Task<HostEvents?> EventsAsync(DockerEnvironment env, CancellationToken ct)
        => await StaleCache.GetAsync(cache, "hostevents:" + env.Id, EventsFresh, Keep, FirstWait, async loadCt =>
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            // All it has, not of one day or type only: its oldest event tells how far back the answer is complete.
            var (read, error) = await services.GetRequiredService<DockerSystemService>().GetEventsAsync(env, hours: null, ct: loadCt, certain: true);
            if (error is not null)
            {
                throw new InvalidOperationException(error);
            }

            var known = "hosteventlog:" + env.Id;
            var events = HostEvents.After(cache.Get<HostEvents>(known), read, services.GetRequiredService<IOptions<MatDockOptions>>().Value.HelperImage, DateTime.UtcNow);
            return cache.Set(known, events, HostEvents.Keep);
        }, logger, ct);
}
