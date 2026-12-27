using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Web.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Backups;

/// <summary>The files at a backup target, also those another MatDock wrote there; the list of the targets is at <c>/Settings?tab=backup</c>.</summary>
public class TargetsModel : PageModel
{
    private readonly BackupTargetService _targetService;

    public TargetsModel(BackupTargetService targetService) => _targetService = targetService;

    /// <summary>Selected target (0 = local storage).</summary>
    [BindProperty(SupportsGet = true)]
    public long TargetId { get; set; }

    /// <summary>The search text; the page itself filters its rows.</summary>
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    public BackupTarget? Selected { get; private set; }
    public string SelectedName => Selected?.Name ?? "Local (MatDock)";
    public IReadOnlyList<BackupTargetService.TargetArchive> Archives { get; private set; } = Array.Empty<BackupTargetService.TargetArchive>();
    public string? Error { get; private set; }

    public ToolbarModel Toolbar => new(HttpContext)
    {
        Id = "archives", Noun = "archive", Search = Q, FilterList = "#archives", Total = Archives.Count, Matching = Archives.Count,
    };

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task OnGetAsync()
    {
        Selected = TargetId > 0 ? await _targetService.GetAsync(TargetId, HttpContext.RequestAborted) : null;
        if (TargetId > 0 && Selected is null)
        {
            TargetId = 0; // stale selection → local
        }

        var (archives, error) = await _targetService.ListArchivesAsync(Selected, HttpContext.RequestAborted);
        Archives = archives;
        Error = error;
    }

    public async Task<IActionResult> OnPostDeleteAsync(long targetId, string fileName)
    {
        var storageTarget = targetId > 0 ? await _targetService.GetAsync(targetId, HttpContext.RequestAborted) : null;
        try
        {
            await _targetService.DeleteArchiveAsync(storageTarget, fileName, HttpContext.RequestAborted);
            StatusMessage = $"Deleted {fileName}.";
            IsError = false;
        }
        catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            StatusMessage = ex.Message;
            IsError = true;
        }

        return RedirectToPage(new { targetId });
    }

    public async Task<IActionResult> OnGetDownloadAsync(long targetId, string fileName)
    {
        var storageTarget = targetId > 0 ? await _targetService.GetAsync(targetId, HttpContext.RequestAborted) : null;
        var safe = System.IO.Path.GetFileName(fileName);
        Response.ContentType = "application/octet-stream";
        Response.Headers.ContentDisposition = $"attachment; filename=\"{safe}\"";
        try
        {
            await using var source = await _targetService.OpenArchiveAsync(storageTarget, safe, HttpContext.RequestAborted);
            await source.CopyToAsync(Response.Body, HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            if (Response.HasStarted || HttpContext.RequestAborted.IsCancellationRequested)
            {
                HttpContext.Abort(); // half an archive must not look like a whole one
                return new EmptyResult();
            }

            Response.Clear();
            return new ContentResult { StatusCode = StatusCodes.Status502BadGateway, ContentType = "text/plain; charset=utf-8", Content = $"The archive could not be read: {ex.Message}" };
        }

        return new EmptyResult();
    }
}
