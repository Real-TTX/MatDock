using MatDock.Core.Activity;
using MatDock.Core.Entities;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>The activity log: what was done in MatDock, by whom, across all environments.</summary>
public class ActivityModel : PageModel
{
    private const int PageSize = 50;
    private readonly ActivityLogService _activity;

    public ActivityModel(ActivityLogService activity) => _activity = activity;

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public bool Failed { get; set; }
    [BindProperty(SupportsGet = true, Name = PaginationModel.PageParameter)] public int PageNumber { get; set; } = 1;

    public IReadOnlyList<ActivityEntry> Items { get; private set; } = Array.Empty<ActivityEntry>();
    public PaginationModel Pagination { get; private set; } = new();

    public ToolbarModel Toolbar => new(HttpContext)
    {
        Id = "activity",
        Noun = "entry",
        Nouns = "entries",
        Search = Q,
        Filters = [new("Failed", "Result", [new("true", "Failed only")], Failed ? "true" : null)],
        Total = Pagination.TotalItems,
        Matching = Pagination.TotalItems,
    };

    public async Task OnGetAsync()
    {
        // The words of the page are found as well as what is stored ("deleted" finds "Images · Remove").
        var ct = HttpContext.RequestAborted;
        var named = string.IsNullOrWhiteSpace(Q) ? []
            : (await _activity.PageActionsAsync(ct)).Where(a => ActivityView.Words(a, null).Contains(Q.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var (items, total) = await _activity.QueryAsync(Q, Failed, Math.Max(1, PageNumber), PageSize, ct, named);
        Pagination = new PaginationModel { Page = PageNumber, PageSize = PageSize, TotalItems = total };
        Pagination.Normalize();
        // A page beyond the last one (an old link, entries that expired) shows the last one instead of nothing.
        Items = Pagination.Page == Math.Max(1, PageNumber)
            ? items
            : (await _activity.QueryAsync(Q, Failed, Pagination.Page, PageSize, ct, named)).Items;
    }
}
