using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Networks;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Networks;

/// <summary>The network map of one environment: which containers share which networks.</summary>
public class MapModel : PageModel
{
    private readonly EnvironmentService _environments;
    private readonly ContainerService _containers;

    public MapModel(EnvironmentService environments, ContainerService containers)
    {
        _environments = environments;
        _containers = containers;
    }

    public IReadOnlyList<DockerEnvironment> Environments { get; private set; } = [];
    public DockerEnvironment? Environment { get; private set; }
    public NetworkMap? Map { get; private set; }
    public HostError? Error { get; private set; }

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Environments = await _environments.GetEnabledAsync(ct);
        // One environment at a time, chosen on the page: the one its address names or the switcher shows; with "all" there the first that answers.
        var wanted = EnvSelection.Current(HttpContext);
        Environment = Environments.FirstOrDefault(e => e.Id == wanted) ?? Environments.FirstOrDefault(e => e.Status == EnvironmentStatus.Online) ?? Environments.FirstOrDefault();
        if (Environment is null)
        {
            return;
        }

        try
        {
            Map = NetworkMap.Build((await _containers.ListAsync(Environment, ct, includeStats: false)).Where(c => !c.IsHelper).ToList());
        }
        catch (Exception ex)
        {
            Error = new HostError(Environment.Id, Environment.Name, ex.Message);
        }
    }
}
