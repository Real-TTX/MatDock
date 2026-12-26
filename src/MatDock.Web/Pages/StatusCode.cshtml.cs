using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages;

/// <summary>
/// An address without a page, or a request MatDock did not take, as a page of the app instead of an empty answer; the status of the request stays
/// (Program.cs runs it for pages only). It says the same whether something never existed or is only not visible to this user.
/// </summary>
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
public class StatusCodeModel : PageModel
{
    public ErrorCard Card { get; private set; } = For(null);

    public void OnGet(int? code) => Card = For(code);

    private static ErrorCard For(int? code)
    {
        var pill = code is { } c ? $"Error {c}" : "Error";
        return code switch
        {
            404 => new(pill, "compass", "Not found", "This page does not exist, or the link no longer works."),
            403 => new(pill, "lock", "Access denied", "You do not have permission to open this page."),
            400 => new(pill, "alert", "Not accepted", "The page was open for too long or sent something incomplete. Go back and try again."),
            429 => new(pill, "clock", "Too many requests", "Wait a minute, then try again."),
            _ => new(pill, "alert", "Something went wrong", "The request could not be processed."),
        };
    }
}
