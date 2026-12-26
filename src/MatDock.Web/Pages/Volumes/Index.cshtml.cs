using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Volumes;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;

namespace MatDock.Web.Pages.Volumes;

public class IndexModel : PageModel
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private readonly EnvironmentService _environmentService;
    private readonly IEnvironmentConnectionService _connectionService;
    private readonly VolumeInventory _inventory;
    private readonly HostReadings _readings;
    private readonly IMemoryCache _cache;

    public IndexModel(
        EnvironmentService environmentService,
        IEnvironmentConnectionService connectionService,
        VolumeInventory inventory,
        HostReadings readings,
        IMemoryCache cache)
    {
        _inventory = inventory;
        _readings = readings;
        _environmentService = environmentService;
        _connectionService = connectionService;
        _cache = cache;
    }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    /// <summary>Usage filter: "" (all), "used", or "unused".</summary>
    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public long EnvId { get; set; }

    /// <summary>Force a fresh query, bypassing the short-lived cache (the "Refresh" button).</summary>
    [BindProperty(SupportsGet = true)]
    public bool Refresh { get; set; }

    public List<DockerEnvironment> Environments { get; private set; } = new();
    public List<VolumeRow> Rows { get; private set; } = new();
    public List<HostError> Errors { get; private set; } = new();

    public ToolbarModel Toolbar { get; private set; } = null!;

    public sealed record VolumeRow(DockerEnvironment Environment, VolumeInfo Volume)
    {
        public DateTime? CreatedAt { get; } = UserClock.DockerTime(Volume.CreatedAt);

        /// <summary>Where its data is: on the host, a share or a folder; the driver of a plugin.</summary>
        public string Kind { get; } = Volume.Settings.Kind switch
        {
            VolumeKind.Local => "Local",
            VolumeKind.Nfs => "NFS",
            VolumeKind.Smb => "SMB",
            VolumeKind.Folder => "Folder",
            _ => Volume.Driver,
        };
    }

    private sealed record CachedVolumes(IReadOnlyList<VolumeInfo> Volumes, string? Error);

    private static readonly IReadOnlyList<SortChoice<VolumeRow>> SortChoices = ListView.Sorts<VolumeRow>(
        ("Name", r => r.Volume.Name),
        ("Size", r => r.Volume.SizeBytes),
        ("Created", r => r.CreatedAt));

    /// <summary>Deletes the ticked volumes (admins); docker refuses one that a container mounts, and it is named in the answer.</summary>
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
            var result = environments.TryGetValue(envId, out var env)
                ? await _connectionService.RemoveVolumesAsync(_environmentService.BuildSettings(env), [name], ct)
                : PruneResult.Fail("environment not available");
            results.Add((name, result.Success, result.Detail));
        }

        (StatusMessage, IsError) = Bulk.Summary("Delete", results);
        return RedirectToPage(new { Refresh = true });
    }

    public async Task OnGetAsync()
    {
        // The environment is chosen globally (sidebar dropdown / cookie); 0 = all.
        EnvId = EnvSelection.Resolve(HttpContext) ?? 0;

        // Deactivated environments are excluded (not queried, not shown in the picker).
        Environments = await _environmentService.GetEnabledAsync(HttpContext.RequestAborted);

        // Stale selection (env deleted or deactivated): fall back to "all" and clear the cookie.
        if (EnvId > 0 && Environments.All(e => e.Id != EnvId))
        {
            EnvId = 0;
            EnvSelection.Clear(HttpContext);
        }

        var targets = (EnvId > 0 ? Environments.Where(e => e.Id == EnvId) : Environments).ToList();

        // Limit concurrent SSH connections so opening the page never triggers an auth storm / lockout.
        using var gate = new SemaphoreSlim(4);
        var tasks = targets.Select(async env =>
        {
            var cacheKey = $"volumes:{env.Id}";
            if (!Refresh && _cache.TryGetValue(cacheKey, out CachedVolumes? cached) && cached is not null)
            {
                return (env, cached);
            }

            await gate.WaitAsync(HttpContext.RequestAborted);
            try
            {
                CachedVolumes entry;
                try
                {
                    entry = new CachedVolumes(await _inventory.ListAsync(env, sizes: false, HttpContext.RequestAborted, helpers: false), null);
                }
                catch (Exception ex)
                {
                    entry = new CachedVolumes([], ex.Message);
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
        var sizes = (await Task.WhenAll(targets.Select(async env => (env.Id, Sizes: await _readings.VolumeSizesAsync(env, HttpContext.RequestAborted)))))
            .ToDictionary(s => s.Id, s => s.Sizes);

        var rows = new List<VolumeRow>();
        foreach (var (env, entry) in results)
        {
            if (entry.Error is not null)
            {
                Errors.Add(new HostError(env.Id, env.Name, entry.Error));
                continue;
            }

            rows.AddRange(entry.Volumes.Select(v => new VolumeRow(env, v with { SizeBytes = sizes[env.Id].GetValueOrDefault(v.Name) })));
        }

        var status = Status?.ToLowerInvariant();
        var matching = rows.Where(r => status switch
        {
            "used" => r.Volume.InUse,
            "unused" => !r.Volume.InUse,
            _ => true,
        });
        var sort = ListView.Read(Request, SortChoices);
        Rows = ListView.Order(matching.OrderBy(r => r.Volume.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Environment.Name, StringComparer.OrdinalIgnoreCase), SortChoices, sort).ToList();
        Toolbar = new ToolbarModel(HttpContext)
        {
            Id = "volumes",
            Noun = "volume",
            Search = Q,
            FilterList = "#volume-list",
            Filters = [new("Status", "Status", [new("used", "In use"), new("unused", "Unused")], status)],
            Sorts = ListView.Options(SortChoices),
            Sort = sort,
            Total = rows.Count,
            Matching = Rows.Count,
        };
    }
}
