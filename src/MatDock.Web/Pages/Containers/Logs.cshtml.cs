using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Containers;

public class LogsModel : PageModel
{
    private static readonly int[] Steps = [100, 200, 500, 1000];

    private readonly EnvironmentService _environmentService;
    private readonly HostReadings _readings;

    public LogsModel(EnvironmentService environmentService, HostReadings readings)
    {
        _environmentService = environmentService;
        _readings = readings;
    }

    [BindProperty(SupportsGet = true)]
    public long EnvId { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Id { get; set; } = string.Empty;

    /// <summary>The compose project whose containers are shown together (instead of the one container <see cref="Id"/>).</summary>
    [BindProperty(SupportsGet = true)]
    public string? Stack { get; set; }

    [BindProperty(SupportsGet = true)]
    public int Tail { get; set; } = 200;

    /// <summary>How many lines can be loaded; one that the address asks for is among them.</summary>
    public IEnumerable<int> Tails => Steps.Append(Tail).Distinct().Order();

    public DockerEnvironment? Environment { get; private set; }

    /// <summary>The name of the container or the stack, for the heading.</summary>
    public string Name { get; private set; } = string.Empty;

    public async Task<IActionResult> OnGetAsync()
    {
        Environment = await _environmentService.GetAsync(EnvId, HttpContext.RequestAborted);
        if (Environment is null)
        {
            return NotFound();
        }

        Tail = Tail <= 0 ? 200 : Math.Min(Tail, 5000);
        Name = string.IsNullOrEmpty(Stack) ? await _readings.ContainerNameAsync(Environment, Id, HttpContext.RequestAborted) : Stack;

        // The live log stream is delivered over the /logs/ws WebSocket (docker logs -f).
        return Page();
    }
}
