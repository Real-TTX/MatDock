using MatDock.Core.Backups;
using MatDock.Core.Configuration;
using MatDock.Core.Entities;
using MatDock.Core.Git;
using MatDock.Core.Notifications;
using MatDock.Core.Proxies;
using MatDock.Core.Registries;
using MatDock.Core.Schedules;
using MatDock.Core.Security;
using MatDock.Core.Stacks;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>The areas of the settings with what is set up in each; with <c>?tab=backup</c> the backup targets, which belong to the backups.</summary>
public class IndexModel : PageModel
{
    private readonly BackupTargetService _targetService;
    private readonly AppPaths _paths;

    public IndexModel(BackupTargetService targetService, AppPaths paths)
    {
        _targetService = targetService;
        _paths = paths;
    }

    /// <summary>One area of the settings: where it is, and what is set up there in a few words (and when that was).</summary>
    public sealed record Area(string Href, string Icon, string Name, string? Value, DateTime? AtUtc = null);

    public List<Area> Areas { get; private set; } = [];

    [BindProperty(SupportsGet = true)]
    public string Tab { get; set; } = "general";

    public bool IsBackupTab => string.Equals(Tab, "backup", StringComparison.OrdinalIgnoreCase);

    public List<BackupTarget> Targets { get; private set; } = new();
    public string LocalPath => _paths.BackupsPath;
    public bool LocalIsDefault => !Targets.Any(t => t.IsDefault);

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task OnGetAsync()
    {
        if (IsBackupTab)
        {
            Targets = await _targetService.GetAllAsync(HttpContext.RequestAborted);
            return;
        }

        var ct = HttpContext.RequestAborted;
        T Get<T>() where T : notnull => HttpContext.RequestServices.GetRequiredService<T>();
        static string Some(int n, string one, string? many = null) => n == 0 ? "None" : Ui.Count(n, one, many);

        var mail = await Get<NotificationSettingsService>().GetAsync(ct);
        var channels = (await Get<NotificationChannelService>().GetAllAsync(ct)).Count(c => c.Enabled) + (mail.SmtpEnabled ? 1 : 0) + (mail.WebhookEnabled ? 1 : 0);
        var credentials = (await Get<GitCredentialService>().GetAllAsync(ct)).Count;
        var repositories = (await Get<GitRepoService>().GetAllAsync(ct)).Count;
        Areas =
        [
            new("/Settings/Notifications", "bell", "Notifications", Some(channels, "channel")),
            new("/GitCredentials", "git", "Git", credentials + repositories == 0
                ? "None"
                : $"{Ui.Count(credentials, "credential")}, {Ui.Count(repositories, "repository", "repositories")}"),
            new("/Settings/Registries", "registry", "Registries", Some((await Get<RegistryService>().GetAllAsync(ct)).Count, "registry", "registries")),
            new("/Settings/Proxies", "route", "Proxies", Some((await Get<ProxyConnectionService>().GetAllAsync(ct)).Count, "proxy", "proxies")),
            new("/Settings/Tags", "tag", "Tags", Some((await Get<TagService>().GetAllAsync(ct)).Count, "tag")),
            new("/Settings/ApiKeys", "key", "API keys", Some((await Get<ApiKeyService>().GetAllAsync(ct)).Count, "key")),
            SelfBackup(await Get<ScheduleService>().GetAllAsync(ct)),
        ];
    }

    /// <summary>When MatDock was last backed up itself, by a schedule.</summary>
    private static Area SelfBackup(IEnumerable<ScheduledTask> schedules)
    {
        var own = schedules.Where(s => s.Action == ScheduleAction.SelfBackup && s.Enabled).ToList();
        var last = own.Where(s => s.LastRunAt is not null).MaxBy(s => s.LastRunAt);
        var value = own.Count == 0 ? "Not set up" : last is null ? "Not run yet" : last.LastRunOk == false ? "Failed" : null;
        return new("/Settings/SelfBackup", "database", "Backup", value, last?.LastRunAt);
    }

    public async Task<IActionResult> OnPostTestAsync(long id)
    {
        var target = await _targetService.GetAsync(id, HttpContext.RequestAborted);
        if (target is null)
        {
            StatusMessage = "Target not found.";
            IsError = true;
            return RedirectToPage(new { Tab = "backup" });
        }

        var (ok, message) = await _targetService.TestAsync(target, HttpContext.RequestAborted);
        StatusMessage = $"{target.Name}: {message}";
        IsError = !ok;
        return RedirectToPage(new { Tab = "backup" });
    }

    public async Task<IActionResult> OnPostDefaultAsync(long id)
    {
        await _targetService.SetDefaultAsync(id, HttpContext.RequestAborted);
        StatusMessage = "Default target set.";
        return RedirectToPage(new { Tab = "backup" });
    }

    public async Task<IActionResult> OnPostLocalDefaultAsync()
    {
        await _targetService.SetDefaultAsync(null, HttpContext.RequestAborted);
        StatusMessage = "Local storage is now the default.";
        return RedirectToPage(new { Tab = "backup" });
    }
}
