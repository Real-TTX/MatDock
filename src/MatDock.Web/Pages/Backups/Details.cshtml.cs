using MatDock.Core.Backups;
using MatDock.Core.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Backups;

/// <summary>How the backup of one stack went, step by step: what was stopped, each volume with its size and time, what failed and why.</summary>
public class DetailsModel(BundleBackupService bundles) : PageModel
{
    public StackBackup Backup { get; private set; } = null!;

    public IReadOnlyList<BackupLog.Line> Lines { get; private set; } = [];

    public bool Running => Backup.Status == StackBackupStatus.Running;

    public bool CanRestore => Backup is { Status: StackBackupStatus.Succeeded, ManifestFileName: not null };

    /// <summary>From its first line to its last, once it is over.</summary>
    public string? Took => Running || Lines.Count < 2 ? null : BackupLog.Span(Lines[^1].Utc - Backup.CreateDate);

    public async Task<IActionResult> OnGetAsync(long id)
    {
        if (await bundles.GetBundleAsync(id, HttpContext.RequestAborted) is not { } backup)
        {
            return NotFound();
        }

        Backup = backup;
        Lines = BackupLog.Read(backup.Log);
        return Page();
    }
}
