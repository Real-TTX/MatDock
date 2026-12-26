using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Stacks;
using MatDock.Web.Infrastructure;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Environments;

/// <summary>One environment: does it answer and how loaded is it, what runs there, its disk usage, and what its Docker engine says about itself.</summary>
public class DetailModel : PageModel
{
    private readonly EnvironmentService _environments;
    private readonly DockerSystemService _system;
    private readonly IEnvironmentConnectionService _connection;
    private readonly HostReadings _readings;
    private readonly StackService _stacks;
    private readonly MetricsStore _metrics;
    private readonly ILogger<DetailModel> _logger;

    public DetailModel(EnvironmentService environments, DockerSystemService system, IEnvironmentConnectionService connection, HostReadings readings, StackService stacks,
        MetricsStore metrics, ILogger<DetailModel> logger)
    {
        _environments = environments;
        _system = system;
        _connection = connection;
        _readings = readings;
        _stacks = stacks;
        _metrics = metrics;
        _logger = logger;
    }

    [BindProperty(SupportsGet = true)] public long Id { get; set; }

    /// <summary>The range of the usage charts (6h, 24h, 7d, 30d).</summary>
    [BindProperty(SupportsGet = true)] public string? Range { get; set; }

    public DockerEnvironment? Environment { get; private set; }

    /// <summary>What the engine says; null when the host does not answer.</summary>
    public DockerSystemOverview? Overview { get; private set; }
    public string? Error { get; private set; }

    /// <summary>CPU, memory and disk now.</summary>
    public HostStats Stats { get; private set; } = new();

    /// <summary>The readings of the host over <see cref="Range"/>.</summary>
    public MetricCharts Usage { get; private set; } = null!;

    /// <summary>The managed stacks and the compose projects found there.</summary>
    public int Stacks { get; private set; }

    /// <summary>The containers there without MatDock's own short-lived ones, as its list shows them (the engine counts those too).</summary>
    public IReadOnlyList<MatDock.Core.Containers.DockerContainer> Containers { get; private set; } = [];
    public int? Networks { get; private set; }
    public string? Volumes => Overview?.DiskUsage.FirstOrDefault(d => d.Type.Contains("Volume", StringComparison.OrdinalIgnoreCase))?.TotalCount;

    public bool IsAdmin => User.IsAdmin();

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Environment = await _environments.GetAsync(Id, ct);
        if (Environment is null)
        {
            return NotFound();
        }

        var env = Environment;
        var range = MetricsStore.Ranges.ContainsKey(Range ?? string.Empty) ? Range! : "24h";
        Usage = new MetricCharts(await _metrics.GetAsync(env.Id, null, MetricsStore.RangeOf(range), DateTime.UtcNow, ct), range, r => $"/Environments/Detail?id={env.Id}&range={r}", Host: true);
        if (!env.IsEnabled)
        {
            return Page();
        }

        try
        {
            Overview = await _system.GetOverviewAsync(env, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Error = ex.Message;
            return Page();
        }

        // Behind an SSH host or a socket that is there the questions fail one by one instead: without an engine there is nothing to show either.
        if (string.IsNullOrEmpty(Overview.ServerVersion))
        {
            Overview = null;
            Error = env.Status is EnvironmentStatus.Offline or EnvironmentStatus.Error && env.LastCheckMessage is { Length: > 0 } message ? message : "Docker did not answer.";
            return Page();
        }

        var stats = _readings.StatsAsync(env, ct);
        var containers = _readings.ContainersAsync(env, ct);
        var networks = CountNetworksAsync(env);
        Stats = await stats;
        Containers = await containers;
        Networks = await networks;
        Stacks = (await _stacks.GetAllAsync(ct)).Where(s => s.EnvironmentId == env.Id).Select(s => s.Name)
            .Union(Containers.Select(c => c.Project).OfType<string>().Where(p => p.Length > 0), StringComparer.Ordinal).Count();
        return Page();
    }

    /// <summary>Asks the host again and remembers the answer, for a host that did not answer (admins only).</summary>
    public async Task<IActionResult> OnPostTestAsync()
    {
        if (!IsAdmin)
        {
            return Forbid();
        }

        if (await _environments.GetAsync(Id, HttpContext.RequestAborted) is not { IsEnabled: true })
        {
            return NotFound();
        }

        var test = await _environments.TestAndPersistAsync(Id, HttpContext.RequestAborted);
        StatusMessage = test.Message;
        IsError = !test.Success;
        return RedirectToPage(new { Id });
    }

    private async Task<int?> CountNetworksAsync(DockerEnvironment env)
    {
        try
        {
            return (await _connection.ListNetworksWithUsageAsync(_environments.BuildSettings(env), HttpContext.RequestAborted)).Networks.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "The networks of {Environment} could not be counted.", env.Name);
            return null;
        }
    }
}
