using MatDock.Core.Entities;
using MatDock.Core.Notifications;
using MatDock.Core.Schedules;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>What MatDock reports (the events and their limits), and where to: e-mail, the webhook and the channels, each on a page of its own.</summary>
public class NotificationsModel : PageModel
{
    private readonly NotificationSettingsService _settingsService;
    private readonly INotificationService _notificationService;
    private readonly NotificationChannelService _channels;
    private readonly ScheduleService _schedules;

    public NotificationsModel(NotificationSettingsService settingsService, INotificationService notificationService, NotificationChannelService channels, ScheduleService schedules)
    {
        _settingsService = settingsService;
        _notificationService = notificationService;
        _channels = channels;
        _schedules = schedules;
    }

    /// <summary>The events of the alerts a notification can be switched on for here (a schedule "Send a notification" each).</summary>
    public static readonly IReadOnlyList<(ScheduleEvent Event, string Label)> AlertEvents =
    [
        (ScheduleEvent.ContainerDied, "A container died with an error"),
        (ScheduleEvent.ContainerUnhealthy, "A container turned unhealthy"),
        (ScheduleEvent.ContainerRestartLoop, "A container is in a restart loop"),
        (ScheduleEvent.HostThreshold, "A host is over a limit"),
        (ScheduleEvent.EnvironmentOffline, "An environment went offline"),
    ];

    /// <summary>A line of "Where to".</summary>
    public sealed record Target(string Href, string Icon, string Name, string? Address, bool Enabled);

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty]
    public AlertInput Alerts { get; set; } = new();

    public IReadOnlyList<Target> Targets { get; private set; } = [];

    /// <summary>A notification reaches someone: one of the targets is on, or a device that switched them on for itself.</summary>
    public bool Reaches { get; private set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public sealed class InputModel
    {
        public bool NotifyOnSuccess { get; set; }
        public bool NotifyOnFailure { get; set; }
    }

    public sealed class AlertInput
    {
        public int? Cpu { get; set; }
        public int? Mem { get; set; }
        public int? Disk { get; set; }
        public int RestartCount { get; set; } = 3;
        public int RestartMinutes { get; set; } = 10;
        public List<ScheduleEvent> Notify { get; set; } = [];
    }

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        var s = await _settingsService.GetAsync(ct);
        Input = new InputModel { NotifyOnSuccess = s.NotifyOnSuccess, NotifyOnFailure = s.NotifyOnFailure };
        var notify = new List<ScheduleEvent>();
        foreach (var (evt, _) in AlertEvents)
        {
            if (await _schedules.NotifiesOnAsync(evt, ct))
            {
                notify.Add(evt);
            }
        }

        Alerts = new AlertInput
        {
            Cpu = s.HostCpuLimit, Mem = s.HostMemLimit, Disk = s.HostDiskLimit,
            RestartCount = s.RestartLoopCount, RestartMinutes = s.RestartLoopMinutes, Notify = notify,
        };
        await LoadTargetsAsync(s);
    }

    /// <summary>Saves what is reported: the results, the limits, and the notification of each event switched on or off.</summary>
    public async Task<IActionResult> OnPostSaveAsync()
    {
        var ct = HttpContext.RequestAborted;
        if (!ModelState.IsValid)
        {
            await LoadTargetsAsync(await _settingsService.GetAsync(ct));
            return Page();
        }

        if (await _settingsService.UpdateAlertsAsync(Alerts.Cpu, Alerts.Mem, Alerts.Disk, Alerts.RestartCount, Alerts.RestartMinutes, ct) is { } problem)
        {
            ModelState.AddModelError(string.Empty, problem);
            await LoadTargetsAsync(await _settingsService.GetAsync(ct));
            return Page();
        }

        foreach (var (evt, _) in AlertEvents)
        {
            await _schedules.SetNotifyOnAsync(evt, Alerts.Notify.Contains(evt), ct);
        }

        var input = NotificationSettingsInput.From(await _settingsService.GetAsync(ct));
        (input.NotifyOnSuccess, input.NotifyOnFailure) = (Input.NotifyOnSuccess, Input.NotifyOnFailure);
        await _settingsService.UpdateAsync(input, ct);
        StatusMessage = "Notifications saved.";
        return RedirectToPage();
    }

    private async Task LoadTargetsAsync(NotificationSettings s)
    {
        var ct = HttpContext.RequestAborted;
        Targets =
        [
            new("/Settings/EmailEdit", "mail", "E-mail", s.SmtpTo, s.SmtpEnabled),
            new("/Settings/WebhookEdit", "globe", "Webhook", s.WebhookUrl is { Length: > 0 } url ? Host(url) : null, s.WebhookEnabled),
            .. (await _channels.GetAllAsync(ct)).Select(c => new Target($"/Settings/ChannelEdit?id={c.Id}", "message-square", c.Name, AddressOf(c), c.Enabled)),
        ];
        Reaches = await _notificationService.ReachesAnyoneAsync(ct);
    }

    /// <summary>The kind of a channel and where it goes, without anything secret (the address of a Discord or Slack webhook is its password).</summary>
    private static string AddressOf(NotificationChannel c)
    {
        var where = c.Type is NotificationChannelType.Telegram or NotificationChannelType.Ntfy or NotificationChannelType.Signal ? c.Target
            : string.IsNullOrEmpty(c.Url) ? null : Host(c.Url);
        return string.IsNullOrEmpty(where) ? c.Type.ToString() : $"{c.Type}, {where}";
    }

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Authority : url;
}
