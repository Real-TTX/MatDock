using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Networks;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Networks;

public class DetailModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly IEnvironmentConnectionService _connectionService;
    private readonly NetworkInventory _inventory;

    public DetailModel(EnvironmentService environmentService, IEnvironmentConnectionService connectionService, NetworkInventory inventory)
    {
        _inventory = inventory;
        _environmentService = environmentService;
        _connectionService = connectionService;
    }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public long EnvId { get; private set; }
    public string NetworkName { get; private set; } = string.Empty;
    public DockerEnvironment? Environment { get; private set; }
    public DockerNetworkDetail? Detail { get; private set; }
    public string? Error { get; private set; }

    /// <summary>Why the network could not be read: the host did not answer, so nobody knows whether it is there.</summary>
    public HostError? Unread { get; private set; }

    /// <summary>The containers on the network, also the stopped ones (those have no address there).</summary>
    public IReadOnlyList<NetworkMember> Members { get; private set; } = [];

    public bool IsPredefined => NetworkName is "bridge" or "host" or "none";

    public async Task<IActionResult> OnGetAsync(long envId, string network)
    {
        EnvId = envId;
        NetworkName = network ?? string.Empty;

        Environment = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (Environment is null || !Environment.IsEnabled)
        {
            return NotFound();
        }

        await LoadAsync(Environment);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(long envId, string network)
    {
        if (!User.IsInRole(nameof(UserRole.Admin)))
        {
            return Forbid();
        }

        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return Redirect(MatDock.Web.Support.EnvSelection.List(HttpContext, "/Networks", envId));
        }

        var (ok, message) = await _connectionService.RemoveNetworkAsync(
            _environmentService.BuildSettings(env), network ?? string.Empty, HttpContext.RequestAborted);

        if (ok)
        {
            StatusMessage = message;
            IsError = false;
            return Redirect(MatDock.Web.Support.EnvSelection.List(HttpContext, "/Networks", envId, refresh: true));
        }

        // Removal failed (e.g. still in use) — stay on the detail page with the error.
        EnvId = envId;
        NetworkName = network ?? string.Empty;
        Environment = env;
        Error = message;
        await LoadAsync(env);
        return Page();
    }

    private async Task LoadAsync(DockerEnvironment env)
    {
        try
        {
            var detail = await _connectionService.InspectNetworkAsync(_environmentService.BuildSettings(env), NetworkName, HttpContext.RequestAborted);
            // The network itself names only the running ones.
            Members = detail is null ? []
                : (await _inventory.GetAsync(env, NetworkName, HttpContext.RequestAborted, helpers: false))?.Containers
                  ?? detail.Containers.Select(c => new NetworkMember(c.Name, null)).ToList();
            Detail = detail;
        }
        catch (Exception ex)
        {
            Unread = new HostError(env.Id, env.Name, ex.Message);
        }
    }

    public async Task<IActionResult> OnPostDisconnectAsync(long envId, string network, string container)
    {
        if (!User.IsInRole(nameof(UserRole.Admin)))
        {
            return Forbid();
        }

        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage(new { envId, network });
        }

        var (ok, message) = await _connectionService.ConnectContainerToNetworkAsync(
            _environmentService.BuildSettings(env), network ?? string.Empty, container ?? string.Empty, connect: false, HttpContext.RequestAborted);
        StatusMessage = message;
        IsError = !ok;
        return RedirectToPage(new { envId, network });
    }
}
