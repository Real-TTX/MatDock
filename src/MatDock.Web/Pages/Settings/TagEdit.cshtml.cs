using MatDock.Core.Stacks;
using MatDock.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Settings;

/// <summary>A tag: its name and colour. Renaming it renames it on every stack.</summary>
public class TagEditModel : PageModel
{
    private readonly TagService _tags;

    public TagEditModel(TagService tags) => _tags = tags;

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Color { get; set; }

    public bool IsEdit => Id is > 0;

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (IsEdit)
        {
            if ((await _tags.GetAllAsync(HttpContext.RequestAborted)).FirstOrDefault(t => t.Id == Id) is not { } tag)
            {
                return this.Gone("tag", "/Settings/Tags");
            }

            (Name, Color) = (tag.Name, tag.Color);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var ct = HttpContext.RequestAborted;
        var name = Name?.Trim() ?? string.Empty;
        var all = await _tags.GetAllAsync(ct);
        var tag = IsEdit ? all.FirstOrDefault(t => t.Id == Id) : null;
        if (IsEdit && tag is null)
        {
            return this.Gone("tag", "/Settings/Tags");
        }

        // Both are checked before anything is saved: a name that went through and a colour that did not would be half a save.
        if (!string.IsNullOrEmpty(Color) && !TagService.IsColor(Color))
        {
            ModelState.AddModelError(nameof(Color), "Choose a colour.");
        }

        if (all.Any(t => t.Id != tag?.Id && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ModelState.AddModelError(nameof(Name), $"There is a tag {name} already.");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (tag is not null && tag.Name != name && await _tags.RenameAsync(tag.Id, name, ct) is { Ok: false } renamed)
        {
            ModelState.AddModelError(nameof(Name), renamed.Message);
            return Page();
        }

        var (ok, message) = await _tags.SaveAsync(name, Color, ct);
        if (!ok)
        {
            ModelState.AddModelError(nameof(Name), message);
            return Page();
        }

        StatusMessage = "Tag saved.";
        IsError = false;
        return RedirectToPage("/Settings/Tags");
    }
}
