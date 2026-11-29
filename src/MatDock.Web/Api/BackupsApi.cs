using Microsoft.EntityFrameworkCore;
using MatDock.Core.Backups;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Core.Schedules;
using MatDock.Core.Stacks;
using MatDock.Web.Support;

namespace MatDock.Web.Api;

/// <summary>Body of <c>POST /api/v1/stacks/{name}/backups</c>.</summary>
public sealed class CreateBackupBody
{
    /// <summary>Stop the containers during the backup (a consistent snapshot).</summary>
    public bool StopContainers { get; set; }
    public string? Note { get; set; }

    /// <summary>Backup target; null = the local target (/data/backups).</summary>
    public long? TargetId { get; set; }
}

/// <summary>Body of <c>POST /api/v1/backups/{id}/restore</c>.</summary>
public sealed class RestoreBackupBody
{
    /// <summary>Take a bundle of the current state first; the restore is aborted when it fails.</summary>
    public bool BackupCurrentFirst { get; set; }

    /// <summary>
    /// The environment (id or name) to restore into; left out = the environment the bundle was made in. Another one moves the stack there (MatOS moves an
    /// app to another node this way).
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>Only the volumes: the compose and <c>.env</c> of the bundle are not written and nothing is deployed (the caller deploys its own stack).</summary>
    public bool VolumesOnly { get; set; }
}

/// <summary>Body of <c>PUT /api/v1/backup-schedules/{name}</c>; omitted fields take the defaults shown.</summary>
public sealed class BackupScheduleBody
{
    /// <summary>The stack to back up; null = every managed stack whose managedBy equals the schedule's.</summary>
    public string? Stack { get; set; }
    public string? ManagedBy { get; set; }

    /// <summary><c>daily</c> (default) or <c>weekly</c>.</summary>
    public string? Frequency { get; set; }

    /// <summary>"HH:mm" in UTC (default 03:00).</summary>
    public string? Time { get; set; }

    /// <summary>For weekly schedules (default Sunday).</summary>
    public string? Weekday { get; set; }

    /// <summary>Scheduled bundles kept per stack (default 7, 0 = unlimited).</summary>
    public int? Retention { get; set; }

    /// <summary>Default true.</summary>
    public bool? StopContainers { get; set; }

    /// <summary>Default true.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Backup target; null = local.</summary>
    public long? TargetId { get; set; }

    /// <summary>A 5-field cron, optionally with a <c>CRON_TZ=Europe/Berlin </c> prefix; wins over frequency, time and weekday.</summary>
    public string? Cron { get; set; }

    /// <summary>True = by hand only: no cron, never runs on its own (<c>POST /backup-schedules/{name}/run</c> starts it).</summary>
    public bool? Manual { get; set; }

    /// <summary>Exactly these stacks (wins over <see cref="Stack"/>; an empty array = no stack). Null = as <see cref="Stack"/> says.</summary>
    public List<string>? Stacks { get; set; }

    /// <summary>Volumes of the environment backed up alone by the same run, after the stacks.</summary>
    public List<string>? Volumes { get; set; }

    /// <summary>Keep the newest backup of each of the N most recent days, ISO weeks, months that have one (0 = off; restic's forget).</summary>
    public int? KeepDaily { get; set; }
    public int? KeepWeekly { get; set; }
    public int? KeepMonthly { get; set; }
}

/// <summary><c>/api/v1</c> backups (stack bundles) and bundle schedules, on top of <see cref="BundleBackupService"/>
/// and the unified <see cref="ScheduleService"/>.</summary>
public static class BackupsApi
{
    public const int MaxScheduleNameLength = 200;
    public const int MaxRetention = 1000;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/stacks/{name}/backups", CreateAsync);
        api.MapGet("/backups", ListAsync);
        api.MapPost("/backups/{id:long}/restore", RestoreAsync);
        api.MapDelete("/backups/{id:long}", DeleteAsync);
        api.MapGet("/backups/{id:long}/download", DownloadAsync);

        api.MapGet("/backup-schedules", ListSchedulesAsync);
        api.MapPut("/backup-schedules/{name}", PutScheduleAsync);
        api.MapDelete("/backup-schedules/{name}", DeleteScheduleAsync);
        api.MapPost("/backup-schedules/{name}/run", RunScheduleAsync);
    }

    private static async Task<IResult> CreateAsync(HttpContext http, string name, EnvironmentService environments,
        StackService stacks, ContainerService containers, BackupTargetService targets, OperationRegistry operations)
    {
        if (!StackCommands.IsValidName(name))
        {
            return ApiResults.BadRequest("Invalid stack name.");
        }

        var (body, bodyError) = await ApiResults.ReadBodyAsync<CreateBackupBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        body ??= new CreateBackupBody();
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        if (body.TargetId is { } targetId && await targets.GetAsync(targetId, http.RequestAborted) is null)
        {
            return ApiResults.NotFound($"Backup target {targetId} not found.");
        }

        if (await stacks.GetByNameAsync(env.Id, name, http.RequestAborted) is null)
        {
            IReadOnlyList<DockerContainer> live;
            try
            {
                live = await containers.ListAsync(env, http.RequestAborted, includeStats: false);
            }
            catch (Exception ex)
            {
                return ApiResults.BadGateway($"Docker on '{env.Name}' did not answer: {ex.Message}");
            }

            if (!live.Any(c => string.Equals(c.Project, name, StringComparison.Ordinal)))
            {
                return ApiResults.NotFound($"Stack '{name}' not found.");
            }
        }

        var envId = env.Id;
        var operation = StackOperations.Backup(operations, envId, name, body.TargetId, body.StopContainers, body.Note);

        return ApiResults.Accepted(new { operationId = operation.Id });
    }

    private static async Task<IResult> ListAsync(HttpContext http, string? stack, EnvironmentService environments, BundleBackupService bundles,
        MatDock.Core.Data.MatDockDbContext db)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var list = await bundles.GetBundlesAsync(env.Id, string.IsNullOrWhiteSpace(stack) ? null : stack.Trim(), http.RequestAborted);
        var ids = list.Select(b => b.Id).ToList();
        var volumes = (await db.VolumeBackups.AsNoTracking()
                .Where(v => v.StackBackupId != null && ids.Contains(v.StackBackupId.Value))
                .OrderBy(v => v.Id)
                .Select(v => new { v.Id, v.VolumeName, v.SizeBytes, v.StackBackupId })
                .ToListAsync(http.RequestAborted))
            .ToLookup(v => v.StackBackupId!.Value);
        var names = await ScheduleNamesAsync(db, list.Select(b => b.ScheduledTaskId), http.RequestAborted);
        return ApiResults.Ok(list.Select(b => ToDto(b,
            volumes[b.Id].Select(v => new BundleVolumeDto(v.Id, v.VolumeName, v.SizeBytes)).ToList(),
            b.ScheduledTaskId is { } sid && names.TryGetValue(sid, out var n) ? n : null)));
    }

    /// <summary>The names of schedules by id, also of one that was deleted since (its backups still name it).</summary>
    public static async Task<Dictionary<long, string>> ScheduleNamesAsync(MatDock.Core.Data.MatDockDbContext db, IEnumerable<long?> ids, CancellationToken ct)
    {
        var wanted = ids.Where(i => i is not null).Select(i => i!.Value).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return new Dictionary<long, string>();
        }

        return await db.ScheduledTasks.IgnoreQueryFilters().AsNoTracking()
            .Where(t => wanted.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.Name, ct);
    }

    /// <summary>One volume archive of a bundle; its id works with <c>/volume-backups/{id}</c>.</summary>
    public sealed record BundleVolumeDto(long Id, string Volume, long SizeBytes);

    /// <summary>The contract shape of a bundle (plus environment, target name and the run message).</summary>
    public static object ToDto(StackBackup b) => ToDto(b, null, null);

    /// <summary>The contract shape of a bundle with its schedule (id and name) and its volume archives.</summary>
    public static object ToDto(StackBackup b, IReadOnlyList<BundleVolumeDto>? volumes, string? scheduleName) => new
    {
        id = b.Id,
        stack = b.StackName,
        createdAt = ApiResults.Utc(b.CreateDate),
        sizeBytes = b.SizeBytes,
        volumeCount = b.VolumeCount,
        consistent = b.Consistent,
        kind = KindName(b.Kind),
        note = b.Note,
        status = b.Status.ToString().ToLowerInvariant(),
        targetId = b.BackupTargetId,
        targetName = b.BackupTargetName,
        environmentId = b.EnvironmentId,
        message = b.Message,
        scheduleId = b.ScheduledTaskId,
        scheduleName,
        volumes = volumes ?? [],
    };

    public static string KindName(StackBackupKind kind) => kind switch
    {
        StackBackupKind.Scheduled => "scheduled",
        StackBackupKind.PreUpdate => "preUpdate",
        _ => "manual",
    };

    private static async Task<IResult> RestoreAsync(HttpContext http, long id, EnvironmentService environments,
        BundleBackupService bundles, OperationRegistry operations)
    {
        var (body, bodyError) = await ApiResults.ReadBodyAsync<RestoreBackupBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var record = await bundles.GetBundleAsync(id, http.RequestAborted);
        if (record is null)
        {
            return ApiResults.NotFound($"Backup {id} not found.");
        }

        if (record.Status != StackBackupStatus.Succeeded)
        {
            return ApiResults.Conflict($"Backup {id} is {record.Status.ToString().ToLowerInvariant()}; only a completed backup can be restored.");
        }

        DockerEnvironment? env;
        if (string.IsNullOrWhiteSpace(body?.Environment))
        {
            env = await environments.GetAsync(record.EnvironmentId, http.RequestAborted);
            if (env is null || !env.IsEnabled)
            {
                return ApiResults.Conflict("The environment of this backup is not available (disabled or deleted).");
            }
        }
        else
        {
            // Another environment: the stack moves there (the volumes of the bundle are created on that host).
            var selector = body.Environment.Trim();
            var all = await environments.GetAllAsync(http.RequestAborted);
            env = long.TryParse(selector, out var envSelector) ? all.FirstOrDefault(e => e.Id == envSelector) : null;
            env ??= all.FirstOrDefault(e => string.Equals(e.Name, selector, StringComparison.OrdinalIgnoreCase));
            if (env is null)
            {
                return ApiResults.NotFound($"Environment '{selector}' not found.");
            }

            if (!env.IsEnabled)
            {
                return ApiResults.Conflict($"Environment '{env.Name}' is disabled.");
            }
        }

        var envId = env.Id;
        var backupCurrentFirst = body?.BackupCurrentFirst ?? false;
        var operation = StackOperations.Restore(operations, envId, record, backupCurrentFirst, body?.VolumesOnly ?? false);

        return ApiResults.Accepted(new { operationId = operation.Id });
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, long id, BundleBackupService bundles)
    {
        var (found, error) = await bundles.DeleteBundleAsync(id, http.RequestAborted);
        if (!found)
        {
            return ApiResults.NotFound($"Backup {id} not found.");
        }

        return error is null ? Results.NoContent() : ApiResults.Conflict(error);
    }

    private static async Task<IResult> DownloadAsync(HttpContext http, long id, BundleBackupService bundles)
    {
        var record = await bundles.GetBundleAsync(id, http.RequestAborted);
        if (record is null)
        {
            return ApiResults.NotFound($"Backup {id} not found.");
        }

        if (record.Status != StackBackupStatus.Succeeded || string.IsNullOrEmpty(record.ManifestFileName))
        {
            return ApiResults.Conflict($"Backup {id} is not complete.");
        }

        var fileName = $"{record.StackName}_{record.CreateDate:yyyyMMddHHmmss}.mdbundle.tar";
        return Results.Stream(stream => bundles.WriteBundleTarAsync(record, stream, http.RequestAborted),
            "application/x-tar", fileName);
    }

    // ---- Bundle schedules -------------------------------------------------------------------

    private static async Task<IResult> ListSchedulesAsync(HttpContext http, ScheduleService schedules, ScheduleRuns runs)
        => ApiResults.Ok((await schedules.GetBundleSchedulesAsync(http.RequestAborted)).Select(t => ToScheduleDto(t, runs.Of(t.Id) is not null)));

    /// <summary>The contract shape of a bundle schedule (a backup plan of MatOS: what, when, where, how long kept, and the last run).</summary>
    public static object ToScheduleDto(ScheduledTask t, bool running = false)
    {
        var options = ScheduleOptions.Parse(t.OptionsJson);
        var manual = t.Trigger == ScheduleTrigger.Manual;
        var (expression, _, zoneId) = string.IsNullOrWhiteSpace(t.Cron) ? (string.Empty, null, null) : CronSchedule.Split(t.Cron);
        var (frequency, time, weekday) = manual ? ("manual", (string?)null, (string?)null) : ScheduleTimes.Describe(expression);
        return new
        {
            id = t.Id,
            name = t.Name,
            stack = options.BundleStack,
            stacks = options.BundleStacks,
            volumes = options.BundleVolumes ?? [],
            managedBy = t.ManagedBy,
            manual,
            frequency,
            time,
            weekday,
            timeZone = zoneId ?? "UTC",
            retention = options.RetentionCount,
            keepDaily = options.KeepDaily,
            keepWeekly = options.KeepWeekly,
            keepMonthly = options.KeepMonthly,
            stopContainers = options.StopContainers,
            enabled = t.Enabled,
            targetId = options.BackupTargetId,
            environmentId = t.EnvironmentId,
            cron = t.Cron,
            nextRunAt = t.Enabled && t.Trigger == ScheduleTrigger.Cron ? ApiResults.Utc(t.NextRunAt) : null,
            lastRunAt = ApiResults.Utc(t.LastRunAt),
            lastRunOk = t.LastRunOk,
            lastRunBytes = t.LastRunBytes,
            lastStatus = t.LastStatus,
            running,
        };
    }

    /// <summary>Validates a schedule body and builds the ScheduleInput (without environment/target lookups); returns
    /// an error text instead when the body is invalid. A body without the fields of a plan (an older MatOS) gives the schedule it always gave.</summary>
    public static (ScheduleInput? Input, string? Error) BuildScheduleInput(string name, BackupScheduleBody? body)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > MaxScheduleNameLength || name.Any(char.IsControl))
        {
            return (null, $"Invalid schedule name (1-{MaxScheduleNameLength} characters, no control characters).");
        }

        body ??= new BackupScheduleBody();
        var stack = string.IsNullOrWhiteSpace(body.Stack) ? null : body.Stack.Trim();
        if (stack is not null && !StackCommands.IsValidName(stack))
        {
            return (null, "Invalid stack name.");
        }

        if (body.ManagedBy is { Length: > StacksApi.MaxManagedByLength })
        {
            return (null, $"managedBy is longer than {StacksApi.MaxManagedByLength} characters.");
        }

        var retention = body.Retention ?? 7;
        if (retention is < 0 or > MaxRetention)
        {
            return (null, $"retention must be between 0 and {MaxRetention}.");
        }

        foreach (var (field, value) in new[] { ("keepDaily", body.KeepDaily), ("keepWeekly", body.KeepWeekly), ("keepMonthly", body.KeepMonthly) })
        {
            if (value is < 0 or > MaxRetention)
            {
                return (null, $"{field} must be between 0 and {MaxRetention}.");
            }
        }

        List<string>? stacks = null;
        if (body.Stacks is not null)
        {
            stacks = body.Stacks.Select(s => (s ?? string.Empty).Trim()).Distinct(StringComparer.Ordinal).ToList();
            if (stacks.FirstOrDefault(s => !StackCommands.IsValidName(s)) is { } bad)
            {
                return (null, $"Invalid stack name '{bad}'.");
            }
        }

        var volumes = (body.Volumes ?? []).Select(v => (v ?? string.Empty).Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (volumes.FirstOrDefault(v => !MatDock.Core.Volumes.VolumeCommands.IsValidVolumeName(v)) is { } badVolume)
        {
            return (null, $"Invalid volume name '{badVolume}'.");
        }

        var trigger = ScheduleTrigger.Cron;
        string? cron = null;
        if (body.Manual == true)
        {
            trigger = ScheduleTrigger.Manual;
        }
        else if (!string.IsNullOrWhiteSpace(body.Cron))
        {
            cron = string.Join(' ', body.Cron.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (cron.Length > 120 || !CronSchedule.IsValid(cron))
            {
                return (null, "cron must be 5 fields (minute hour day month weekday), optionally after CRON_TZ=<zone>, e.g. 'CRON_TZ=Europe/Berlin 0 3 * * *'.");
            }
        }
        else if (!ScheduleTimes.TryBuildCron(body.Frequency ?? ScheduleTimes.Daily, body.Time ?? "03:00", body.Weekday ?? "Sunday",
                     out var built, out var cronError))
        {
            return (null, cronError);
        }
        else
        {
            cron = built;
        }

        return (new ScheduleInput
        {
            Name = name,
            Enabled = body.Enabled ?? true,
            Trigger = trigger,
            Cron = cron,
            Action = ScheduleAction.BundleBackup,
            BackupTargetId = body.TargetId,
            RetentionCount = retention,
            StopContainers = body.StopContainers ?? true,
            BundleStack = stacks is null ? stack : null,
            ManagedBy = body.ManagedBy,
            SetsPlan = true,
            BundleStacks = stacks,
            BundleVolumes = volumes,
            KeepDaily = body.KeepDaily ?? 0,
            KeepWeekly = body.KeepWeekly ?? 0,
            KeepMonthly = body.KeepMonthly ?? 0,
        }, null);
    }

    private static async Task<IResult> PutScheduleAsync(HttpContext http, string name, EnvironmentService environments,
        ScheduleService schedules, BackupTargetService targets, ScheduleRuns runs)
    {
        var (body, bodyError) = await ApiResults.ReadBodyAsync<BackupScheduleBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, invalid) = BuildScheduleInput(name, body);
        if (input is null)
        {
            return ApiResults.BadRequest(invalid!);
        }

        if (input.BackupTargetId is { } targetId && await targets.GetAsync(targetId, http.RequestAborted) is null)
        {
            return ApiResults.NotFound($"Backup target {targetId} not found.");
        }

        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        input.EnvironmentId = env.Id;
        var existing = await schedules.FindBundleScheduleAsync(input.Name, http.RequestAborted);
        long id;
        if (existing is null)
        {
            var (ok, message, newId) = await schedules.CreateAsync(input, http.RequestAborted);
            if (!ok)
            {
                return ApiResults.BadRequest(message);
            }

            id = newId;
        }
        else
        {
            // Settings that only the Schedules page offers stay as the user set them.
            input.NotifyOnResult = existing.NotifyOnResult;
            input.RetentionDays = ScheduleOptions.Parse(existing.OptionsJson).RetentionDays;
            var (ok, message) = await schedules.UpdateAsync(existing.Id, input, http.RequestAborted);
            if (!ok)
            {
                return ApiResults.BadRequest(message);
            }

            id = existing.Id;
        }

        var saved = await schedules.GetAsync(id, http.RequestAborted);
        return ApiResults.Ok(ToScheduleDto(saved!, runs.Of(id) is not null));
    }

    private static async Task<IResult> DeleteScheduleAsync(HttpContext http, string name, ScheduleService schedules)
    {
        var existing = await schedules.FindBundleScheduleAsync((name ?? string.Empty).Trim(), http.RequestAborted);
        if (existing is null)
        {
            return ApiResults.NotFound($"Backup schedule '{name}' not found.");
        }

        await schedules.DeleteAsync(existing.Id, http.RequestAborted);
        return Results.NoContent();
    }

    /// <summary>
    /// Starts a bundle schedule now, in the background (as Run now on the Schedules page), also when it is paused or by hand only. The run records
    /// its outcome on the schedule (lastRunAt, lastStatus, lastRunOk, lastRunBytes); GET /backup-schedules shows it running meanwhile.
    /// </summary>
    private static async Task<IResult> RunScheduleAsync(HttpContext http, string name, ScheduleService schedules, ScheduleRuns runs,
        IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILoggerFactory loggers)
    {
        var existing = await schedules.FindBundleScheduleAsync((name ?? string.Empty).Trim(), http.RequestAborted);
        if (existing is null)
        {
            return ApiResults.NotFound($"Backup schedule '{name}' not found.");
        }

        var started = ScheduleView.StartNow(scopes, runs, existing.Id, lifetime.ApplicationStopping, loggers.CreateLogger("MatDock.Api.BackupSchedules"));
        return started
            ? ApiResults.Accepted(new { started = true })
            : ApiResults.Conflict($"Backup schedule '{existing.Name}' runs already.");
    }
}
