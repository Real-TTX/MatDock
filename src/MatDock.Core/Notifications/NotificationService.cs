using System.Net.Http;
using System.Text;
using System.Text.Json;
using MatDock.Core.Entities;
using Microsoft.Extensions.Logging;

namespace MatDock.Core.Notifications;

/// <summary>Where a test goes.</summary>
public enum NotificationTarget
{
    Mail,
    Webhook,
}

public interface INotificationService
{
    /// <summary>Sends a backup result notification via the configured channels (respecting the on-success/on-failure prefs).
    /// <paramref name="title"/> labels the source — a schedule name, "Manual backup: …" or "Bulk backup".</summary>
    Task NotifyBackupResultAsync(string title, string summary, bool success, CancellationToken ct = default);

    /// <summary>Sends a test by e-mail or to the webhook, as they are saved (a channel tests itself, <see cref="NotificationChannelService.TestAsync"/>).</summary>
    Task<(bool Ok, string Message)> SendTestAsync(NotificationTarget target, CancellationToken ct = default);

    /// <summary>Somebody gets the notifications: e-mail, the webhook, a channel or a device is on.</summary>
    Task<bool> ReachesAnyoneAsync(CancellationToken ct = default);

    /// <summary>Sends a generic notification (e.g. a scheduled report or a schedule run result) via all
    /// enabled channels, regardless of the backup success/failure preferences. Best-effort per channel.</summary>
    Task<(bool Ok, string Message)> NotifyAsync(string subject, string body, CancellationToken ct = default);
}

/// <summary>Delivers notifications by e-mail (SMTP) and/or HTTP webhook. Every channel is best-effort.</summary>
public sealed class NotificationService : INotificationService
{
    private readonly NotificationSettingsService _settingsService;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<NotificationService> _logger;
    private readonly NotificationChannelService? _channels;
    private readonly WebPush.WebPushService? _push;

    public NotificationService(NotificationSettingsService settingsService, IHttpClientFactory httpFactory, ILogger<NotificationService> logger,
        NotificationChannelService? channels = null,
        WebPush.WebPushService? push = null)
    {
        _push = push;
        _settingsService = settingsService;
        _httpFactory = httpFactory;
        _logger = logger;
        _channels = channels;
    }

    /// <summary>E-mail, the webhook or one of the channels is on.</summary>
    private async Task<bool> AnyChannelAsync(NotificationSettings s, CancellationToken ct)
        => s.SmtpEnabled || s.WebhookEnabled || (_channels is not null && await _channels.AnyEnabledAsync(ct)) || (_push is not null && await _push.AnyAsync(ct));

    public async Task NotifyBackupResultAsync(string title, string summary, bool success, CancellationToken ct = default)
    {
        var s = await _settingsService.GetAsync(ct);
        if (success ? !s.NotifyOnSuccess : !s.NotifyOnFailure)
        {
            return;
        }

        // Strip CR/LF: a line break would make MailMessage.Subject throw (and silently drop the e-mail).
        var safeName = title.Replace('\r', ' ').Replace('\n', ' ');
        var subject = $"MatDock Backup: {safeName} – {(success ? "OK" : "Error")}";
        await DispatchAsync(s, subject, summary, safeName, success, ct);
    }

    public async Task<bool> ReachesAnyoneAsync(CancellationToken ct = default) => await AnyChannelAsync(await _settingsService.GetAsync(ct), ct);

    public async Task<(bool Ok, string Message)> SendTestAsync(NotificationTarget target, CancellationToken ct = default)
    {
        const string Subject = "MatDock test notification";
        const string Body = "This is a test notification from MatDock.";
        var s = await _settingsService.GetAsync(ct);
        try
        {
            await (target == NotificationTarget.Mail ? SendEmailAsync(s, Subject, Body, ct) : SendWebhookAsync(s, Subject, Body, "Test", success: true, ct));
            return (true, "Test sent.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "The test notification ({Target}) failed.", target);
            return (false, $"The test failed: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> NotifyAsync(string subject, string body, CancellationToken ct = default)
    {
        var s = await _settingsService.GetAsync(ct);
        if (!await AnyChannelAsync(s, ct))
        {
            return (false, "No notification channel enabled (e-mail, webhook and the channels are off).");
        }

        var safeSubject = subject.Replace('\r', ' ').Replace('\n', ' ');
        var errors = await DispatchAsync(s, safeSubject, body, safeSubject, success: true, ct);
        return errors.Count == 0 ? (true, "Notification sent.") : (false, string.Join(" · ", errors));
    }

    private async Task<List<string>> DispatchAsync(NotificationSettings s, string subject, string body, string scheduleName, bool success, CancellationToken ct)
    {
        var errors = new List<string>();

        if (s.SmtpEnabled)
        {
            try { await SendEmailAsync(s, subject, body, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "E-mail notification failed."); errors.Add($"Email: {ex.Message}"); }
        }

        if (s.WebhookEnabled)
        {
            try { await SendWebhookAsync(s, subject, body, scheduleName, success, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Webhook notification failed."); errors.Add($"Webhook: {ex.Message}"); }
        }

        if (_channels is not null)
        {
            errors.AddRange(await _channels.SendAllAsync(subject, body, ct));
        }

        // The devices that switched notifications on (the installed app on a phone).
        if (_push is not null)
        {
            try { errors.AddRange(await _push.SendAllAsync(subject, body, "/", ct)); }
            catch (Exception ex) { _logger.LogWarning(ex, "Push notification failed."); errors.Add($"Push: {ex.Message}"); }
        }

        return errors;
    }

    private async Task SendEmailAsync(NotificationSettings s, string subject, string body, CancellationToken ct)
    {
        var mail = MailServer.Compose(s, _settingsService.DecryptPassword(s), _settingsService.Relay);
        if (string.IsNullOrWhiteSpace(mail.Host) || string.IsNullOrWhiteSpace(mail.From) || string.IsNullOrWhiteSpace(s.SmtpTo))
        {
            throw new InvalidOperationException("SMTP is incompletely configured (host, sender and recipients are required).");
        }

        var message = new MimeKit.MimeMessage();
        message.From.Add(MimeKit.MailboxAddress.Parse(mail.From.Trim()));
        foreach (var to in s.SmtpTo.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (MimeKit.MailboxAddress.TryParse(to, out var address))
            {
                message.To.Add(address);
            }
        }

        if (message.To.Count == 0)
        {
            throw new InvalidOperationException("No valid recipient.");
        }

        message.Subject = subject;
        message.Body = new MimeKit.TextPart("plain") { Text = body };

        using var client = new MailKit.Net.Smtp.SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(mail.Host.Trim(), mail.Port, mail.SocketOptions, ct);
        if (mail.Username is not null)
        {
            await client.AuthenticateAsync(mail.Username, mail.Password ?? string.Empty, ct);
        }

        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
    }

    private async Task SendWebhookAsync(NotificationSettings s, string subject, string body, string scheduleName, bool success, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.WebhookUrl)
            || !Uri.TryCreate(s.WebhookUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("Invalid webhook URL (http/https expected).");
        }

        var payload = JsonSerializer.Serialize(new
        {
            source = "MatDock",
            title = scheduleName,
            schedule = scheduleName, // kept for backward compatibility with existing webhook consumers
            success,
            subject,
            message = body,
            timestamp = DateTime.UtcNow
        });

        using var http = _httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(15);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(uri, content, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
        }
    }
}
