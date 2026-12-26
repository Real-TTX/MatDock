using MatDock.Core.Entities;
using MatDock.Core.Users;
using MatDock.Web.Controls;
using MatDock.Web.Infrastructure;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Users;

public class IndexModel : PageModel
{
    private const int PageSize = 15;

    private static readonly IReadOnlyList<SortChoice<User>> SortChoices = ListView.Sorts<User>(
        ("Username", "Username", u => u.Username), ("DisplayName", "Display name", u => u.DisplayName),
        ("Role", "Role", u => (int)u.Role), ("LastLogin", "Last login", u => u.LastLoginAt));

    private readonly UserService _userService;

    public IndexModel(UserService userService)
    {
        _userService = userService;
    }

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true, Name = PaginationModel.PageParameter)]
    public int PageNumber { get; set; } = 1;

    public List<User> Items { get; private set; } = new();

    /// <summary>How many environments each restricted user may use (users not in it see all).</summary>
    public IReadOnlyDictionary<long, int> RestrictedCounts { get; private set; } = new Dictionary<long, int>();
    public PaginationModel Pagination { get; private set; } = new();
    public ToolbarModel Toolbar { get; private set; } = null!;

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task OnGetAsync()
    {
        var all = await _userService.GetAllAsync(HttpContext.RequestAborted);
        RestrictedCounts = await _userService.GetRestrictedCountsAsync(HttpContext.RequestAborted);
        var list = ListView.Apply(all, Q, SortChoices, ListView.Read(Request, SortChoices), u => u.Username, u => u.DisplayName);
        Toolbar = ListView.Toolbar(HttpContext, "user", Q, SortChoices, all.Count, list.Count);
        Pagination = new PaginationModel { Page = PageNumber, PageSize = PageSize, TotalItems = list.Count };
        Pagination.Normalize();
        Items = list.Skip((Pagination.Page - 1) * PageSize).Take(PageSize).ToList();
    }
}
