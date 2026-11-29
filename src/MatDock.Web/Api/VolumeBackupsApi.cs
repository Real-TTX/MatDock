using MatDock.Core.Backups;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;
using MatDock.Core.Volumes;

namespace MatDock.Web.Api;

/// <summary>Body of <c>POST /api/v1/volumes/{name}/backups</c>.</summary>
public sealed class CreateVolumeBackupBody
{
    /// <summary>Backup target; null = the local target (/data/backups).</summary>
    public long? TargetId { get; set; }

    /// <summary>Stop the containers that use the volume during the backup (a consistent copy); they are started again afterwards.</summary>
    public bool StopContainers { get; set; }

    public string? Note { get; set; }
}

/// <summary>Body of <c>POST /api/v1/volume-backups/{id}/restore</c>.</summary>
public sealed class RestoreVolumeBackupBody
{
    /// <summary>Left out or its own name: back into its own volume (overwritten). Another name: a copy into a new volume (409 when it exists).</summary>
    public string? Volume { get; set; }

    /// <summary>Into its own volume: stop the containers that use it and start them again (default true). Not used for a copy (a new volume has no users).</summary>
    public bool? StopContainers { get; set; }

    /// <summary>A copy: the label <c>matdock.managedBy</c> of the new volume.</summary>
    public string? ManagedBy { get; set; }

    /// <summary>A copy: the label <c>matdock.description</c> of the new volume.</summary>
    public string? Description { get; set; }
}

/// <summary>
/// <c>/api/v1/volume-backups</c> (apiVersion 10): the archives of single volumes, a backup of one volume now, the restore of an archive (also one of a
/// bundle) into its own volume or as a copy into a new one, delete and download. The same <see cref="VolumeBackupService"/> as MatDock's pages.
/// </summary>
public static class VolumeBackupsApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/volume-backups", ListAsync).WithSummary("The archives of single volumes of an environment (?volume=), newest first.");
        api.MapPost("/volumes/{name}/backups", CreateAsync).WithSummary("A backup of one volume now, as an operation; the result is {backupId}.");
        api.MapPost("/volume-backups/{id:long}/restore", RestoreAsync).WithSummary("Back into its own volume, or a copy into a new volume; the result is {volume, bytes}.");
        api.MapDelete("/volume-backups/{id:long}", DeleteAsync).WithSummary("Deletes an archive of a single volume (an archive of a bundle goes with its bundle).");
        api.MapGet("/volume-backups/{id:long}/download", DownloadAsync).WithSummary("The archive (a tar of the volume) as it is stored.");
    }

    /// <summary>A volume restore and a volume backup of the same volume never overlap.</summary>
    public static string LockKey(long environmentId, string volume) => $"volume:{environmentId}:{volume}";

    /// <summary>The contract shape of a volume archive.</summary>
    public static object ToDto(VolumeBackup b, string? scheduleName) => new
    {
        id = b.Id,
        volume = b.VolumeName,
        createdAt = ApiResults.Utc(b.CreateDate),
        sizeBytes = b.SizeBytes,
        targetId = b.BackupTargetId,
        targetName = b.BackupTargetName,
        scheduleId = b.ScheduledTaskId,
        scheduleName,
        environmentId = b.SourceEnvironmentId,
        note = b.Note,
        kind = b.ScheduledTaskId is not null || b.BackupScheduleId is not null ? "scheduled" : "manual",
    };

    private static async Task<IResult> ListAsync(HttpContext http, string? volume, EnvironmentService environments, VolumeBackupService backups, MatDockDbContext db)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var list = await backups.GetSingleAsync(env.Id, string.IsNullOrWhiteSpace(volume) ? null : volume.Trim(), http.RequestAborted);
        var names = await BackupsApi.ScheduleNamesAsync(db, list.Select(b => b.ScheduledTaskId), http.RequestAborted);
        return ApiResults.Ok(list.Select(b => ToDto(b, b.ScheduledTaskId is { } sid && names.TryGetValue(sid, out var n) ? n : null)));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, string name, EnvironmentService environments, VolumeInventory inventory,
        BackupTargetService targets, OperationRegistry operations)
    {
        if (!VolumeCommands.IsValidVolumeName(name))
        {
            return ApiResults.BadRequest("Invalid volume name.");
        }

        var (body, bodyError) = await ApiResults.ReadBodyAsync<CreateVolumeBackupBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        body ??= new CreateVolumeBackupBody();
        if (body.Note is { Length: > 500 })
        {
            return ApiResults.BadRequest("note is longer than 500 characters.");
        }

        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        if (body.TargetId is { } targetId && await targets.GetAsync(targetId, http.RequestAborted) is null)
        {
            return ApiResults.NotFound($"Backup target {targetId} not found.");
        }

        try
        {
            if (await inventory.GetAsync(env, name, size: false, http.RequestAborted) is null)
            {
                return ApiResults.NotFound($"Volume '{name}' not found.");
            }
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }

        var envId = env.Id;
        var targetIdValue = body.TargetId;
        var stop = body.StopContainers;
        var note = body.Note;
        var operation = operations.Start("volume-backup", name, LockKey(envId, name), async ctx =>
        {
            var ct = ctx.CancellationToken;
            var environment = await ctx.Services.GetRequiredService<EnvironmentService>().GetAsync(envId, ct);
            if (environment is null)
            {
                return OperationOutcome.Failure("Environment not found.");
            }

            var target = targetIdValue is { } tid ? await ctx.Services.GetRequiredService<BackupTargetService>().GetAsync(tid, ct) : null;
            ctx.Log($"==> Backup of the volume {name} to {target?.Name ?? "Local"}{(stop ? " (containers stopped)" : string.Empty)}");
            var service = ctx.Services.GetRequiredService<VolumeBackupService>();
            var result = await service.BackupAsync(environment, name, target, scheduleId: null, ct, stopContainers: stop);
            ctx.Log(result.Message);
            if (!result.Success || result.BackupId is not { } backupId)
            {
                return OperationOutcome.Failure(result.Message, new { backupId = (long?)null });
            }

            if (!string.IsNullOrWhiteSpace(note))
            {
                await service.SetNoteAsync(backupId, note, ct);
            }

            return OperationOutcome.Success(new { backupId });
        });

        return ApiResults.Accepted(new { operationId = operation.Id });
    }

    private static async Task<IResult> RestoreAsync(HttpContext http, long id, EnvironmentService environments, VolumeBackupService backups,
        VolumeInventory inventory, OperationRegistry operations)
    {
        var (body, bodyError) = await ApiResults.ReadBodyAsync<RestoreVolumeBackupBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        body ??= new RestoreVolumeBackupBody();
        var record = await backups.GetAsync(id, http.RequestAborted);
        if (record is null)
        {
            return ApiResults.NotFound($"Volume backup {id} not found.");
        }

        var volume = string.IsNullOrWhiteSpace(body.Volume) ? record.VolumeName : body.Volume.Trim();
        if (!VolumeCommands.IsValidVolumeName(volume))
        {
            return ApiResults.BadRequest("Invalid volume name.");
        }

        var copy = !string.Equals(volume, record.VolumeName, StringComparison.Ordinal);
        if (copy && body.ManagedBy is { Length: > StacksApi.MaxManagedByLength })
        {
            return ApiResults.BadRequest($"managedBy is longer than {StacksApi.MaxManagedByLength} characters.");
        }

        // ?environment= names where it goes; without it, the environment the archive was made in.
        DockerEnvironment? env;
        if (http.Request.Query.ContainsKey("environment"))
        {
            (env, var error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
            if (env is null)
            {
                return error!;
            }
        }
        else
        {
            env = record.SourceEnvironmentId is { } sourceId ? await environments.GetAsync(sourceId, http.RequestAborted) : null;
            if (env is null || !env.IsEnabled)
            {
                return ApiResults.Conflict("The environment of this backup is not available (disabled or deleted); name one with ?environment=.");
            }
        }

        if (copy)
        {
            try
            {
                if (await inventory.GetAsync(env, volume, size: false, http.RequestAborted) is not null)
                {
                    return ApiResults.Conflict($"Volume '{volume}' exists already; a copy goes into a new volume.");
                }
            }
            catch (InvalidOperationException ex)
            {
                return ApiResults.BadGateway(ex.Message);
            }
        }

        var envId = env.Id;
        var stop = body.StopContainers ?? true;
        var managedBy = body.ManagedBy?.Trim();
        var description = body.Description;
        var operation = operations.Start("volume-restore", volume, LockKey(envId, volume), async ctx =>
        {
            var ct = ctx.CancellationToken;
            var environment = await ctx.Services.GetRequiredService<EnvironmentService>().GetAsync(envId, ct);
            if (environment is null)
            {
                return OperationOutcome.Failure("Environment not found.");
            }

            var service = ctx.Services.GetRequiredService<VolumeBackupService>();
            var volumes = ctx.Services.GetRequiredService<VolumeInventory>();
            if (copy)
            {
                ctx.Log($"==> A new volume {volume} from the backup #{id} of {record.VolumeName}");
                var (made, why) = await volumes.CreateAsync(environment, volume, new VolumeShareInput { Kind = "local", Description = description }, managedBy, ct);
                if (!made)
                {
                    return OperationOutcome.Failure(why, new { volume, bytes = 0L });
                }
            }
            else
            {
                ctx.Log($"==> Restoring the backup #{id} into the volume {volume} (overwritten{(stop ? ", its containers stopped meanwhile" : string.Empty)})");
            }

            var result = await service.RestoreAsync(id, environment, volume, overwrite: !copy, ct, stopContainers: !copy && stop);
            ctx.Log(result.Message);
            if (!result.Success)
            {
                if (copy)
                {
                    // The new volume is empty: it goes again, so a retry can use the name.
                    await volumes.RemoveAsync(environment, volume, managedBy, CancellationToken.None);
                }

                return OperationOutcome.Failure(result.Message, new { volume, bytes = 0L });
            }

            return OperationOutcome.Success(new { volume, bytes = result.BytesTransferred });
        });

        return ApiResults.Accepted(new { operationId = operation.Id });
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, long id, VolumeBackupService backups)
    {
        var record = await backups.GetAsync(id, http.RequestAborted);
        if (record is null)
        {
            return ApiResults.NotFound($"Volume backup {id} not found.");
        }

        if (record.StackBackupId is { } bundleId)
        {
            return ApiResults.Conflict($"This archive belongs to the bundle {bundleId}: delete the bundle (DELETE /backups/{bundleId}).");
        }

        await backups.DeleteAsync(id, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> DownloadAsync(HttpContext http, long id, VolumeBackupService backups)
    {
        var record = await backups.GetAsync(id, http.RequestAborted);
        if (record is null)
        {
            return ApiResults.NotFound($"Volume backup {id} not found.");
        }

        Stream stream;
        try
        {
            stream = await backups.OpenArchiveAsync(record, http.RequestAborted);
        }
        catch (FileNotFoundException ex)
        {
            return ApiResults.NotFound(ex.Message);
        }
        catch (IOException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }

        return Results.Stream(stream, "application/x-tar", record.FileName);
    }
}
