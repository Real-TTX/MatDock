using MatDock.Core.Entities;
using MatDock.Core.Templates;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Apps;

public class IndexModel : PageModel
{
    private readonly StackTemplateService _templateService;

    public IndexModel(StackTemplateService templateService)
    {
        _templateService = templateService;
    }

    public List<StackTemplate> Templates { get; private set; } = new();

    /// <summary>The search field, filled from a link; the page itself hides what does not match.</summary>
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task OnGetAsync()
    {
        Templates = await _templateService.GetAllAsync(HttpContext.RequestAborted);
    }
}
