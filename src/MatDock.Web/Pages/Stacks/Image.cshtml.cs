using MatDock.Core.Entities;
using MatDock.Core.Stacks;
using MatDock.Core.Updates;
using MatDock.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Stacks;

/// <summary>The image MatDock runs for one service of a stack instead of the one in the compose file, which stays as it is. Applied by the next update or deploy.</summary>
public class ImageModel(StackService stacks, UpdateCheckCache looks) : PageModel
{
    [BindProperty(SupportsGet = true)] public long Id { get; set; }
    [BindProperty(SupportsGet = true)] public string Service { get; set; } = string.Empty;
    [BindProperty] public string? Image { get; set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public Stack Stack { get; private set; } = null!;

    /// <summary>The image the compose file names.</summary>
    public string ComposeImage { get; private set; } = string.Empty;

    /// <summary>MatDock runs another image than the compose file names: there is a way back.</summary>
    public bool Overridden { get; private set; }

    /// <param name="tag">A newer version to start from (the pill "Newer: 28.5" of the updates).</param>
    public async Task<IActionResult> OnGetAsync(string? tag)
    {
        if (!await LoadAsync())
        {
            return this.Gone("stack");
        }

        Image = ImageOverrides.Of(Stack).TryGetValue(Service, out var over) ? over.Image : ComposeImage;
        if (!string.IsNullOrEmpty(tag))
        {
            Image = ImageRef.WithTag(Image, tag) ?? Image;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(Image) && await LoadAsync())
        {
            ModelState.AddModelError(nameof(Image), "Enter an image.");
            return Page();
        }

        return await SetAsync(Image);
    }

    /// <summary>Back to the image of the compose file.</summary>
    public Task<IActionResult> OnPostResetAsync() => SetAsync(null);

    private async Task<IActionResult> SetAsync(string? image)
    {
        if (!await LoadAsync())
        {
            return this.Gone("stack");
        }

        var (ok, message) = await stacks.SetImageOverrideAsync(Id, Service, image, HttpContext.RequestAborted);
        if (!ok)
        {
            ModelState.AddModelError(nameof(Image), message);
            return Page();
        }

        // Another image changes what an update would do: the last look no longer says it.
        looks.Clear(Stack.EnvironmentId, Stack.Name);
        StatusMessage = message;
        IsError = false;
        return RedirectToPage("Update", new { Id });
    }

    /// <summary>Reads the stack and the service in its compose file; false when either is not there.</summary>
    private async Task<bool> LoadAsync()
    {
        if (await stacks.GetAsync(Id, HttpContext.RequestAborted) is not { } stack
            || !ImageOverrides.ComposeImages(stack.ComposeYaml).TryGetValue(Service, out var composeImage))
        {
            return false;
        }

        (Stack, ComposeImage, Overridden) = (stack, composeImage, ImageOverrides.Of(stack).ContainsKey(Service));
        return true;
    }
}
