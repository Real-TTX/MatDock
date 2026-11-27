using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Core.Updates;

namespace MatDock.Web.Api;

/// <summary>
/// <c>/api/v1/host/updates</c>: the updates of the operating system of an environment's host (apt), for a launcher that shows them in its own look
/// (docs/UPDATE-MANAGEMENT.md, section 18). What the last check found, a new check, the upgrade of every package (or of Docker's only), how a run
/// goes (read from the host, so it survives a restart of Docker and of MatDock) and a restart of the host. Without <c>?environment=</c> the local one.
/// </summary>
public static class HostUpdatesApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/host/updates", GetAsync)
            .WithSummary("What the last check of the host found (packages, security fixes, Docker, reboot required) and the last upgrade; asks the host nothing.");
        api.MapPost("/host/updates/check", CheckAsync)
            .WithSummary("Refreshes the host's package lists and looks again (an operation; its result is the same view as GET).");
        api.MapPost("/host/updates/apply", ApplyAsync)
            .WithSummary("Upgrades every package of the host ({\"scope\":\"docker\"}: only Docker's). Starts it on the host's systemd at once; the operation follows it. Answers {operationId, unit}.");
        api.MapGet("/host/updates/runs/{unit}", RunAsync)
            .WithSummary("How an upgrade goes, read from the host: {unit, finished, exitCode, log}. Works after a restart of Docker or MatDock too.");
        api.MapPost("/host/reboot", RebootAsync)
            .WithSummary("Restarts the host in 15 seconds (body {\"confirm\":\"reboot\"}). Every container on it stops and starts again with the host.");
    }

    public sealed record ApplyBody(string? Scope);

    public sealed record RebootBody(string? Confirm);

    private static async Task<IResult> GetAsync(HttpContext http, EnvironmentService environments, HostUpdateCache cache)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        return env is null ? error! : ApiResults.Ok(View(env, cache));
    }

    private static async Task<IResult> CheckAsync(HttpContext http, EnvironmentService environments, OperationRegistry operations)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        if (!HostUpdateService.Supports(env))
        {
            return ApiResults.Conflict("Another MatDock (bridge) looks after the updates of its own hosts.");
        }

        var operation = operations.Start("updates-check", env.Name, LockKey(env), async ctx =>
        {
            await UpdateOperations.CheckHostsAsync(ctx, await UpdateOperations.HostEnvironmentsAsync(ctx, [env.Id]));
            var current = await ctx.Services.GetRequiredService<EnvironmentService>().GetAsync(env.Id, ctx.CancellationToken) ?? env;
            var view = View(current, ctx.Services.GetRequiredService<HostUpdateCache>());
            return view.Error is null ? OperationOutcome.Success(view) : OperationOutcome.Failure(view.Error, view);
        });
        return ApiResults.Accepted(new { operationId = operation.Id });
    }

    private static async Task<IResult> ApplyAsync(HttpContext http, EnvironmentService environments, OperationRegistry operations, HostUpdateService hosts,
        HostUpdateCache cache)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bodyError) = await ApiResults.ReadBodyAsync<ApplyBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var dockerOnly = string.Equals(body?.Scope, "docker", StringComparison.OrdinalIgnoreCase);
        if (body?.Scope is { Length: > 0 } scope && !dockerOnly && !string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase))
        {
            return ApiResults.BadRequest("scope is 'all' (the default) or 'docker'.");
        }

        if (!HostUpdateService.Supports(env))
        {
            return ApiResults.Conflict("Another MatDock (bridge) looks after the updates of its own hosts.");
        }

        if (cache.Get(env.Id) is not { } last || last.Report.Error is not null)
        {
            return ApiResults.Conflict("Check the host first (POST /api/v1/host/updates/check): MatDock does not know what it would install.");
        }

        if (!last.Report.AptAvailable)
        {
            return ApiResults.Conflict("This host has no apt: MatDock cannot update its operating system.");
        }

        if (cache.Run(env.Id) is { ExitCode: null } running && DateTime.UtcNow - running.StartedUtc < FollowFor)
        {
            return ApiResults.Conflict($"An upgrade runs on this host already ({running.Unit}).");
        }

        var packages = dockerOnly ? hosts.PendingDockerPackages(env.Id) : [];
        if (dockerOnly && packages.Count == 0)
        {
            return ApiResults.Conflict("The last check found no Docker update for this host.");
        }

        string unit;
        try
        {
            unit = dockerOnly
                ? await hosts.StartUpgradeAsync(env, packages, http.RequestAborted)
                : await hosts.StartFullUpgradeAsync(env, http.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }

        var operation = Follow(operations, env, unit);
        return ApiResults.Accepted(new { operationId = operation.Id, unit });
    }

    private static async Task<IResult> RunAsync(HttpContext http, string unit, EnvironmentService environments, HostUpdateService hosts)
    {
        if (!HostUpdateCommands.IsValidUnitName(unit))
        {
            return ApiResults.NotFound("Unknown upgrade.");
        }

        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            var (exit, log) = await hosts.ReadUpgradeAsync(env, unit, http.RequestAborted);
            return ApiResults.Ok(new { unit, finished = exit is not null, exitCode = exit, log });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResults.BadGateway($"The host did not answer: {ex.Message}");
        }
    }

    private static async Task<IResult> RebootAsync(HttpContext http, EnvironmentService environments, HostUpdateService hosts, HostUpdateCache cache)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bodyError) = await ApiResults.ReadBodyAsync<RebootBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        if (!string.Equals(body?.Confirm, "reboot", StringComparison.Ordinal))
        {
            return ApiResults.BadRequest("Restarting the host needs {\"confirm\":\"reboot\"}.");
        }

        if (!HostUpdateService.Supports(env))
        {
            return ApiResults.Conflict("Another MatDock (bridge) looks after its own hosts.");
        }

        if (cache.Run(env.Id) is { ExitCode: null } running && DateTime.UtcNow - running.StartedUtc < FollowFor)
        {
            return ApiResults.Conflict($"An upgrade runs on this host ({running.Unit}): restart it when that has ended.");
        }

        try
        {
            await hosts.RebootAsync(env, http.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }

        return ApiResults.Accepted(new { environment = env.Name, restartsAt = DateTime.UtcNow.AddSeconds(HostUpdateCommands.RebootDelaySeconds) });
    }

    /// <summary>The lock of the host's work: one check or upgrade at a time (the page uses the same).</summary>
    public static string LockKey(DockerEnvironment env) => $"host-update:{env.Id}";

    /// <summary>How long an upgrade is followed before it counts as lost (its log stays on the host).</summary>
    public static readonly TimeSpan FollowFor = TimeSpan.FromMinutes(30);

    /// <summary>How often a running upgrade's log is read (shorter in tests).</summary>
    public static TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Follows the upgrade <paramref name="unit"/> to its end as an operation (its log becomes the operation's output) and looks at the host again
    /// afterwards. Its result is <c>{unit, exitCode, rebootRequired, summary}</c>.
    /// </summary>
    public static Operation Follow(OperationRegistry operations, DockerEnvironment env, string unit)
        => operations.Start("host-upgrade", env.Name, LockKey(env), async ctx =>
        {
            var hosts = ctx.Services.GetRequiredService<HostUpdateService>();
            var cache = ctx.Services.GetRequiredService<HostUpdateCache>();
            ctx.Operation.Steps.Add("apt", "Upgrade the packages");
            ctx.Operation.Steps.Add("check", "Look at the host again");
            ctx.Log($"The upgrade runs on {env.Name} as the systemd unit {unit} (log: {HostUpdateCommands.LogDirectory}/{unit}.log).");
            if (env.ConnectionType == ConnectionType.Local)
            {
                ctx.Log("When it upgrades Docker, Docker restarts and every container on this host with it, MatDock too: the upgrade goes on regardless.");
            }

            ctx.Operation.Steps.Set("apt", StepState.Running);
            var (exit, log) = await WaitForUpgradeAsync(ctx, hosts, env, unit);
            if (cache.Run(env.Id) is { } run && run.Unit == unit)
            {
                cache.SetRun(env.Id, run with { ExitCode = exit, FinishedUtc = exit is null ? null : DateTime.UtcNow });
            }

            if (exit != 0)
            {
                ctx.Operation.Steps.Set("apt", StepState.Failed, exit is null ? "no answer" : $"exit code {exit}");
                ctx.Log(log);
                var failed = new { unit, exitCode = exit, rebootRequired = false, summary = (string?)null };
                return OperationOutcome.Failure(exit is null
                    ? $"The upgrade did not report back in time; see {HostUpdateCommands.LogDirectory}/{unit}.log on the host."
                    : $"apt-get ended with exit code {exit}.", failed);
            }

            ctx.Operation.Steps.Set("apt", StepState.Done);
            ctx.Operation.Steps.Set("check", StepState.Running);
            var report = await hosts.CheckAsync(env, refresh: false, ctx.CancellationToken);
            var summary = report.Summary(null);
            ctx.Operation.Steps.Set("check", report.Error is null ? StepState.Done : StepState.Failed, summary);
            ctx.Log($"{env.Name}: {summary}");
            if (report.RebootRequired)
            {
                ctx.Log("The host asks for a restart to finish the update.");
            }

            return OperationOutcome.Success(new { unit, exitCode = exit, rebootRequired = report.RebootRequired, summary });
        });

    /// <summary>Follows the upgrade's log until it reports its exit code (at most <see cref="FollowFor"/>). While Docker restarts the host may not answer for a moment.</summary>
    public static async Task<(int? Exit, string Log)> WaitForUpgradeAsync(OperationContext ctx, HostUpdateService hosts, DockerEnvironment env, string unit)
    {
        var deadline = DateTime.UtcNow + FollowFor;
        var shown = 0;
        var log = string.Empty;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, ctx.CancellationToken);
            int? exit;
            try
            {
                (exit, log) = await hosts.ReadUpgradeAsync(env, unit, ctx.CancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.Log($"No answer from the host yet ({ex.Message}); Docker may be restarting.");
                continue;
            }

            var lines = log.Split('\n');
            if (lines.Length > shown)
            {
                foreach (var line in lines.Skip(shown).Where(l => l.Length > 0))
                {
                    ctx.Log(line);
                }

                shown = lines.Length;
            }

            if (exit is not null)
            {
                return (exit, string.Empty);
            }
        }

        return (null, log);
    }

    /// <summary>What a launcher shows of the host: the last check (null fields before the first), its counts and the last run.</summary>
    public static HostUpdatesView View(DockerEnvironment env, HostUpdateCache cache)
    {
        var supported = HostUpdateService.Supports(env);
        var last = cache.Get(env.Id);
        var report = last?.Report;
        var run = cache.Run(env.Id);
        return new HostUpdatesView(
            env.Id,
            env.Name,
            supported,
            last?.CheckedUtc,
            report?.OsName,
            report?.AptAvailable ?? false,
            report?.ListsUpdatedUtc,
            report?.ListsStale(DateTime.UtcNow) ?? false,
            report?.RebootRequired ?? false,
            report?.Packages.Count ?? 0,
            report?.SecurityCount ?? 0,
            env.DockerVersion,
            report?.DockerTarget,
            report?.Summary(env.DockerVersion),
            report?.Error,
            report?.Packages.Select(p => new HostPackageView(p.Name, p.From, p.To, p.Origin, p.IsSecurity, p.IsDocker)).ToList() ?? [],
            run is null ? null : new HostRunView(run.Unit, run.Scope, run.StartedUtc, run.ExitCode is not null, run.ExitCode, run.FinishedUtc),
            cache.RebootRequestedUtc(env.Id));
    }
}

/// <summary>The answer of <c>GET /api/v1/host/updates</c>.</summary>
public sealed record HostUpdatesView(
    long EnvironmentId,
    string Environment,
    bool Supported,
    DateTime? CheckedAt,
    string? Os,
    bool Apt,
    DateTime? ListsUpdatedAt,
    bool ListsStale,
    bool RebootRequired,
    int Pending,
    int Security,
    string? DockerVersion,
    string? DockerTarget,
    string? Summary,
    string? Error,
    IReadOnlyList<HostPackageView> Packages,
    HostRunView? LastRun,
    DateTime? RebootRequestedAt);

public sealed record HostPackageView(string Name, string? From, string To, string Origin, bool Security, bool Docker);

public sealed record HostRunView(string Unit, string Scope, DateTime StartedAt, bool Finished, int? ExitCode, DateTime? FinishedAt);
