using MatDock.Core.Backups;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Core.Stacks;
using MatDock.Web.Api;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Containers;

/// <summary>A stack: its containers, what to do with it and the way to its other pages (tabs). Managed by MatDock or only found on the host.</summary>
public class StackModel : PageModel
{
    private readonly ContainerService _containerService;
    private readonly EnvironmentService _environmentService;
    private readonly StackService _stacks;
    private readonly BundleBackupService _bundles;
    private readonly BackupTargetService _targets;
    private readonly OperationRegistry _operations;

    public StackModel(ContainerService containerService, EnvironmentService environmentService, StackService stacks,
        BundleBackupService bundles, BackupTargetService targets, OperationRegistry operations)
    {
        _containerService = containerService;
        _environmentService = environmentService;
        _stacks = stacks;
        _bundles = bundles;
        _targets = targets;
        _operations = operations;
    }

    /// <summary>What an admin does with the whole stack.</summary>
    public enum StackVerb { Start, Stop, Restart, Deploy, Down, Backup, Adopt, Unpause }

    /// <summary>The stack when MatDock manages it (its services can be restarted, recreated and scaled), else null.</summary>
    public Stack? Managed { get; private set; }

    public bool IsAdmin => User.IsInRole(nameof(UserRole.Admin));

    public long EnvId { get; private set; }
    public string Project { get; private set; } = string.Empty;
    public DockerEnvironment? Environment { get; private set; }
    public IReadOnlyList<DockerContainer> Containers { get; private set; } = new List<DockerContainer>();
    public string? Error { get; private set; }

    /// <summary>A deploy started from this page (<c>?op=</c>), followed in the console above the containers.</summary>
    public OperationConsoleModel? Console { get; private set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    /// <summary>What compose said when it failed.</summary>
    [TempData] public string? Output { get; set; }

    public async Task<IActionResult> OnGetAsync(long envId, string project, string? op)
    {
        EnvId = envId;
        Project = project ?? string.Empty;
        Environment = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        Managed = Environment is null ? null : await _stacks.GetByNameAsync(Environment.Id, Project, HttpContext.RequestAborted);
        if (Environment is null || (!Environment.IsEnabled && Managed is null))
        {
            return NotFound();
        }

        if (!Environment.IsEnabled)
        {
            Error = "This environment is disabled.";
            return Page();
        }

        try
        {
            Containers = await _containerService.ListByProjectAsync(Environment, Project, HttpContext.RequestAborted, includeStats: true);
            if (Containers.Count == 0)
            {
                // No containers, or no answer: the list of the host tells (it throws when the host does not answer).
                await _containerService.ListAsync(Environment, HttpContext.RequestAborted, includeStats: false);
                Error = Managed is null ? "This stack has no containers." : null;
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }

        if (IsAdmin && !string.IsNullOrEmpty(op) && _operations.Get(op) is { } started)
        {
            Console = new OperationConsoleModel(started, started.IsFinished ? $"Deploy of {started.Target}" : $"Deploying {started.Target}…", $"deploy-{started.Target}");
        }

        return Page();
    }

    /// <summary>
    /// Starts, unpauses, stops, restarts, deploys, takes down, backs up or adopts the whole stack, as on the list of the stacks (admins only). One that MatDock does not
    /// manage is started and stopped by its project label.
    /// </summary>
    public async Task<IActionResult> OnPostStackAsync(long envId, string project, StackVerb verb)
    {
        if (!IsAdmin)
        {
            return Forbid();
        }

        var ct = HttpContext.RequestAborted;
        project ??= string.Empty;
        var env = await _environmentService.GetAsync(envId, ct);
        if (env is not { IsEnabled: true } || !ModelState.IsValid)
        {
            return Done(!ModelState.IsValid ? "Invalid action." : "Environment not available (disabled or deleted).", ok: false);
        }

        var stack = await _stacks.GetByNameAsync(env.Id, project, ct);
        switch (verb)
        {
            case StackVerb.Deploy when stack is not null:
                var operation = StackOperations.Deploy(_operations, stack.EnvironmentId, stack.Id, stack.Name,
                    new DeployRequest(Trigger: DeployTrigger.Manual, Actor: User.Identity?.Name));
                return RedirectToPage(new { envId, project, op = operation.Id });
            case StackVerb.Down when stack is not null:
                return Ran(await _stacks.DownAsync(stack.Id, ct), "Containers removed.", "Down failed.");
            case StackVerb.Start:
                return Ran(stack is null ? await _stacks.ProjectStartAsync(env, project, ct) : await _stacks.StartAsync(stack.Id, ct), "Stack started.", "Start failed.");
            case StackVerb.Unpause:
                return Ran(await _stacks.UnpauseAsync(env, project, ct), "Stack resumed.", "Unpause failed.");
            case StackVerb.Stop:
                return Ran(stack is null ? await _stacks.ProjectStopAsync(env, project, ct) : await _stacks.StopAsync(stack.Id, ct), "Stack stopped.", "Stop failed.");
            case StackVerb.Restart:
                return Ran(stack is null ? await _stacks.ProjectRestartAsync(env, project, ct) : await _stacks.RestartAsync(stack.Id, ct), "Stack restarted.", "Restart failed.");
            case StackVerb.Backup:
                var target = await _targets.GetDefaultAsync(ct);
                var (saved, said) = await _bundles.BackupStackAsync(env, project, target, stopContainers: false, ct);
                return Done($"{said} → {target?.Name ?? "Local"}", saved);
            case StackVerb.Adopt when stack is null:
                var (adopted, message) = await _stacks.AdoptAsync(env, project, ct);
                return Done(message, adopted);
            default:
                return Done("This stack is not managed by MatDock.", ok: false);
        }

        IActionResult Ran((bool Ok, string Output) result, string worked, string failed)
        {
            // MatDock's own restart says so in the output; the page then waits for MatDock (matdock.js).
            Output = result.Ok ? null : result.Output;
            return Done(result.Ok && result.Output.Contains(SelfHandover.Marker, StringComparison.Ordinal) ? result.Output : result.Ok ? worked : failed, result.Ok);
        }

        IActionResult Done(string message, bool ok)
        {
            StatusMessage = message;
            IsError = !ok;
            return RedirectToPage(new { envId, project });
        }
    }

    /// <summary>Restarts, stops, starts, recreates or scales one service of a managed stack (admins only).</summary>
    public async Task<IActionResult> OnPostServiceAsync(long envId, string project, string service, StackCommands.ServiceAction serviceAction, int replicas = 1)
    {
        if (!IsAdmin)
        {
            return Forbid();
        }

        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        var stack = env is { IsEnabled: true } ? await _stacks.GetByNameAsync(env.Id, project ?? string.Empty, HttpContext.RequestAborted) : null;
        if (stack is null || !ModelState.IsValid)
        {
            StatusMessage = stack is null ? "This stack is not managed by MatDock." : "Invalid action.";
            IsError = true;
            return RedirectToPage(new { envId, project });
        }

        var (ok, message) = await _stacks.ServiceActionAsync(stack.Id, service, serviceAction, replicas, HttpContext.RequestAborted);
        StatusMessage = message;
        IsError = !ok;
        return RedirectToPage(new { envId, project });
    }

    public async Task<IActionResult> OnPostActionAsync(long envId, string project, string id, ContainerAction action, string? name = null)
    {
        if (!ModelState.IsValid)
        {
            StatusMessage = "Invalid action.";
            IsError = true;
            return RedirectToPage(new { envId, project });
        }

        var env = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        if (env is null || !env.IsEnabled)
        {
            StatusMessage = "Environment not available (disabled or deleted).";
            IsError = true;
            return RedirectToPage(new { envId, project });
        }

        var (ok, message) = await _containerService.ActionAsync(env, id, action, HttpContext.RequestAborted);
        StatusMessage = $"{action} {(string.IsNullOrWhiteSpace(name) ? id : name)}: {message}";
        IsError = !ok;
        return RedirectToPage(new { envId, project });
    }
}
