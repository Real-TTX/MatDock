using MatDock.Core.Devices;
using MatDock.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Account;

/// <summary>
/// The confirm page of the sign-in of a device (the <c>verificationUrl</c> of <c>POST /api/v1/device/start</c>): behind the normal sign-in (also through
/// MatIdentity: the address with its code comes back after it), it shows the code the app shows and the name of the device and asks whether the app may
/// use MatDock as the person. Only an administrator may allow it (its key opens the Docker API of the environments, as much as the terminal); anyone may
/// deny it. Without a code, or with one that waits for nobody, the person types the code (case and dash do not matter). The decision is written into the
/// activity log by <see cref="ActivityPageFilter"/> with the message shown here.
/// </summary>
public class AppLinkModel : PageModel
{
    private const string UnknownCode = "This code is unknown or has expired. Check it, or start the sign-in in the app again.";

    private readonly DeviceSignInService _devices;

    public AppLinkModel(DeviceSignInService devices) => _devices = devices;

    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    /// <summary>The sign-in that waits under <see cref="Code"/>, null when there is none (or it was just decided).</summary>
    public DeviceRequest? Device { get; private set; }

    /// <summary>The person may allow a device (an administrator).</summary>
    public bool CanAllow => User.IsAdmin();

    /// <summary>The device was just allowed: the page says so and points back to the app.</summary>
    public bool Connected { get; private set; }

    public string? StatusMessage { get; private set; }

    public bool IsError { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Device = await _devices.FindAsync(Code, HttpContext.RequestAborted);
        if (Device is null && !string.IsNullOrWhiteSpace(Code))
        {
            ModelState.AddModelError(nameof(Code), UnknownCode);
        }

        return Page();
    }

    public Task<IActionResult> OnPostAllowAsync() => DecideAsync(true);

    public Task<IActionResult> OnPostDenyAsync() => DecideAsync(false);

    private async Task<IActionResult> DecideAsync(bool allow)
    {
        if (User.GetUserId() is not long userId)
        {
            return Challenge();
        }

        var ct = HttpContext.RequestAborted;
        var request = await _devices.FindAsync(Code, ct);
        var decision = request is null ? DeviceDecision.Unknown : await _devices.DecideAsync(userId, Code, allow, ct);
        switch (decision)
        {
            case DeviceDecision.Allowed:
                Connected = true;
                StatusMessage = $"{request!.AppName} on \"{request.DeviceName}\" is connected. You can go back to the app.";
                return Page();

            case DeviceDecision.Denied:
                StatusMessage = $"{request!.AppName} on \"{request.DeviceName}\" was not connected.";
                return Page();

            case DeviceDecision.TooMany:
                Device = request;
                ModelState.AddModelError(string.Empty, $"You have {DeviceSignInService.MaxDevices} connected apps already: disconnect one you no longer use (Profile → Apps).");
                return Page();

            case DeviceDecision.NotAdmin:
                Device = request;
                ModelState.AddModelError(string.Empty, "Only an administrator of MatDock can connect an app: its key opens the Docker API of the environments.");
                return Page();

            default:
                ModelState.AddModelError(nameof(Code), UnknownCode);
                return Page();
        }
    }
}
