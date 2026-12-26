using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages;

[AllowAnonymous]
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
[IgnoreAntiforgeryToken]
public class ErrorModel : PageModel
{
    public string? RequestId { get; private set; }

    /// <summary>The page that failed, to open it again; none after a form, whose content is gone.</summary>
    public string? RetryUrl { get; private set; }

    public void OnGet()
    {
        RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier;
        RetryUrl = HttpContext.Features.Get<IExceptionHandlerPathFeature>() is { } failed ? failed.Path + Request.QueryString : null;
    }

    public void OnPost() => RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier;
}
