using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Networks;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;

namespace MatDock.Web.Pages.Networks;

public class IndexModel : PageModel
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly EnvironmentService _environmentService;
    private readonly IEnvironmentConnectionService _connectionService;
    private readonly NetworkInventory _inventory;
    private readonly IMemoryCache _cache;

    public IndexModel(EnvironmentService environmentService, IEnvironmentConnectionService connectionService, NetworkInventory inventory, IMemoryCache cache)
    {
        _inventory = inventory;
        _environmentService = environmentService;
        _connectionService = connectionService;
        _cache = cache;
    }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    /// <summary>used or unused.</summary>
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }

    [BindProperty(SupportsGet = true)] public long EnvId { get; set; }
    [BindProperty(SupportsGet = true)] public bool Refresh { get; set; }

    public List<DockerEnvironment> Environments { get; private set; } = new();
    public List<NetworkRow> Rows { get; private set; } = new();
    public List<HostError> Errors { get; private set; } = new();

    public ToolbarModel Toolbar { get; private set; } = null!;

    public sealed record NetworkRow(DockerEnvironment Environment, NetworkInfo Network)
    {
        public DateTime? CreatedAt { get; } = UserClock.DockerTime(Network.CreatedAt);

        public IReadOnlyList<string> UsedBy { get; } = Network.Containers.Select(c => c.Name).ToList();
    }

    private sealed record CachedNetworks(IReadOnlyList<NetworkInfo> Networks, string? Error);

    private static readonly IReadOnlyList<SortChoice<NetworkRow>> SortChoices = ListView.Sorts<NetworkRow>(
        ("Name", r => r.Network.Name),
        ("Containers", r => r.UsedBy.Count),
        ("Created", r => r.CreatedAt));

    public async Task OnGetAsync() => await LoadAsync();

    /// <summary>Deletes the ticked networks (admins); docker refuses a predefined one and one a container is connected to.</summary>
    public async Task<IActionResult> OnPostBulkAsync(string? bulkAction, List<string>? ids)
    {
        if (!User.IsInRole(nameof(UserRole.Admin)) || bulkAction != "Remove")
        {
            return Forbid();
        }

        var ct = HttpContext.RequestAborted;
        var environments = (await _environmentService.GetEnabledAsync(ct)).ToDictionary(e => e.Id);
        var results = new List<(string Name, bool Ok, string Message)>();
        foreach (var (envId, name) in Bulk.Parse(ids))
        {
            var (ok, message) = environments.TryGetValue(envId, out var env)
                ? await _connectionService.RemoveNetworkAsync(_environmentService.BuildSettings(env), name, ct)
                : (false, "environment not available");
            results.Add((name, ok, message));
        }

        (StatusMessage, IsError) = Bulk.Summary("Delete", results);
        return RedirectToPage(new { Refresh = true });
    }

    public async Task<IActionResult> OnPostRemoveAsync(long envId, string name)
    {
        if (!User.IsInRole(nameof(UserRole.Admin)))
        {
            return Forbid();
        }

        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage();
        }

        var (ok, message) = await _connectionService.RemoveNetworkAsync(
            _environmentService.BuildSettings(env), name ?? string.Empty, HttpContext.RequestAborted);
        StatusMessage = message;
        IsError = !ok;
        // Bypass the cache so the removed network disappears immediately.
        return RedirectToPage(new { Refresh = true });
    }

    private async Task LoadAsync()
    {
        EnvId = EnvSelection.Resolve(HttpContext) ?? 0;
        Environments = await _environmentService.GetEnabledAsync(HttpContext.RequestAborted);

        if (EnvId > 0 && Environments.All(e => e.Id != EnvId))
        {
            EnvId = 0;
            EnvSelection.Clear(HttpContext);
        }

        var targets = (EnvId > 0 ? Environments.Where(e => e.Id == EnvId) : Environments).ToList();

        using var gate = new SemaphoreSlim(4);
        var tasks = targets.Select(async env =>
        {
            var cacheKey = $"networks:{env.Id}";
            if (!Refresh && _cache.TryGetValue(cacheKey, out CachedNetworks? cached) && cached is not null)
            {
                return (env, cached);
            }

            await gate.WaitAsync(HttpContext.RequestAborted);
            try
            {
                CachedNetworks entry;
                try
                {
                    entry = new CachedNetworks(await _inventory.ListAsync(env, HttpContext.RequestAborted, certain: true, helpers: false), null);
                }
                catch (Exception ex)
                {
                    entry = new CachedNetworks([], ex.Message);
                }

                _cache.Set(cacheKey, entry, CacheTtl);
                return (env, entry);
            }
            finally
            {
                gate.Release();
            }
        });

        var results = await Task.WhenAll(tasks);

        var rows = new List<NetworkRow>();
        foreach (var (env, entry) in results)
        {
            if (entry.Error is not null)
            {
                Errors.Add(new HostError(env.Id, env.Name, entry.Error));
                continue;
            }

            rows.AddRange(entry.Networks.Select(n => new NetworkRow(env, n)));
        }

        var status = Status?.ToLowerInvariant();
        var matching = rows.Where(r => status switch
        {
            "used" => r.Network.InUse,
            "unused" => !r.Network.InUse && !r.Network.BuiltIn,
            _ => true,
        });

        // Docker's own networks stand last whatever the sort is: nobody looks for them.
        var sort = ListView.Read(Request, SortChoices);
        Rows = ListView.Order(matching.OrderBy(r => r.Network.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Environment.Name, StringComparer.OrdinalIgnoreCase), SortChoices, sort)
            .OrderBy(r => r.Network.BuiltIn)
            .ToList();
        Toolbar = new ToolbarModel(HttpContext)
        {
            Id = "networks",
            Noun = "network",
            Search = Q,
            FilterList = "#network-list",
            Filters = [new("Status", "Status", [new("used", "In use"), new("unused", "Unused")], status)],
            Sorts = ListView.Options(SortChoices),
            Sort = sort,
            Total = rows.Count,
            Matching = Rows.Count,
        };
    }
}
