using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Containers;

public class IndexModel : PageModel
{
    private readonly ContainerService _containerService;
    private readonly EnvironmentService _environmentService;

    public IndexModel(ContainerService containerService, EnvironmentService environmentService)
    {
        _containerService = containerService;
        _environmentService = environmentService;
    }

    /// <summary>The environment shown (null = all): the switcher's, or the one the address names.</summary>
    public long? SelectedEnvId { get; private set; }
    public bool IsAll => SelectedEnvId is null;

    /// <summary>"list" (also when absent) or "gallery". Nullable on purpose: the action forms post no view, and a non-nullable bound
    /// property would make the model state invalid, so every Start/Stop/Restart was answered with "Invalid action".</summary>
    [BindProperty(SupportsGet = true)]
    public string? View { get; set; }

    public bool IsGallery => string.Equals(View, "gallery", StringComparison.OrdinalIgnoreCase);

    /// <summary>The search field; the rows that do not match are hidden in the page (matdock.js).</summary>
    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    /// <summary>running, problems or stopped.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    public ToolbarModel Toolbar { get; private set; } = null!;

    public List<DockerEnvironment> Environments { get; private set; } = new();
    public List<ContainerRow> Rows { get; private set; } = new();
    public List<HostError> Errors { get; private set; } = new();

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    public sealed record ContainerRow(DockerEnvironment Env, DockerContainer Container)
    {
        public StatusView State { get; } = StatusView.Container(Container.State, Container.Status);

        public long? MemBytes { get; } = MatDock.Core.Docker.MemoryText.UsedBytes(Container.MemUsage);
    }

    private static readonly IReadOnlyList<SortChoice<ContainerRow>> SortChoices = ListView.Sorts<ContainerRow>(
        ("Name", "Name", r => r.Container.Name),
        ("Status", "Status", r => r.State.IsProblem ? 0 : r.Container.IsRunning ? 2 : 1),
        ("Cpu", "CPU", r => r.Container.CpuOfHost),
        ("Ram", "RAM", r => r.MemBytes));

    public async Task OnGetAsync()
    {
        SelectedEnvId = EnvSelection.Resolve(HttpContext);
        Environments = await _environmentService.GetEnabledAsync(HttpContext.RequestAborted);

        // Stale selection (env deleted or deactivated): fall back to "all" and clear the cookie.
        if (SelectedEnvId is { } sel && Environments.All(e => e.Id != sel))
        {
            SelectedEnvId = null;
            EnvSelection.Clear(HttpContext);
        }

        var targets = IsAll
            ? Environments
            : Environments.Where(e => e.Id == SelectedEnvId).ToList();

        // Cap concurrent host connections so opening "all" never triggers an SSH auth storm / lockout.
        using var gate = new SemaphoreSlim(4);
        var tasks = targets.Select(async env =>
        {
            await gate.WaitAsync(HttpContext.RequestAborted);
            try
            {
                // Without the ones MatDock itself runs for a moment (HelperContainers).
                IReadOnlyList<DockerContainer> containers = (await _containerService.ListAsync(env, HttpContext.RequestAborted)).Where(c => !c.IsHelper).ToList();
                return (env, containers, error: (string?)null);
            }
            catch (Exception ex)
            {
                return (env, containers: (IReadOnlyList<DockerContainer>)Array.Empty<DockerContainer>(), error: (string?)ex.Message);
            }
            finally
            {
                gate.Release();
            }
        });

        var results = await Task.WhenAll(tasks);
        var all = results.SelectMany(r => r.containers.Select(c => new ContainerRow(r.env, c))).ToList();
        var sort = ListView.Read(Request, SortChoices);
        Rows = ListView.Order(all.Where(Matches).OrderBy(r => r.Container.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Env.Name, StringComparer.OrdinalIgnoreCase), SortChoices, sort).ToList();
        Errors = results.Where(r => r.error is not null).Select(r => new HostError(r.env.Id, r.env.Name, r.error!)).ToList();
        StoppedCount = all.Count(r => r.Container.IsStopped);
        Toolbar = new ToolbarModel(HttpContext)
        {
            Id = "containers",
            Noun = "container",
            Search = Q,
            FilterList = "#live-containers",
            Filters = [new("Status", "Status", [new("running", "Running"), new("problems", "Problems"), new("stopped", "Stopped")], Status?.ToLowerInvariant())],
            Sorts = ListView.Options(SortChoices),
            Sort = sort,
            View = IsGallery ? "gallery" : "list",
            Total = all.Count,
            Matching = Rows.Count,
            Live = 20,
        };
        if (all.Count(r => r.State.IsProblem) is > 0 and var problems && !string.Equals(Status, "problems", StringComparison.OrdinalIgnoreCase))
        {
            Toolbar.Notice = (Ui.Count(problems, "problem"), Toolbar.UrlWith("Status", "problems"));
        }
    }

    private bool Matches(ContainerRow r) => Status?.ToLowerInvariant() switch
    {
        "running" => r.Container.IsRunning,
        "problems" => r.State.IsProblem,
        "stopped" => r.Container.IsStopped,
        _ => true,
    };

    /// <summary>How many containers of the shown environments are stopped (exited, created or dead; a paused one is not).</summary>
    public int StoppedCount { get; private set; }

    /// <summary>Removes one container (admins only); its anonymous volumes go too.</summary>
    public async Task<IActionResult> OnPostRemoveAsync(long envId, string id, string? name = null)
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
            return RedirectToPage();
        }

        var (ok, message) = await _containerService.RemoveAsync(env, id, force: false, volumes: true, HttpContext.RequestAborted);
        StatusMessage = $"Remove {(string.IsNullOrWhiteSpace(name) ? id : name)}: {message}";
        IsError = !ok;
        return RedirectToPage();
    }

    /// <summary>Removes the stopped containers of the chosen environment, or of every environment shown when "All" is chosen (admins only).</summary>
    public async Task<IActionResult> OnPostPruneAsync()
    {
        if (!User.IsInRole(nameof(UserRole.Admin)))
        {
            return Forbid();
        }

        var selected = EnvSelection.Current(HttpContext);
        var targets = (await _environmentService.GetEnabledAsync(HttpContext.RequestAborted))
            .Where(e => selected is null || e.Id == selected)
            .ToList();
        var lines = new List<string>();
        var failed = false;
        foreach (var env in targets)
        {
            var (ok, message) = await _containerService.PruneStoppedAsync(env, HttpContext.RequestAborted);
            failed |= !ok;
            lines.Add(targets.Count > 1 ? $"{env.Name}: {message}" : message);
        }

        StatusMessage = lines.Count == 0 ? "No environment." : string.Join(" ", lines);
        IsError = failed;
        return RedirectToPage();
    }

    /// <summary>Starts, stops or restarts the ticked containers, or removes them (admins; a running one is refused by docker and named in the answer).</summary>
    public async Task<IActionResult> OnPostBulkAsync(string? bulkAction, List<string>? ids)
    {
        var remove = bulkAction == "Remove";
        if (remove && !User.IsInRole(nameof(UserRole.Admin)))
        {
            return Forbid();
        }

        ContainerAction? action = !remove && Enum.TryParse<ContainerAction>(bulkAction, out var a) && a is ContainerAction.Start or ContainerAction.Stop or ContainerAction.Restart
            ? a
            : null;
        if (!remove && action is null)
        {
            StatusMessage = "Unknown action.";
            IsError = true;
            return RedirectToPage();
        }

        var ct = HttpContext.RequestAborted;
        var environments = (await _environmentService.GetEnabledAsync(ct)).ToDictionary(e => e.Id);
        var results = new List<(string Name, bool Ok, string Message)>();
        foreach (var (envId, name) in Bulk.Parse(ids))
        {
            if (!environments.TryGetValue(envId, out var env))
            {
                results.Add((name, false, "environment not available"));
                continue;
            }

            var (ok, message) = remove
                ? await _containerService.RemoveAsync(env, name, force: false, volumes: true, ct)
                : await _containerService.ActionAsync(env, name, action!.Value, ct);
            results.Add((name, ok, message));
        }

        (StatusMessage, IsError) = Bulk.Summary(remove ? "Remove" : action!.Value.ToString(), results);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostActionAsync(long envId, string id, ContainerAction action, string? name = null)
    {
        if (!ModelState.IsValid)
        {
            StatusMessage = "Invalid action.";
            IsError = true;
            return RedirectToPage();
        }

        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage();
        }

        var (ok, message) = await _containerService.ActionAsync(env, id, action, HttpContext.RequestAborted);
        StatusMessage = $"{action} {(string.IsNullOrWhiteSpace(name) ? id : name)}: {message}";
        IsError = !ok;
        return RedirectToPage();
    }
}
