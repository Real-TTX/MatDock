using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Networks;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Networks;

/// <summary>
/// The networks of the selected environment(s) that can go: those without a container, ticked, and those only stopped containers are on, not ticked (they do
/// not start again without them). What is ticked is deleted by its name, and only while it is still one of them; <c>docker network prune</c> would choose itself.
/// </summary>
public class PruneModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly IEnvironmentConnectionService _connectionService;
    private readonly NetworkInventory _inventory;

    public PruneModel(EnvironmentService environmentService, IEnvironmentConnectionService connectionService, NetworkInventory inventory)
    {
        _inventory = inventory;
        _environmentService = environmentService;
        _connectionService = connectionService;
    }

    /// <summary>Prune scope: null = fall back to the global selection; 0 = all; otherwise a single env.</summary>
    [BindProperty(SupportsGet = true)]
    public long? Env { get; set; }

    public long EnvId { get; private set; }
    public List<DockerEnvironment> Environments { get; private set; } = new();

    /// <summary>The networks no container is on.</summary>
    public List<Candidate> Unused { get; private set; } = new();

    /// <summary>The networks only stopped containers are on.</summary>
    public List<Candidate> OnlyStopped { get; private set; } = new();

    public List<HostError> Errors { get; private set; } = new();
    public List<PruneOutcome>? Results { get; private set; }

    /// <param name="Twin">Another network of the host has the same name (an older Docker allowed it): only the id says which one is meant.</param>
    public sealed record Candidate(DockerEnvironment Environment, NetworkInfo Network, bool Twin)
    {
        public string Key => Twin ? Network.Id : Network.Name;
    }
    public sealed record PruneOutcome(string Environment, bool Success, int Removed, string Detail);

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostAsync(List<string>? ids)
    {
        // Read again: a container may have joined one of them since the page was shown.
        await LoadAsync();
        var offered = Unused.Concat(OnlyStopped).ToList();
        var results = new List<PruneOutcome>();
        foreach (var chosen in Bulk.Parse(ids).GroupBy(c => c.EnvId))
        {
            var removed = 0;
            var problems = new List<string>();
            foreach (var (envId, key) in chosen)
            {
                // By its id too: the twin it was shown with may be gone since.
                if (offered.FirstOrDefault(c => c.Environment.Id == envId && (c.Key == key || c.Network.Id == key)) is not { } network)
                {
                    problems.Add($"{(key.Length > 12 && key.All(char.IsAsciiHexDigitLower) ? key[..12] : key)}: in use now, or gone");
                    continue;
                }

                var name = network.Network.Name;
                var (ok, message) = await _connectionService.RemoveNetworkAsync(_environmentService.BuildSettings(network.Environment), network.Key, HttpContext.RequestAborted);
                if (ok)
                {
                    removed++;
                }
                else
                {
                    problems.Add($"{name}: {message}");
                }
            }

            results.Add(new PruneOutcome(Environments.FirstOrDefault(e => e.Id == chosen.Key)?.Name ?? $"#{chosen.Key}", problems.Count == 0, removed, string.Join(" · ", problems)));
        }

        Results = results;
        return Page();
    }

    private async Task<List<DockerEnvironment>> ResolveTargetsAsync()
    {
        Environments = await _environmentService.GetEnabledAsync(HttpContext.RequestAborted);

        // Explicit ?env / hidden field wins; otherwise the one a link names or the switcher's.
        var scope = Env ?? EnvSelection.Current(HttpContext) ?? 0;
        if (scope > 0 && Environments.All(e => e.Id != scope))
        {
            scope = 0;
        }

        EnvId = scope;
        return (scope > 0 ? Environments.Where(e => e.Id == scope) : Environments).ToList();
    }

    private async Task LoadAsync()
    {
        var targets = await ResolveTargetsAsync();

        using var gate = new SemaphoreSlim(4);
        var tasks = targets.Select(async env =>
        {
            await gate.WaitAsync(HttpContext.RequestAborted);
            try
            {
                try
                {
                    return (env, networks: await _inventory.ListAsync(env, HttpContext.RequestAborted, certain: true, helpers: false), error: (string?)null);
                }
                catch (Exception ex)
                {
                    return (env, networks: (IReadOnlyList<NetworkInfo>)[], error: (string?)ex.Message);
                }
            }
            finally
            {
                gate.Release();
            }
        });

        var results = await Task.WhenAll(tasks);

        Errors = results.Where(r => r.error is not null).Select(r => new HostError(r.env.Id, r.env.Name, r.error!)).ToList();
        var candidates = results
            .SelectMany(r => r.networks.Where(n => !n.BuiltIn).Select(n => new Candidate(r.env, n, r.networks.Count(o => o.Name == n.Name) > 1)))
            .OrderBy(c => c.Network.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Environment.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Unused = candidates.Where(c => !c.Network.InUse).ToList();
        OnlyStopped = candidates.Where(c => c.Network.OnlyStopped).ToList();
    }
}
