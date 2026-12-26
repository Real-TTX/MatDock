using System.Globalization;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Containers;

/// <summary>What can be changed of a container while it exists: its name, its limits and its restart policy (admins only).</summary>
public class EditModel(ContainerService containers, EnvironmentService environments) : PageModel
{
    [BindProperty(SupportsGet = true)] public long EnvId { get; set; }
    [BindProperty(SupportsGet = true)] public string Id { get; set; } = string.Empty;

    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Memory { get; set; }
    [BindProperty] public string? Cpus { get; set; }
    [BindProperty] public string? Restart { get; set; }

    /// <summary>The name it has now, for the heading and the way back.</summary>
    public string Current { get; private set; } = string.Empty;

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await FindAsync() is not { } found)
        {
            return await MissingAsync();
        }

        (Name, Memory, Cpus, Restart) = Values(found.Container);
        return Page();
    }

    /// <summary>Saves what differs from what the container has now: Docker is only asked for that.</summary>
    public async Task<IActionResult> OnPostAsync()
    {
        if (await FindAsync() is not { } found)
        {
            return await MissingAsync();
        }

        var ct = HttpContext.RequestAborted;
        var now = Values(found.Container);
        Name = Name?.Trim() ?? string.Empty;
        var (memory, cpus, restart) = (Changed(Memory, now.Memory), Changed(Cpus?.Replace(',', '.'), now.Cpus), Changed(Restart, now.Restart));
        foreach (var (field, value) in new[] { (nameof(Memory), memory), (nameof(Cpus), cpus) })
        {
            // docker update takes a 0 for "as it is", so it would say yes and change nothing.
            if (value is "" or "0")
            {
                ModelState.AddModelError(field, "Docker cannot take a limit away from a container. Enter a higher one.");
            }
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (Name != now.Name)
        {
            var (renamed, message) = await containers.RenameAsync(found.Env, found.Container.Id, Name, ct);
            if (!renamed)
            {
                ModelState.AddModelError(nameof(Name), message);
                return Page();
            }

            Current = Name;
        }

        var update = new ContainerUpdateSpec(memory, cpus, restart);
        if (update != new ContainerUpdateSpec(null, null, null))
        {
            var (updated, message) = await containers.UpdateAsync(found.Env, found.Container.Id, update, ct);
            if (!updated)
            {
                ModelState.AddModelError(string.Empty, message);
                return Page();
            }
        }

        StatusMessage = "Saved.";
        IsError = false;
        return RedirectToPage("ContainerDetail", new { envId = EnvId, id = found.Container.Id });
    }

    /// <summary>Back to the list, which says that the container is gone or why its host could not say.</summary>
    private async Task<IActionResult> MissingAsync()
    {
        if (await environments.GetAsync(EnvId, HttpContext.RequestAborted) is not { IsEnabled: true } env)
        {
            return NotFound();
        }

        if (await containers.WhyUnreadAsync(env, Id, HttpContext.RequestAborted) is not { } problem)
        {
            return this.Gone("container");
        }

        (StatusMessage, IsError) = (problem, true);
        return RedirectToPage("Index");
    }

    private async Task<(DockerEnvironment Env, ContainerInspect Container)?> FindAsync()
    {
        if (await environments.GetAsync(EnvId, HttpContext.RequestAborted) is not { IsEnabled: true } env
            || !ContainerCommands.IsValidId(Id)
            || await containers.InspectAsync(env, Id, HttpContext.RequestAborted) is not { } container)
        {
            return null;
        }

        Current = container.Name;
        return (env, container);
    }

    /// <summary>The present values as the form shows them; no limit is an empty field.</summary>
    private static (string Name, string Memory, string Cpus, string Restart) Values(ContainerInspect c)
        => (c.Name, MemoryText(c.MemoryBytes), c.Cpus > 0 ? c.Cpus.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty, c.RestartPolicy);

    /// <summary>Bytes as Docker takes them (<c>2g</c>, <c>512m</c>).</summary>
    internal static string MemoryText(long bytes)
    {
        const long mb = 1024 * 1024;
        return bytes <= 0 ? string.Empty
            : bytes % (1024 * mb) == 0 ? $"{bytes / (1024 * mb)}g"
            : $"{Math.Max(1, (long)Math.Round(bytes / (double)mb))}m";
    }

    /// <summary>What to send to Docker: null for a value that is as before (no limit is an empty field or a 0).</summary>
    private static string? Changed(string? value, string before)
    {
        value = value?.Trim() ?? string.Empty;
        return value == before || (before.Length == 0 && value == "0") ? null : value;
    }
}
