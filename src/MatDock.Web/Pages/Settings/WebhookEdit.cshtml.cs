using MatDock.Core.Notifications;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>The notifications by a webhook: a JSON POST to an address of one's own.</summary>
public class WebhookEditModel : PageModel
{
    private readonly NotificationSettingsService _settings;
    private readonly INotificationService _notifications;

    public WebhookEditModel(NotificationSettingsService settings, INotificationService notifications)
    {
        _settings = settings;
        _notifications = notifications;
    }

    [BindProperty] public InputModel Input { get; set; } = new();

    /// <summary>The webhook is on as it was saved: that is what a test goes through.</summary>
    public bool CanTest { get; private set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public sealed class InputModel
    {
        public bool Enabled { get; set; }
        public string? Url { get; set; }
    }

    public async Task OnGetAsync()
    {
        var s = await _settings.GetAsync(HttpContext.RequestAborted);
        CanTest = s.WebhookEnabled;
        Input = new InputModel { Enabled = s.WebhookEnabled, Url = s.WebhookUrl };
    }

    public async Task<IActionResult> OnPostSaveAsync()
    {
        var stored = await _settings.GetAsync(HttpContext.RequestAborted);
        var input = NotificationSettingsInput.From(stored);
        input.WebhookEnabled = Input.Enabled;
        // Switched off, the address is hidden and not posted: the stored one stays.
        if (Input.Enabled)
        {
            input.WebhookUrl = Input.Url;
            if (!Uri.TryCreate(Input.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            {
                ModelState.AddModelError("Input.Url", "Enter an address with http:// or https://.");
                CanTest = stored.WebhookEnabled;
                return Page();
            }
        }

        await _settings.UpdateAsync(input, HttpContext.RequestAborted);
        StatusMessage = "Webhook saved.";
        return RedirectToPage("/Settings/Notifications");
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        var (ok, message) = await _notifications.SendTestAsync(NotificationTarget.Webhook, HttpContext.RequestAborted);
        StatusMessage = message;
        IsError = !ok;
        return RedirectToPage();
    }
}
