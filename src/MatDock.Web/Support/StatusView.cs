using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Schedules;

namespace MatDock.Web.Support;

/// <summary>
/// How a page shows a state: one word, one tone (a <c>mat-pill--…</c> class), a small addition behind it (an uptime, an exit code) and the full text as
/// tooltip. The words of the whole app stand here, so the same state is called the same on every page: green for what works, amber for what is not whole,
/// red for what failed, grey for what is off or not known, blue for news, <c>busy</c> for work in progress. Only what is shown: filters, the API and the
/// database keep their own values. Drawn by <c>&lt;status-pill&gt;</c>.
/// </summary>
public sealed record StatusView(string Word, string Tone, string? Detail = null, string? Title = null)
{
    public const string Ok = "mat-pill--ok";
    public const string Warn = "mat-pill--warn";
    public const string Bad = "mat-pill--error";
    public const string Plain = "mat-pill--plain";
    public const string Info = "mat-pill--info";
    public const string Busy = "mat-pill--busy";

    /// <summary>Something to look at: it failed, is ill or cannot stay up.</summary>
    public bool IsProblem => Tone == Bad || Word == "Restarting";

    /// <summary>A container, from Docker's state ("running") and its status text ("Up 3 hours (healthy)").</summary>
    public static StatusView Container(string? state, string? status)
    {
        var s = (state ?? string.Empty).Trim().ToLowerInvariant();
        var title = string.IsNullOrWhiteSpace(status) ? null : status;
        return s switch
        {
            "running" => Contains(status, "unhealthy")
                ? new("Unhealthy", Bad, Uptime(status), title)
                : new("Running", Ok, Uptime(status), title),
            "restarting" => new("Restarting", Warn, null, title),
            "paused" => new("Paused", Warn, null, title),
            "created" => new("Created", Plain, null, title),
            "removing" => new("Removing", Busy, null, title),
            "dead" => new("Dead", Bad, null, title),
            "exited" => DockerContainer.ExitCodeOf(status) is var code && (code == 0 || DockerContainer.IsStopSignal(code))
                ? new("Stopped", Plain, null, title)
                : new("Error", Bad, code is null ? null : $"exit code {code}", title),
            "" => new("–", Plain, null, title),
            _ => new(char.ToUpperInvariant(s[0]) + s[1..], Plain, null, title),
        };
    }

    /// <summary>The answer of a container's health check.</summary>
    public static StatusView Health(string? health) => health?.ToLowerInvariant() switch
    {
        "healthy" => new("Healthy", Ok),
        "unhealthy" => new("Unhealthy", Bad),
        "starting" => new("Starting", Busy),
        null or "" or "none" => new("–", Plain),
        var other => new(char.ToUpperInvariant(other[0]) + other[1..], Plain),
    };

    /// <summary>A stack, from its containers; <paramref name="known"/> is false when its environment was not read (offline, disabled).</summary>
    /// <param name="stopped">How many of its services somebody stopped: no problem, but said behind the word (<see cref="StackHome.Count"/>).</param>
    /// <param name="paused">Nothing runs because it is paused (<see cref="StackHome.IsPaused"/>).</param>
    public static StatusView Stack(int running, int total, bool known = true, int stopped = 0, bool paused = false)
        => !known ? new("Unknown", Plain, null, "Its environment was not reached")
            : total == 0 ? new("Not deployed", Plain, null, "No containers")
            : paused ? new("Paused", Warn, null, $"0 of {total} running")
            : running == 0 ? new("Stopped", Plain, null, $"0 of {total} running")
            : running < total ? new($"Partial {running}/{total}", Warn, Stopped(stopped), $"{running} of {total} running")
            : new("Running", Ok, Stopped(stopped), $"{running} of {total + stopped} running");

    private static string? Stopped(int count) => count > 0 ? $"{count} stopped" : null;

    /// <summary>An environment: whether MatDock reached it at the last check. A disabled one is not checked.</summary>
    public static StatusView Environment(DockerEnvironment env)
        => !env.IsEnabled ? new("Disabled", Plain, null, "MatDock does not connect to it")
            : env.Status switch
            {
                EnvironmentStatus.Online => new("Online", Ok),
                EnvironmentStatus.Offline => new("Offline", Bad),
                EnvironmentStatus.Error => new("Error", Bad),
                _ => new("Not checked yet", Plain),
            };

    /// <summary>A schedule: running now, or how its last run ended.</summary>
    public static StatusView Schedule(ScheduledTask task, ScheduleRuns.Run? run)
    {
        if (run is not null)
        {
            return new(run.Cancelling ? "Cancelling" : "Running", Busy, ScheduleView.Since(run.StartedUtc), $"Started {run.StartedUtc.ToUserStamp(seconds: true)}");
        }

        if (task.LastRunAt is null)
        {
            return new("Never run", Plain);
        }

        var status = task.LastStatus ?? string.Empty;
        return status.StartsWith("Cancelled", StringComparison.Ordinal) ? new("Cancelled", Warn, null, task.LastStatus)
            : Result(task.LastRunOk ?? !status.StartsWith("Error", StringComparison.OrdinalIgnoreCase), task.LastStatus);
    }

    /// <summary>How something ended.</summary>
    public static StatusView Result(bool ok, string? message = null)
        => ok ? new("Success", Ok, null, message) : new("Failed", Bad, null, message);

    /// <summary>Whether something is switched on.</summary>
    public static StatusView Enabled(bool enabled) => enabled ? new("Enabled", Ok) : new("Disabled", Plain);

    /// <summary>Whether containers use an image, a volume or a network. Neither is good or bad, so neither has a colour.</summary>
    public static StatusView Usage(bool inUse, IEnumerable<string>? usedBy = null)
        => inUse ? new("In use", Plain, null, usedBy is null ? "A container uses it" : "Used by " + string.Join(", ", usedBy)) : new("Unused", Plain, null, "No container uses it");

    /// <summary>"Up 3 hours (healthy)" as "3 h"; null when the text says no uptime.</summary>
    internal static string? Uptime(string? status)
        => status is not null && status.StartsWith("Up ", StringComparison.OrdinalIgnoreCase) ? Ui.DockerAge(status[3..].Split(" (")[0]) : null;

    private static bool Contains(string? text, string token) => text is not null && text.Contains(token, StringComparison.OrdinalIgnoreCase);
}
