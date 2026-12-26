using MatDock.Core.Entities;
using MatDock.Core.Security;
using MatDock.Core.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>
/// The named keys of the API, with their last use; a new one is made on its own page (<see cref="ApiKeyEditModel"/>). The keys of the apps people connected (ThixDock) are
/// listed too, with their owner: they are made only by a sign-in, and revoked here or by their owner (Profile → Apps).
/// </summary>
public class ApiKeysModel : PageModel
{
    private readonly ApiKeyService _keys;
    private readonly UserService _users;

    public ApiKeysModel(ApiKeyService keys, UserService users)
    {
        _keys = keys;
        _users = users;
    }

    public IReadOnlyList<ApiKey> Keys { get; private set; } = Array.Empty<ApiKey>();

    /// <summary>The user names of the owners of the keys of devices, by id.</summary>
    public IReadOnlyDictionary<long, string> Owners { get; private set; } = new Dictionary<long, string>();

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public Task OnGetAsync() => LoadAsync();

    public async Task<IActionResult> OnPostRevokeAsync(long id)
    {
        var ok = await _keys.RevokeAsync(id, HttpContext.RequestAborted);
        StatusMessage = ok ? "API key deleted. It no longer works." : "API key not found.";
        IsError = !ok;
        return RedirectToPage();
    }

    private async Task LoadAsync()
    {
        Keys = await _keys.GetAllAsync(HttpContext.RequestAborted);
        if (Keys.Any(k => k.UserId is not null))
        {
            Owners = (await _users.GetAllAsync(HttpContext.RequestAborted)).ToDictionary(u => u.Id, u => u.Username);
        }
    }
}
