using MatDock.Core.Notifications;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>The notifications by e-mail: to whom, and the server that sends them (fixed when the installation brings one, MatSMTP).</summary>
public class EmailEditModel : PageModel
{
    private readonly NotificationSettingsService _settings;
    private readonly INotificationService _notifications;

    public EmailEditModel(NotificationSettingsService settings, INotificationService notifications)
    {
        _settings = settings;
        _notifications = notifications;
    }

    [BindProperty] public InputModel Input { get; set; } = new();

    public bool HasStoredPassword { get; private set; }

    /// <summary>E-mail is on as it was saved: that is what a test goes through.</summary>
    public bool CanTest { get; private set; }

    /// <summary>MatSMTP, when Mattiverse set it: the server is then fixed (shown, not saved).</summary>
    public MailRelay? Relay => _settings.Relay;

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public sealed class InputModel
    {
        public bool SmtpEnabled { get; set; }
        public string? SmtpHost { get; set; }
        public int SmtpPort { get; set; } = 587;
        public bool SmtpUseTls { get; set; } = true;
        public string? SmtpUsername { get; set; }
        public string? SmtpPassword { get; set; }
        public string? SmtpFrom { get; set; }
        public string? SmtpTo { get; set; }
    }

    public async Task OnGetAsync()
    {
        var s = await _settings.GetAsync(HttpContext.RequestAborted);
        HasStoredPassword = !string.IsNullOrEmpty(s.EncryptedSmtpPassword);
        CanTest = s.SmtpEnabled;
        Input = new InputModel
        {
            SmtpEnabled = s.SmtpEnabled, SmtpHost = s.SmtpHost, SmtpPort = s.SmtpPort, SmtpUseTls = s.SmtpUseTls, SmtpUsername = s.SmtpUsername,
            SmtpFrom = s.SmtpFrom, SmtpTo = s.SmtpTo,
        };
    }

    public async Task<IActionResult> OnPostSaveAsync()
    {
        var stored = await _settings.GetAsync(HttpContext.RequestAborted);
        var input = NotificationSettingsInput.From(stored);
        input.SmtpEnabled = Input.SmtpEnabled;
        // The fields of a switched-off e-mail are hidden and not posted: what is stored stays for the day it is switched on again.
        if (Input.SmtpEnabled)
        {
            input.SmtpTo = Input.SmtpTo;
            if (Relay is null)
            {
                (input.SmtpHost, input.SmtpPort, input.SmtpUseTls) = (Input.SmtpHost, Input.SmtpPort, Input.SmtpUseTls);
                (input.SmtpUsername, input.SmtpPassword, input.SmtpFrom) = (Input.SmtpUsername, Input.SmtpPassword, Input.SmtpFrom);
                Require(Input.SmtpHost, nameof(Input.SmtpHost), "Enter the mail server.");
                Require(Input.SmtpFrom, nameof(Input.SmtpFrom), "Enter the sender.");
            }

            Require(Input.SmtpTo, nameof(Input.SmtpTo), "Enter who gets the mails.");
        }

        if (!ModelState.IsValid)
        {
            HasStoredPassword = !string.IsNullOrEmpty(stored.EncryptedSmtpPassword);
            CanTest = stored.SmtpEnabled;
            return Page();
        }

        await _settings.UpdateAsync(input, HttpContext.RequestAborted);
        StatusMessage = "E-mail saved.";
        return RedirectToPage("/Settings/Notifications");

        void Require(string? value, string field, string message)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                ModelState.AddModelError($"Input.{field}", message);
            }
        }
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        var (ok, message) = await _notifications.SendTestAsync(NotificationTarget.Mail, HttpContext.RequestAborted);
        StatusMessage = message;
        IsError = !ok;
        return RedirectToPage();
    }
}
