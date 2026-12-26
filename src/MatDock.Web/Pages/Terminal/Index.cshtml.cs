using MatDock.Core.Containers;
using MatDock.Core.Environments;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Terminal;

public class IndexModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly HostReadings _readings;

    public IndexModel(EnvironmentService environmentService, HostReadings readings)
    {
        _environmentService = environmentService;
        _readings = readings;
    }

    public long EnvId { get; private set; }
    public string? Container { get; private set; }

    /// <summary>The name of the container or the host, for the heading.</summary>
    public string Name { get; private set; } = string.Empty;

    public async Task<IActionResult> OnGetAsync(long envId, string? container, string? containerName)
    {
        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            return RedirectToPage("/Environments/Index");
        }

        // A container id is validated the same way the endpoint validates it; reject malformed values.
        if (!string.IsNullOrEmpty(container) && !ContainerCommands.IsValidId(container))
        {
            return RedirectToPage("/Environments/Index");
        }

        EnvId = envId;
        Container = string.IsNullOrEmpty(container) ? null : container;
        Name = Container is null ? env.Name
            : !string.IsNullOrEmpty(containerName) ? containerName
            : await _readings.ContainerNameAsync(env, Container, HttpContext.RequestAborted);

        return Page();
    }
}
