using MatDock.Core.Apps;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Stacks;

namespace MatDock.Web.Support;

/// <summary>A deployed app tile: a managed stack (<paramref name="Stack"/>) that carries MatDock app metadata, with its live status.</summary>
/// <param name="State">As on every other page; "Unknown" while its environment does not answer.</param>
/// <param name="Running">How many of its containers run: an app that does stands before the others.</param>
public sealed record AppTile(
    string Stack, string Name, AppMetadata Meta, string EnvName, long EnvId,
    string? Host, int? Port, string? OpenUrl, StatusView State, int Running);

/// <summary>The tile of an app: on the dashboard one line that opens it, on the page of the apps with what it is and its own links.</summary>
/// <param name="NameEnvironment">Say where it runs: only worth it with more than one environment.</param>
public sealed record AppTileModel(AppTile App, bool OnDashboard, bool NameEnvironment);

/// <summary>
/// Builds the app launchpad tiles (managed stacks with app metadata + their live container status),
/// shared by the Launchpad page and the Dashboard. Reads the containers as the dashboard does (<see cref="HostReadings"/>).
/// </summary>
public sealed class AppLaunchpadService
{
    private readonly StackService _stacks;
    private readonly EnvironmentService _environments;
    private readonly HostReadings _readings;

    public AppLaunchpadService(StackService stacks, EnvironmentService environments, HostReadings readings)
    {
        _stacks = stacks;
        _environments = environments;
        _readings = readings;
    }

    /// <summary>Tiles for apps in scope (<paramref name="envId"/> null/0 = all environments).</summary>
    public async Task<List<AppTile>> GetTilesAsync(long? envId, CancellationToken ct = default)
    {
        var allEnvs = await _environments.GetAllAsync(ct);
        var envById = allEnvs.ToDictionary(e => e.Id);

        var scope = envId is > 0 ? envId.Value : 0;
        // allEnvs holds only what the current user may see, so stacks of other environments drop out here.
        var managed = (await _stacks.GetAllAsync(ct))
            .Where(s => (!string.IsNullOrWhiteSpace(s.AppMetaJson) || !string.IsNullOrWhiteSpace(s.Icon)) && (scope <= 0 || s.EnvironmentId == scope) && envById.ContainsKey(s.EnvironmentId))
            .ToList();
        if (managed.Count == 0)
        {
            return new List<AppTile>();
        }

        var containersByEnv = new Dictionary<long, IReadOnlyList<DockerContainer>?>();
        var envIds = managed.Select(s => s.EnvironmentId).Distinct()
            .Where(id => envById.TryGetValue(id, out var e) && e.IsEnabled);

        // The list the dashboard reads too: the last one while a new one is taken, so the tiles do not wait for every host.
        var scans = envIds.Select(async id => (id, await _readings.KnownContainersAsync(envById[id], ct)));

        foreach (var (id, list) in await Task.WhenAll(scans))
        {
            containersByEnv[id] = list;
        }

        var tiles = new List<AppTile>();
        foreach (var stack in managed)
        {
            // The icon chosen in MatDock wins over the compose file's.
            var meta = AppMetadataParser.FromJson(AppMetadataParser.WithIcon(stack.AppMetaJson, stack.Icon));
            if (meta is null || meta.IsEmpty)
            {
                continue;
            }

            var env = envById.TryGetValue(stack.EnvironmentId, out var e) ? e : null;
            var host = env is not null ? OpenUrls.PortLinkHost(env) : null;
            var known = containersByEnv.GetValueOrDefault(stack.EnvironmentId);
            var containers = (known ?? []).Where(c => string.Equals(c.Project, stack.Name, StringComparison.OrdinalIgnoreCase)).ToList();

            var port = AppView.PrimaryPort(containers);
            var over = containers.Select(c => c.OpenUrlOverride).FirstOrDefault(o => !string.IsNullOrWhiteSpace(o));
            var open = AppView.OpenHref(meta, over, env?.BaseUrl, host, port);

            tiles.Add(new AppTile(
                stack.Name,
                string.IsNullOrWhiteSpace(meta.Name) ? stack.Name : meta.Name!,
                meta, env?.Name ?? $"#{stack.EnvironmentId}", stack.EnvironmentId,
                host, port, open,
                known is null ? StatusView.Stack(0, 0, known: false) : StackHome.Status(containers), containers.Count(c => c.IsRunning)));
        }

        return tiles
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
