using MatDock.Core.Backups;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Stacks;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;

namespace MatDock.Web.Pages.Stacks;

public class IndexModel : PageModel
{
    private static readonly StringComparison Ic = StringComparison.OrdinalIgnoreCase;

    private readonly StackService _stackService;
    private readonly EnvironmentService _environmentService;
    private readonly ContainerService _containerService;
    private readonly IEnvironmentConnectionService _connectionService;
    private readonly BundleBackupService _bundleService;
    private readonly BackupTargetService _targetService;
    private readonly IMemoryCache _cache;
    private readonly MatDock.Core.Operations.OperationRegistry _operations;
    private readonly TagService _tags;

    public IndexModel(StackService stackService, EnvironmentService environmentService, ContainerService containerService,
        IEnvironmentConnectionService connectionService, BundleBackupService bundleService, BackupTargetService targetService, IMemoryCache cache,
        MatDock.Core.Operations.OperationRegistry operations, TagService tags)
    {
        _tags = tags;
        _operations = operations;
        _stackService = stackService;
        _environmentService = environmentService;
        _containerService = containerService;
        _connectionService = connectionService;
        _bundleService = bundleService;
        _targetService = targetService;
        _cache = cache;
    }

    /// <summary>Globally selected environment (0 = all), from the sidebar dropdown / cookie.</summary>
    public long EnvId { get; private set; }
    public bool IsAll => EnvId <= 0;

    [BindProperty(SupportsGet = true)]
    public string View { get; set; } = "list";

    public bool IsGallery => string.Equals(View, "gallery", Ic);

    public ToolbarModel Toolbar { get; private set; } = null!;

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Type { get; set; }

    /// <summary>Only the stacks with this tag.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Tag { get; set; }

    /// <summary><c>none</c>: only the managed stacks that no stack backup holds (the figure on the page of the backups).</summary>
    [BindProperty(SupportsGet = true)]
    public string? Backup { get; set; }

    /// <summary>The tags of the catalog (their colours) and the ones the stacks of the list carry.</summary>
    public IReadOnlyDictionary<string, string?> TagColors { get; private set; } = new Dictionary<string, string?>();

    /// <summary>A deploy started from this list (<c>?op=</c>), followed in the console above it.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Op { get; set; }

    public MatDock.Web.Support.OperationConsoleModel? Console { get; private set; }

    public List<StackRow> Rows { get; private set; } = new();
    public List<HostError> Errors { get; private set; } = new();

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }
    [TempData] public string? Output { get; set; }

    public sealed record StackRow(
        long? ManagedId, long EnvId, string EnvName, string Name, bool Managed, bool Discovered,
        bool GitBacked, int Running, int Total, DateTime? LastDeployedAt, string? LastStatus,
        IReadOnlyList<DockerContainer> Containers, string? EnvHost, string? AppMetaJson, int VolumeCount = 0,
        string? ManagedBy = null, IReadOnlyList<string>? Tags = null, bool Reached = true, int Stopped = 0)
    {
        public bool IsRunning => Total > 0 && Running == Total;
        public bool IsPartial => Total > 0 && Running > 0 && Running < Total;

        /// <summary>What its containers use together: CPU and RAM as a share of the host, the RAM in bytes; null when none of them reports it.</summary>
        public double? Cpu => Sum(c => c.CpuOfHost);
        public double? Mem => Sum(c => c.MemPercent);
        public long? MemBytes => Sum(c => MatDock.Core.Docker.MemoryText.UsedBytes(c.MemUsage)) is { } bytes ? (long)bytes : null;

        private double? Sum(Func<DockerContainer, double?> value)
            => Containers.Select(value).Where(v => v is not null).ToList() is { Count: > 0 } known ? known.Sum() : null;

        public bool IsPaused => StackHome.IsPaused(Containers);

        public StatusView State => StatusView.Stack(Running, Total, Reached, Stopped, IsPaused);

        /// <summary>Its status for the filter. Stopped is only what has containers of which none runs, as on the dashboard.</summary>
        public string StatusKind => !Reached ? "unknown" : Total == 0 ? "undeployed" : IsRunning ? "running" : IsPartial ? "partial" : IsPaused ? "paused" : "stopped";
    }

    private static readonly IReadOnlyList<SortChoice<StackRow>> SortChoices = ListView.Sorts<StackRow>(
        ("Name", "Name", r => r.Name),
        ("Status", "Status", r => r.IsPartial ? 0 : r.IsRunning ? 2 : 1),
        ("Deployed", "Last deployed", r => r.LastDeployedAt),
        ("Cpu", "CPU", r => r.Cpu),
        ("Ram", "RAM", r => r.MemBytes));

    public async Task OnGetAsync()
    {
        EnvId = EnvSelection.Resolve(HttpContext) ?? 0;
        if (!string.IsNullOrEmpty(Op) && _operations.Get(Op) is { } started)
        {
            Console = new MatDock.Web.Support.OperationConsoleModel(started,
                started.IsFinished ? $"Deploy of {started.Target}" : $"Deploying {started.Target}…", $"deploy-{started.Target}");
        }

        var allEnvs = await _environmentService.GetAllAsync(HttpContext.RequestAborted);
        var envById = allEnvs.ToDictionary(e => e.Id);

        // Stale selection (env deleted or deactivated): fall back to "all" and clear the cookie.
        if (EnvId > 0 && !allEnvs.Any(e => e.Id == EnvId && e.IsEnabled))
        {
            EnvId = 0;
            EnvSelection.Clear(HttpContext);
        }

        var managed = await _stackService.GetAllAsync(HttpContext.RequestAborted);
        if (!IsAll)
        {
            managed = managed.Where(s => s.EnvironmentId == EnvId).ToList();
        }

        // Discover compose projects (running or stopped) on the target hosts — the selected env, or all
        // enabled envs when "all" is chosen (parallel, best-effort; per-env errors surfaced inline).
        var enabled = allEnvs.Where(e => e.IsEnabled && (IsAll || e.Id == EnvId)).ToList();
        var discovered = new Dictionary<(long, string), (int Running, int Total, int Stopped, List<DockerContainer> Containers)>();

        // Cap concurrent host connections so opening "all" never triggers an SSH auth storm / lockout.
        using var gate = new SemaphoreSlim(4);
        var scans = enabled.Select(async env =>
        {
            // The list is kept for 30 s, so paging and filtering do not ask the host each time. The key is of the state after MatDock's last change
            // (HostChanges): right after a stop or a deploy the host is asked again, and the list does not show the stack as it was before.
            var key = MatDock.Core.Execution.HostChanges.Key("stacks:containers", env.Id);
            if (_cache.TryGetValue(key, out IReadOnlyList<DockerContainer>? cached) && cached is not null)
            {
                return (env, cached, error: (string?)null);
            }

            await gate.WaitAsync(HttpContext.RequestAborted);
            try
            {
                var containers = await _containerService.ListAsync(env, HttpContext.RequestAborted, includeStats: true);
                _cache.Set(key, containers, TimeSpan.FromSeconds(30));
                return (env, containers, error: (string?)null);
            }
            catch (Exception ex)
            {
                return (env, (IReadOnlyList<DockerContainer>)Array.Empty<DockerContainer>(), error: ex.Message);
            }
            finally
            {
                gate.Release();
            }
        });
        // Volume counts per environment — started concurrently with the container scan so they never add
        // sequential latency (compose volumes are named "<project>_<vol>"); cached + best-effort.
        using var vgate = new SemaphoreSlim(4);
        var vscans = enabled.Select(async env =>
        {
            var key = $"stacks:vols:{env.Id}";
            if (_cache.TryGetValue(key, out IReadOnlyList<string>? cachedVols) && cachedVols is not null)
            {
                return (env.Id, cachedVols);
            }

            await vgate.WaitAsync(HttpContext.RequestAborted);
            try
            {
                var vols = await _connectionService.ListVolumesAsync(_environmentService.BuildSettings(env), HttpContext.RequestAborted);
                var names = (IReadOnlyList<string>)vols.Select(v => v.Name).ToList();
                _cache.Set(key, names, TimeSpan.FromSeconds(60));
                return (env.Id, names);
            }
            catch
            {
                return (env.Id, (IReadOnlyList<string>)Array.Empty<string>());
            }
            finally
            {
                vgate.Release();
            }
        });
        var volumeTask = Task.WhenAll(vscans);

        var results = await Task.WhenAll(scans);

        var reached = new HashSet<long>();
        foreach (var (env, containers, error) in results)
        {
            if (error is not null)
            {
                Errors.Add(new HostError(env.Id, env.Name, error));
                continue;
            }

            reached.Add(env.Id);
            foreach (var group in containers.Where(c => !string.IsNullOrEmpty(c.Project)).GroupBy(c => c.Project!))
            {
                var (running, total, stopped) = StackHome.Count(group.ToList());
                var ordered = group
                    .OrderByDescending(c => c.IsRunning)
                    .ThenBy(c => c.Service ?? c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                discovered[(env.Id, group.Key)] = (running, total, stopped, ordered);
            }
        }

        // Volume counts per environment — gathered from the scan that ran concurrently with the container scan.
        var volNamesByEnv = new Dictionary<long, IReadOnlyList<string>>();
        foreach (var (envId, names) in await volumeTask)
        {
            volNamesByEnv[envId] = names;
        }

        int VolCount(long envId, string project)
            => volNamesByEnv.TryGetValue(envId, out var names)
                ? names.Count(n => n.Equals(project, StringComparison.Ordinal) || n.StartsWith(project + "_", StringComparison.Ordinal))
                : 0;

        var rows = new List<StackRow>();
        var managedKeys = new HashSet<(long, string)>();
        foreach (var s in managed)
        {
            var key = (s.EnvironmentId, s.Name);
            managedKeys.Add(key);
            var live = discovered.TryGetValue(key, out var d) ? d : default;
            rows.Add(new StackRow(s.Id, s.EnvironmentId, EnvName(envById, s.EnvironmentId), s.Name,
                Managed: true, Discovered: false, GitBacked: s.IsGitBacked,
                live.Running, live.Total, s.LastDeployedAt, s.LastStatus,
                live.Containers ?? (IReadOnlyList<DockerContainer>)Array.Empty<DockerContainer>(),
                HostFor(envById, s.EnvironmentId), MatDock.Core.Apps.AppMetadataParser.WithIcon(s.AppMetaJson, s.Icon), VolCount(s.EnvironmentId, s.Name), s.ManagedBy,
                TagsOf(MatDock.Core.Stacks.TagService.Parse(s.Tags), live.Containers), reached.Contains(s.EnvironmentId), live.Stopped));
        }

        foreach (var ((envId, project), d) in discovered)
        {
            if (managedKeys.Contains((envId, project)))
            {
                continue;
            }

            rows.Add(new StackRow(null, envId, EnvName(envById, envId), project,
                Managed: false, Discovered: true, GitBacked: false, d.Running, d.Total, null, null, d.Containers,
                HostFor(envById, envId), null, VolCount(envId, project), Tags: TagsOf([], d.Containers), Stopped: d.Stopped));
        }

        TotalTags = rows.SelectMany(r => r.Tags ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var count = rows.Count;

        // The filters; the search hides rows in the page (matdock.js).
        if (!string.IsNullOrWhiteSpace(Status))
        {
            rows = rows.Where(r => string.Equals(r.StatusKind, Status, Ic)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(Tag))
        {
            rows = rows.Where(r => r.Tags?.Contains(Tag.Trim(), StringComparer.OrdinalIgnoreCase) == true).ToList();
        }

        if (string.Equals(Backup, "none", Ic))
        {
            var covered = (await _bundleService.GetBundlesAsync(ct: HttpContext.RequestAborted)).Where(b => b.Status == StackBackupStatus.Succeeded)
                .Select(b => (b.EnvironmentId, b.StackName.ToLowerInvariant())).ToHashSet();
            rows = rows.Where(r => r.Managed && envById.ContainsKey(r.EnvId) && !covered.Contains((r.EnvId, r.Name.ToLowerInvariant()))).ToList();
        }

        if (string.Equals(Type, "managed", Ic))
        {
            rows = rows.Where(r => r.Managed).ToList();
        }
        else if (string.Equals(Type, "external", Ic))
        {
            rows = rows.Where(r => r.Discovered).ToList();
        }

        var sort = ListView.Read(Request, SortChoices);
        Rows = ListView.Order(rows.OrderBy(r => r.EnvName, StringComparer.OrdinalIgnoreCase), SortChoices, sort).ToList();
        var filters = new List<FilterField>
        {
            new("Status", "Status", [new("running", "Running"), new("partial", "Partial"), new("paused", "Paused"), new("stopped", "Stopped"),
                new("undeployed", "Not deployed"), new("unknown", "Unknown")], Status),
            new("Type", "Type", [new("managed", "Managed"), new("external", "External")], Type),
            new("Backup", "Backup", [new("none", "Without a backup")], Backup),
        };
        if (TotalTags.Count > 0 || !string.IsNullOrWhiteSpace(Tag))
        {
            filters.Add(new("Tag", "Tag", TotalTags.Select(t => new FilterOption(t, t)).ToList(), TotalTags.FirstOrDefault(t => string.Equals(t, Tag, Ic)) ?? Tag));
        }

        Toolbar = new ToolbarModel(HttpContext)
        {
            Id = "stacks",
            Noun = "stack",
            Search = Q,
            FilterList = "#live-stacks",
            Filters = filters,
            Sorts = ListView.Options(SortChoices),
            Sort = sort,
            View = IsGallery ? "gallery" : "list",
            Total = count,
            Matching = Rows.Count,
        };
        var colors = (await _tags.GetAllAsync(HttpContext.RequestAborted)).ToDictionary(t => t.Name, t => t.Color, StringComparer.OrdinalIgnoreCase);
        foreach (var name in TotalTags)
        {
            colors.TryAdd(name, null);
        }

        TagColors = colors;
    }

    private static string EnvName(IReadOnlyDictionary<long, DockerEnvironment> byId, long id)
        => byId.TryGetValue(id, out var e) ? e.Name : $"#{id}";

    /// <summary>The tags of a stack: its own and those its containers name in their labels.</summary>
    private static IReadOnlyList<string> TagsOf(IReadOnlyList<string> own, IReadOnlyList<DockerContainer>? containers)
        => own.Concat((containers ?? []).SelectMany(c => c.Tags)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Every tag the stacks of the page carry (before the filters), for the tag filter.</summary>
    public IReadOnlyList<string> TotalTags { get; private set; } = [];

    private static string? HostFor(IReadOnlyDictionary<long, DockerEnvironment> byId, long id)
        => byId.TryGetValue(id, out var e) ? MatDock.Web.Support.OpenUrls.PortLinkHost(e) : null;

    /// <summary>Deploys with the stack's own options in the background; the list follows it in its console.</summary>
    public async Task<IActionResult> OnPostDeployAsync(long id)
    {
        var stack = await _stackService.GetAsync(id, HttpContext.RequestAborted);
        if (stack is null)
        {
            StatusMessage = "Stack not found.";
            IsError = true;
            return RedirectToPage();
        }

        var operation = MatDock.Web.Api.StackOperations.Deploy(_operations, stack.EnvironmentId, stack.Id, stack.Name,
            new DeployRequest(Trigger: DeployTrigger.Manual, Actor: User.Identity?.Name));
        return RedirectToPage(new { op = operation.Id });
    }

    public async Task<IActionResult> OnPostDownAsync(long id)
    {
        return Ran(await _stackService.DownAsync(id, HttpContext.RequestAborted), "Containers removed.", "Down failed.");
    }

    public async Task<IActionResult> OnPostStopAsync(long id)
    {
        return Ran(await _stackService.StopAsync(id, HttpContext.RequestAborted), "Stack stopped.", "Stop failed.");
    }

    public async Task<IActionResult> OnPostRestartAsync(long id)
    {
        return Ran(await _stackService.RestartAsync(id, HttpContext.RequestAborted), "Stack restarted.", "Restart failed.");
    }

    public async Task<IActionResult> OnPostStartAsync(long id)
    {
        return Ran(await _stackService.StartAsync(id, HttpContext.RequestAborted), "Stack started.", "Start failed.");
    }

    /// <summary>Goes on with the paused containers of a stack, managed or not.</summary>
    public Task<IActionResult> OnPostUnpauseAsync(long envId, string project) => ProjectActionAsync(envId, project, "unpause");

    public async Task<IActionResult> OnPostAdoptAsync(long envId, string project)
    {
        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage();
        }

        var (ok, message) = await _stackService.AdoptAsync(env, project, HttpContext.RequestAborted);
        StatusMessage = message;
        IsError = !ok;
        return RedirectToPage();
    }

    public Task<IActionResult> OnPostProjectStartAsync(long envId, string project) => ProjectActionAsync(envId, project, "start");
    public Task<IActionResult> OnPostProjectStopAsync(long envId, string project) => ProjectActionAsync(envId, project, "stop");
    public Task<IActionResult> OnPostProjectRestartAsync(long envId, string project) => ProjectActionAsync(envId, project, "restart");

    /// <summary>Lifecycle for a discovered (external) compose project — by project label, no managed record.</summary>
    private async Task<IActionResult> ProjectActionAsync(long envId, string project, string verb)
    {
        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage();
        }

        return Ran(verb switch
        {
            "start" => await _stackService.ProjectStartAsync(env, project, HttpContext.RequestAborted),
            "unpause" => await _stackService.UnpauseAsync(env, project, HttpContext.RequestAborted),
            "stop" => await _stackService.ProjectStopAsync(env, project, HttpContext.RequestAborted),
            _ => await _stackService.ProjectRestartAsync(env, project, HttpContext.RequestAborted),
        }, $"Stack '{project}' {verb switch { "stop" => "stopped", "unpause" => "resumed", _ => verb + "ed" }}.", $"{char.ToUpperInvariant(verb[0])}{verb[1..]} failed.");
    }

    /// <summary>What Docker says is shown when it failed. MatDock's own restart says so in the message, and the page then waits for MatDock (matdock.js).</summary>
    private RedirectToPageResult Ran((bool Ok, string Output) result, string worked, string failed)
    {
        StatusMessage = !result.Ok ? failed : SelfHandover.HandedOver(result.Output) ? result.Output : worked;
        IsError = !result.Ok;
        Output = result.Ok ? null : result.Output;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(long id)
    {
        var deleted = await _stackService.DeleteAsync(id, HttpContext.RequestAborted);
        StatusMessage = deleted ? "Stack removed from MatDock." : "Stack not found.";
        IsError = !deleted;
        return RedirectToPage();
    }

    /// <summary>Full backup of a stack (all volumes + compose + image refs) to the default target.</summary>
    public async Task<IActionResult> OnPostBundleBackupAsync(long envId, string project)
    {
        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage();
        }

        var target = await _targetService.GetDefaultAsync(HttpContext.RequestAborted);
        var (ok, message) = await _bundleService.BackupStackAsync(env, project, target, stopContainers: false, HttpContext.RequestAborted);
        StatusMessage = $"{message} → {(target?.Name ?? "Local")}";
        IsError = !ok;
        return RedirectToPage();
    }

    /// <summary>Start/stop/restart a single container from an expanded stack, staying on the current view.</summary>
    public async Task<IActionResult> OnPostContainerActionAsync(long envId, string id, ContainerAction action, string? name = null)
    {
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
