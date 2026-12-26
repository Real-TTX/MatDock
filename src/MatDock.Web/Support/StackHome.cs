using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace MatDock.Web.Support;

/// <summary>The tabs of a stack (<c>_StackTabs</c>): a stack MatDock does not manage (no <paramref name="StackId"/>) has only its containers.</summary>
/// <param name="Active">The tab shown: <see cref="Containers"/>, <see cref="Compose"/>, <see cref="Updates"/> or <see cref="Deploys"/>.</param>
public sealed record StackTabsModel(long? StackId, long EnvId, string Project, string Active)
{
    public const string Containers = "Containers";
    public const string Compose = "Compose";
    public const string Updates = "Updates";
    public const string Deploys = "Deploys";
}

/// <summary>What the pages of a stack have in common: its name as the heading with its state beside it, its environment below, the way back to the list.</summary>
public sealed class StackHome(HostReadings readings, EnvironmentService environments)
{
    /// <summary>How long a page waits for the state beside the name; a slow host fills it in on the next page.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1.5);

    /// <summary>The address of a stack: its containers.</summary>
    public static string Url(long envId, string project) => $"/Containers/Stack?envId={envId}&project={Uri.EscapeDataString(project)}";

    /// <summary>Fills in the heading of a page of the stack; a page that has read the containers itself passes their <paramref name="status"/>.</summary>
    public async Task HeadAsync(ViewDataDictionary view, HttpContext context, long envId, string project, StatusView? status = null)
    {
        var env = await environments.GetAsync(envId, context.RequestAborted);
        view["Title"] = project;
        view["Sub"] = env?.Name;
        view["HeadingPill"] = status ?? (env is null ? null : await StatusAsync(env, project, context.RequestAborted));
        view["Crumbs"] = new List<(string Text, string? Url)> { context.User.IsInRole(nameof(UserRole.Admin))
            ? ("Stacks", EnvSelection.List(context, "/Stacks", envId))
            : ("Containers", EnvSelection.List(context, "/Containers", envId)) };
    }

    private async Task<StatusView?> StatusAsync(DockerEnvironment env, string project, CancellationToken ct)
    {
        if (!env.IsEnabled || env.Status is EnvironmentStatus.Offline or EnvironmentStatus.Error)
        {
            return StatusView.Stack(0, 0, known: false);
        }

        try
        {
            var containers = await readings.ContainersAsync(env, ct).WaitAsync(Wait, ct);
            // Nothing at all: the host has not answered (yet), so the page says nothing about the stack.
            return containers.Count == 0 ? null : Status(containers.Where(c => c.Project == project).ToList());
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>The state of a stack from its containers.</summary>
    public static StatusView Status(IReadOnlyCollection<DockerContainer> containers)
    {
        var (running, total, stopped) = Count(containers);
        return StatusView.Stack(running, total, stopped: stopped, paused: IsPaused(containers));
    }

    /// <summary>
    /// A stack of which nothing runs, but something is paused: it is not stopped, as Docker goes on with it by <c>unpause</c> and refuses to start it.
    /// </summary>
    public static bool IsPaused(IReadOnlyCollection<DockerContainer> containers) => containers.Any(c => c.IsPaused) && !containers.Any(c => c.IsRunning);

    /// <summary>
    /// How many containers of a stack run, and how many should. One that has done its work and ended well (an init container, exit code 0) does not make
    /// a running stack a partial one; one that failed does. One that somebody stopped is no problem either (<see cref="DockerContainer.WasStopped"/>), but it is counted apart, to be said.
    /// </summary>
    public static (int Running, int Total, int Stopped) Count(IReadOnlyCollection<DockerContainer> containers)
    {
        var running = containers.Count(c => c.IsRunning);
        return running == 0 ? (0, containers.Count, 0)
            : (running, running + containers.Count(c => !c.IsRunning && !c.EndedWell && !c.WasStopped), containers.Count(c => c.WasStopped));
    }
}
