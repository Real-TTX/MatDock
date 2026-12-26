using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;

namespace MatDock.Web.Pages.Environments;

public class IndexModel : PageModel
{
    private const int PageSize = 15;

    private static readonly IReadOnlyList<SortChoice<DockerEnvironment>> SortChoices = ListView.Sorts<DockerEnvironment>(
        ("Name", "Name", e => e.Name), ("Host", "Host", e => e.Host), ("Status", "Status", e => (int)e.Status), ("Checked", "Last checked", e => e.LastCheckedAt));

    private readonly EnvironmentService _environmentService;
    private readonly HostReadings _readings;

    public IndexModel(EnvironmentService environmentService, HostReadings readings)
    {
        _environmentService = environmentService;
        _readings = readings;
    }

    [BindProperty(SupportsGet = true)]
    public string View { get; set; } = "list";

    public bool IsGallery => string.Equals(View, "gallery", StringComparison.OrdinalIgnoreCase);

    public ToolbarModel Toolbar { get; private set; } = null!;

    public Dictionary<long, HostStats> Stats { get; } = new();

    /// <summary>How many containers run on each environment, counted like on the dashboard and on its own page; null when not known.</summary>
    public Dictionary<long, int?> Running { get; } = new();

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true, Name = PaginationModel.PageParameter)]
    public int PageNumber { get; set; } = 1;

    public List<DockerEnvironment> Items { get; private set; } = new();
    public PaginationModel Pagination { get; private set; } = new();

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task OnGetAsync()
    {
        var all = await _environmentService.GetAllAsync(HttpContext.RequestAborted);
        IEnumerable<DockerEnvironment> query = all;
        if (!string.IsNullOrWhiteSpace(Status) && Enum.TryParse<EnvironmentStatus>(Status, out var statusFilter))
        {
            query = query.Where(e => e.Status == statusFilter);
        }

        var sort = ListView.Read(Request, SortChoices);
        var list = ListView.Apply(query, Q, SortChoices, sort, e => e.Name, e => e.Host, e => e.Username, e => e.Description);
        Toolbar = new ToolbarModel(HttpContext)
        {
            Id = "environments",
            Noun = "environment",
            Search = Q,
            Filters =
            [
                new("Status", "Status", new[] { EnvironmentStatus.Online, EnvironmentStatus.Offline, EnvironmentStatus.Error, EnvironmentStatus.Unknown }
                    .Select(s => new FilterOption(s.ToString(), StatusView.Environment(new DockerEnvironment { IsEnabled = true, Status = s }).Word)).ToList(), Status),
            ],
            Sorts = ListView.Options(SortChoices),
            Sort = sort,
            View = IsGallery ? "gallery" : "list",
            Total = all.Count,
            Matching = list.Count,
        };
        Pagination = new PaginationModel { Page = PageNumber, PageSize = PageSize, TotalItems = list.Count };
        Pagination.Normalize();
        Items = list
            .Skip((Pagination.Page - 1) * PageSize)
            .Take(PageSize)
            .ToList();

        // Both views show the same info now, so load host stats for either (cached, disabled envs skipped).
        await LoadStatsAsync(Items);
    }

    private async Task LoadStatsAsync(IReadOnlyList<DockerEnvironment> environments)
    {
        // Never open SSH to a deactivated host — its card renders with muted gauges instead. The last reading is shown while a new one is taken.
        var tasks = environments.Where(e => e.IsEnabled).Select(async env =>
        {
            var running = _readings.RunningAsync(env, HttpContext.RequestAborted);
            return (env.Id, await _readings.StatsAsync(env, HttpContext.RequestAborted), await running);
        });
        foreach (var (id, stats, running) in await Task.WhenAll(tasks))
        {
            Stats[id] = stats;
            Running[id] = running;
        }
    }
}
