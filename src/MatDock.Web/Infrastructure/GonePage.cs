using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Infrastructure;

/// <summary>A link to something that was deleted: back to its list, which says so instead of just appearing.</summary>
public static class GonePage
{
    /// <summary><paramref name="what"/>: "stack", "schedule" …; shown as "This stack no longer exists."</summary>
    public static IActionResult Gone(this PageModel page, string what, string list = "Index")
    {
        page.TempData["StatusMessage"] = $"This {what} no longer exists.";
        page.TempData["IsError"] = true;
        // A page with a [TempData] IsError of its own writes that one back at the end of the request, over the line above.
        if (page.GetType().GetProperty("IsError") is { CanWrite: true } own && own.PropertyType == typeof(bool))
        {
            own.SetValue(page, true);
        }

        return page.RedirectToPage(list);
    }
}
