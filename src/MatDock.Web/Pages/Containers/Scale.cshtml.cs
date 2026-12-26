using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Stacks;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Containers;

/// <summary>How many containers a service of a managed stack has (admins only, like the service actions of <see cref="StackModel"/>).</summary>
public class ScaleModel(ContainerService containers, EnvironmentService environments, StackService stacks) : PageModel
{
    [BindProperty(SupportsGet = true)] public long EnvId { get; set; }
    [BindProperty(SupportsGet = true)] public string Project { get; set; } = string.Empty;
    [BindProperty(SupportsGet = true)] public string Service { get; set; } = string.Empty;

    /// <summary>The number of containers; filled with the present one.</summary>
    [BindProperty] public int? Replicas { get; set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await FindAsync() is not { } found)
        {
            return NotFound();
        }

        Replicas = (await containers.ListByProjectAsync(found.Env, Project, HttpContext.RequestAborted)).Count(c => c.Service == Service);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (await FindAsync() is not { } found)
        {
            return NotFound();
        }

        if (Replicas is not { } replicas)
        {
            ModelState.AddModelError(nameof(Replicas), "Enter a number.");
        }
        else if (ModelState.IsValid)
        {
            var (ok, message) = await stacks.ServiceActionAsync(found.Stack.Id, Service, StackCommands.ServiceAction.Scale, replicas, HttpContext.RequestAborted);
            if (ok)
            {
                StatusMessage = $"{Service} runs with {Ui.Count(replicas, "container")}.";
                IsError = false;
                return RedirectToPage("Stack", new { envId = EnvId, project = Project });
            }

            ModelState.AddModelError(nameof(Replicas), message);
        }

        return Page();
    }

    private async Task<(DockerEnvironment Env, Stack Stack)?> FindAsync()
        => await environments.GetAsync(EnvId, HttpContext.RequestAborted) is { IsEnabled: true } env
           && StackCommands.IsValidServiceName(Service)
           && await stacks.GetByNameAsync(env.Id, Project, HttpContext.RequestAborted) is { } stack
            ? (env, stack) : null;
}
