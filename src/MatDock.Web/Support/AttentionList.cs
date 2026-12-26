using System.Globalization;
using MatDock.Core.Containers;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Stacks;

namespace MatDock.Web.Support;

/// <summary>How much a line of the dashboard's "Needs attention" weighs; the worst stand first.</summary>
public enum AttentionLevel { Error, Warning, Info, Note }

/// <param name="Href">Where the reader sees more or does something about it.</param>
public sealed record AttentionItem(AttentionLevel Level, string Icon, string Title, string? Text, string Href);

/// <summary>An environment as the dashboard read it.</summary>
/// <param name="DiskLimit">The limit of its disk in percent; null when it is not to be watched.</param>
public sealed record AttentionHost(DockerEnvironment Env, HostStats Stats, IReadOnlyList<DockerContainer> Containers, int? DiskLimit);

/// <summary>What the dashboard has read anyway, of the environments the user may see. The runs and updates stay empty for who may not see their pages.</summary>
public sealed record AttentionInput(IReadOnlyList<AttentionHost> Hosts)
{
    /// <summary>The last deploy of each managed stack.</summary>
    public IReadOnlyList<(Stack Stack, StackDeployment Last)> Deploys { get; init; } = [];

    public IReadOnlyList<ScheduledTask> Schedules { get; init; } = [];

    /// <summary>The backups of stacks; only the newest of a stack counts.</summary>
    public IReadOnlyList<StackBackup> Backups { get; init; } = [];

    /// <summary>Volumes whose restore was interrupted and whose data from before is not back yet, with their environment.</summary>
    public IReadOnlyList<(long EnvironmentId, string Volume)> OpenRestores { get; init; } = [];

    public int StackUpdates { get; init; }
    public int HostUpdates { get; init; }

    /// <summary>The reader may open the list of the stacks (administrators); for the others a stopped stack leads to its containers.</summary>
    public bool SeesStacks { get; init; } = true;

    /// <summary>Several environments: every line names its own.</summary>
    public bool NameEnvironments { get; init; }
}

/// <summary>
/// "Is all well?" as a list: what does not run, failed or fills up, the worst first. A stack that is stopped or paused as a whole was so by somebody, so it is
/// a note and no problem, and so is a single container that was, is paused or never started; one that did its work and ended (exit code 0) is nothing at all.
/// </summary>
public static class AttentionList
{
    public static IReadOnlyList<AttentionItem> Build(AttentionInput input)
    {
        var items = new List<AttentionItem>();
        var still = new List<(string Word, string Stack)>();
        var idle = new List<(string Word, DockerEnvironment Env, DockerContainer Container)>();
        string? On(string? text, string environment) => !input.NameEnvironments ? text : text is null ? environment : $"{text} on {environment}";

        foreach (var (env, stats, containers, diskLimit) in input.Hosts)
        {
            if (env.IsEnabled && env.Status is EnvironmentStatus.Offline or EnvironmentStatus.Error)
            {
                items.Add(new(AttentionLevel.Error, "server", $"{env.Name} does not answer", env.LastCheckMessage is { } why ? HostError.Shorten(why) : null, $"/Environments/Detail?id={env.Id}"));
            }

            foreach (var project in containers.GroupBy(c => string.IsNullOrEmpty(c.Project) ? null : c.Project))
            {
                var runs = project.Any(c => c.IsRunning);
                var ill = project.Select(c => (Container: c, Problem: Problem(c, project.Key is null || runs))).Where(p => p.Problem is not null).ToList();
                foreach (var (container, problem) in ill)
                {
                    items.Add(new(AttentionLevel.Error, "box", $"{container.Name} {problem}", On(project.Key, env.Name), Where(env, container)));
                }

                if (project.Key is null || runs)
                {
                    idle.AddRange(project.Where(c => Idle(c) is not null).Select(c => (Idle(c)!, env, c)));
                }

                if (project.Key is not null && !runs && ill.Count == 0 && project.Any(c => c.State != "removing"))
                {
                    still.Add((StackHome.IsPaused(project.ToList()) ? Paused : "stopped", project.Key));
                }
            }

            if (diskLimit is { } limit && stats.DiskTotalBytes is > 0 && stats.DiskPercent >= limit)
            {
                items.Add(new(AttentionLevel.Warning, "hard-drive", $"The disk of {env.Name} is {stats.DiskPercent.ToString("0", CultureInfo.InvariantCulture)}% full",
                    $"{Ui.Size(stats.DiskTotalBytes - stats.DiskUsedBytes)} free", $"/Environments/Detail?id={env.Id}"));
            }
        }

        foreach (var (stack, last) in input.Deploys.Where(d => d.Last.Ok == false))
        {
            items.Add(new(AttentionLevel.Error, "rocket", $"The last deploy of {stack.Name} failed", last.Summary, $"/Stacks/Deploys?id={stack.Id}&show={last.Id}#log"));
        }

        var names = input.Hosts.ToDictionary(h => h.Env.Id, h => h.Env.Name);
        foreach (var (envId, volume) in input.OpenRestores)
        {
            items.Add(new(AttentionLevel.Error, "restore", $"The restore of volume {volume} was interrupted",
                On("MatDock keeps trying to put its data back", names.GetValueOrDefault(envId) ?? $"environment {envId}"), "/Backups"));
        }

        var failed = input.Schedules.Where(s => StatusView.Schedule(s, null).IsProblem).ToList();
        foreach (var schedule in failed)
        {
            items.Add(new(AttentionLevel.Error, "clock", $"The last run of {schedule.Name} failed", schedule.LastStatus, $"/Schedules/Edit?id={schedule.Id}"));
        }

        // A backup of a schedule that is on the list already is not told twice.
        var told = failed.Select(s => (long?)s.Id).ToHashSet();
        foreach (var backup in input.Backups.GroupBy(b => (b.EnvironmentId, b.StackName)).Select(g => g.MaxBy(b => b.CreateDate)!)
                     .Where(b => b.Status == StackBackupStatus.Failed && (b.ScheduledTaskId is null || !told.Contains(b.ScheduledTaskId))))
        {
            items.Add(new(AttentionLevel.Error, "archive", $"The last backup of {backup.StackName} failed", backup.Message, "/Backups"));
        }

        if (input.StackUpdates + input.HostUpdates > 0)
        {
            var what = new List<string>();
            if (input.StackUpdates > 0) { what.Add(Ui.Count(input.StackUpdates, "stack")); }
            if (input.HostUpdates > 0) { what.Add(Ui.Count(input.HostUpdates, "host")); }
            items.Add(new(AttentionLevel.Info, "arrow-up", $"Updates for {string.Join(" and ", what)}", null, "/Updates"));
        }

        foreach (var same in still.GroupBy(s => s.Word).OrderBy(g => g.Key == Paused))
        {
            items.Add(new(AttentionLevel.Note, "layers",
                $"{Ui.Count(same.Count(), "stack")} {(same.Count() == 1 ? "is" : "are")} {same.Key}: {string.Join(", ", same.Select(s => s.Stack).Order(StringComparer.OrdinalIgnoreCase))}",
                null, input.SeesStacks ? $"/Stacks?Status={same.Key}" : same.Key == Paused ? "/Containers" : "/Containers?Status=stopped"));
        }

        foreach (var same in idle.GroupBy(i => i.Word))
        {
            var one = same.Count() == 1 ? same.First() : default;
            items.Add(new(AttentionLevel.Note, "box",
                $"{Ui.Count(same.Count(), "container")} {(same.Count() == 1 ? "is" : "are")} {same.Key}: {string.Join(", ", same.Select(s => s.Container.Name).Order(StringComparer.OrdinalIgnoreCase))}",
                one.Env is null ? null : On(string.IsNullOrEmpty(one.Container.Project) ? null : one.Container.Project, one.Env.Name),
                one.Env is not null ? Where(one.Env, one.Container) : same.Key == Paused ? "/Containers" : "/Containers?Status=stopped"));
        }

        return items.OrderBy(i => i.Level).ToList();
    }

    private const string Paused = "paused";

    /// <summary>
    /// Why a container without a problem does not run; null when it does, or when its work is done. With <see cref="Problem"/> every container that makes
    /// its stack a partial one (<see cref="StackHome.Count"/>) is told.
    /// </summary>
    private static string? Idle(DockerContainer container)
        => container.WasStopped ? "stopped" : container.IsPaused ? Paused : container.State == "created" ? "not started" : null;

    /// <summary>Where a container is seen: on the page of its stack, or on its own.</summary>
    private static string Where(DockerEnvironment env, DockerContainer container)
        => string.IsNullOrEmpty(container.Project)
            ? $"/Containers/ContainerDetail?envId={env.Id}&id={Uri.EscapeDataString(container.Id)}"
            : StackHome.Url(env.Id, container.Project);

    /// <summary>
    /// What is wrong with a container, in words behind its name; null when nothing is. 137 is how Docker ends a container that does not stop in time: of a
    /// stack that is stopped as a whole it says nothing.
    /// </summary>
    private static string? Problem(DockerContainer container, bool stackRuns)
    {
        var view = StatusView.Container(container.State, container.Status);
        return view.Word switch
        {
            "Unhealthy" => "is unhealthy",
            "Restarting" => "keeps restarting",
            "Dead" => "is dead",
            "Error" when stackRuns || view.Detail != "exit code 137" => view.Detail is null ? "stopped with an error" : $"stopped with {view.Detail}",
            _ => null,
        };
    }
}
