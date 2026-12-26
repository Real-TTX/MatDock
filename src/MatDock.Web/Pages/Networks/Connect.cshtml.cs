using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Networks;

/// <summary>Connects a container of the environment to a network (admins only; not to one of Docker's own).</summary>
public class ConnectModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly IEnvironmentConnectionService _connectionService;
    private readonly ContainerService _containerService;

    public ConnectModel(EnvironmentService environmentService, IEnvironmentConnectionService connectionService, ContainerService containerService)
    {
        _environmentService = environmentService;
        _connectionService = connectionService;
        _containerService = containerService;
    }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    [BindProperty(SupportsGet = true)] public long EnvId { get; set; }
    [BindProperty(SupportsGet = true)] public string Network { get; set; } = string.Empty;

    [BindProperty] public string? Container { get; set; }
    [BindProperty] public string? Ip { get; set; }
    [BindProperty] public string? Aliases { get; set; }

    /// <summary>The containers of the environment that are not on the network yet.</summary>
    public IReadOnlyList<DockerContainer> Containers { get; private set; } = [];

    public string DetailUrl => $"/Networks/Detail?envId={EnvId}&network={Uri.EscapeDataString(Network)}";

    public async Task<IActionResult> OnGetAsync()
    {
        if (await EnvironmentAsync() is not { } env)
        {
            return NotFound();
        }

        await LoadAsync(env);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (await EnvironmentAsync() is not { } env)
        {
            return NotFound();
        }

        var (ok, message) = string.IsNullOrWhiteSpace(Container)
            ? (false, "Choose a container.")
            : await _connectionService.ConnectContainerToNetworkAsync(_environmentService.BuildSettings(env), Network, Container, connect: true, HttpContext.RequestAborted,
                string.IsNullOrWhiteSpace(Ip) ? null : Ip.Trim(),
                (Aliases ?? string.Empty).Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (!ok)
        {
            ModelState.AddModelError(string.Empty, message);
            await LoadAsync(env);
            return Page();
        }

        StatusMessage = $"{Container}: {message}";
        IsError = false;
        return Redirect(DetailUrl);
    }

    /// <summary>The environment, when it is there and the network is one a container can be connected to.</summary>
    private async Task<DockerEnvironment?> EnvironmentAsync()
        => string.IsNullOrEmpty(Network) || Network is "bridge" or "host" or "none"
            ? null
            : await _environmentService.GetAsync(EnvId, HttpContext.RequestAborted) is { IsEnabled: true } env ? env : null;

    private async Task LoadAsync(DockerEnvironment env)
    {
        try
        {
            Containers = (await _containerService.ListAsync(env, HttpContext.RequestAborted))
                .Where(c => !c.IsHelper && !c.Networks.Contains(Network, StringComparer.Ordinal))
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ModelState.AddModelError(string.Empty, ex.Message);
        }
    }
}
