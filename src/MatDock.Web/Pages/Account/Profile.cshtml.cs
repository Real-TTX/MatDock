using System.ComponentModel.DataAnnotations;
using MatDock.Core.Devices;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using MatDock.Core.Users;
using MatDock.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Account;

/// <summary>The own account: who it is, the password, and the apps the person connected (ThixDock), which can be disconnected here.</summary>
public class ProfileModel : PageModel
{
    private readonly UserService _userService;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ConnectedAppService _apps;

    public ProfileModel(UserService userService, IPasswordHasher passwordHasher, ConnectedAppService apps)
    {
        _userService = userService;
        _passwordHasher = passwordHasher;
        _apps = apps;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The tab to open: <c>apps</c> for the connected apps (the confirm page of a sign-in links there), else the account.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    public bool AppsActive => string.Equals(Tab, "apps", StringComparison.OrdinalIgnoreCase);

    public string Username { get; private set; } = string.Empty;
    public string DisplayName { get; private set; } = string.Empty;
    public UserRole Role { get; private set; }
    public bool MustChange { get; private set; }
    public string? StatusMessage { get; private set; }
    public bool IsError { get; private set; }

    /// <summary>The apps the person connected and did not disconnect.</summary>
    public IReadOnlyList<ConnectedApp> Apps { get; private set; } = [];

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter your current password.")]
        [DataType(DataType.Password)]
        [Display(Name = "Current password")]
        public string CurrentPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "Please enter a new password.")]
        [MinLength(8, ErrorMessage = "The password must be at least 8 characters.")]
        [DataType(DataType.Password)]
        [Display(Name = "New password")]
        public string NewPassword { get; set; } = string.Empty;

        [DataType(DataType.Password)]
        [Compare(nameof(NewPassword), ErrorMessage = "The passwords do not match.")]
        [Display(Name = "Confirm new password")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        return await LoadAsync() ? Page() : Forbid();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return Forbid();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var userId = User.GetUserId()!.Value;
        var user = await _userService.GetAsync(userId, HttpContext.RequestAborted);
        if (user is null)
        {
            return Forbid();
        }

        if (!_passwordHasher.Verify(Input.CurrentPassword, user.PasswordHash))
        {
            ModelState.AddModelError("Input.CurrentPassword", "The current password is incorrect.");
            return Page();
        }

        await _userService.ChangePasswordAsync(userId, Input.NewPassword, HttpContext.RequestAborted);

        // Re-issue the cookie so the "must change password" flag is cleared immediately.
        user.MustChangePassword = false;
        var token = User.GetSessionToken() ?? string.Empty;
        await HttpContext.SignInAsync(AuthConstants.CookieScheme, PrincipalFactory.Build(user, token));

        StatusMessage = "Password changed successfully.";
        MustChange = false;
        ModelState.Clear();
        Input = new InputModel();
        return Page();
    }

    /// <summary>Disconnects an app of the person: its key stops working at once.</summary>
    public async Task<IActionResult> OnPostDisconnectAsync(long id)
    {
        // the password form is not part of this post
        ModelState.Clear();
        if (User.GetUserId() is not long userId)
        {
            return Forbid();
        }

        var app = await _apps.DisconnectAsync(userId, id, HttpContext.RequestAborted);
        StatusMessage = app is null
            ? "That app is not connected (any more)."
            : $"{app.AppName} on \"{app.DeviceName}\" is disconnected: its key no longer works.";
        IsError = app is null;
        Tab = "apps";
        return await LoadAsync() ? Page() : Forbid();
    }

    private async Task<bool> LoadAsync()
    {
        var userId = User.GetUserId();
        if (userId is null)
        {
            return false;
        }

        var user = await _userService.GetAsync(userId.Value, HttpContext.RequestAborted);
        if (user is null)
        {
            return false;
        }

        Username = user.Username;
        DisplayName = user.DisplayName;
        Role = user.Role;
        MustChange = user.MustChangePassword;
        Apps = await _apps.ListAsync(user.Id, HttpContext.RequestAborted);
        return true;
    }
}
