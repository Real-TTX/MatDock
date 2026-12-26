using System.ComponentModel.DataAnnotations;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>A new key of the API (<c>X-Api-Key</c> or <c>Authorization: Bearer</c> for /api/v1, /metrics and /mcp). It is shown once, on the page that answers.</summary>
public class ApiKeyEditModel : PageModel
{
    private readonly ApiKeyService _keys;

    public ApiKeyEditModel(ApiKeyService keys) => _keys = keys;

    [BindProperty] public InputModel Input { get; set; } = new();

    /// <summary>The key that was just made (never stored, never in TempData).</summary>
    public string? NewKey { get; private set; }

    public sealed class InputModel
    {
        [Required(ErrorMessage = "Enter a name.")] public string? Name { get; set; }
        public ApiKeyScope Scope { get; set; } = ApiKeyScope.Read;

        /// <summary>Empty = never.</summary>
        [Range(1, 3650, ErrorMessage = "Choose when it expires.")] public int? Days { get; set; }
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var expires = Input.Days is { } days ? DateTime.UtcNow.AddDays(days) : (DateTime?)null;
        var (ok, message, key) = await _keys.CreateAsync(Input.Name, Input.Scope, expires, HttpContext.RequestAborted);
        if (!ok)
        {
            ModelState.AddModelError(string.Empty, message);
            return Page();
        }

        // Answered here directly: a redirect would have to carry the key through a cookie.
        NewKey = key;
        return Page();
    }
}
