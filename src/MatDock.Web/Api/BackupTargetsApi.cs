using MatDock.Core.Backups;
using MatDock.Core.Entities;

namespace MatDock.Web.Api;

/// <summary>
/// Body of <c>POST /api/v1/backup-targets</c>, <c>PUT /api/v1/backup-targets/{id}</c> and <c>POST /api/v1/backup-targets/test</c>. Only the
/// fields of the target's type count. Passwords and keys are write-only: blank on an update keeps the stored ones.
/// </summary>
public sealed class BackupTargetBody
{
    /// <summary>For <c>POST /backup-targets/test</c>: the saved target whose stored secrets fill blank fields.</summary>
    public long? Id { get; set; }

    public string? Name { get; set; }

    /// <summary><c>smb</c>, <c>webdav</c>, <c>sftp</c>, <c>ftp</c> or <c>restic</c>; fixed once the target exists.</summary>
    public string? Type { get; set; }

    public bool? IsDefault { get; set; }

    /// <summary>Set on create only (e.g. <c>matos</c>): shown as a badge on MatDock's pages.</summary>
    public string? ManagedBy { get; set; }

    public string? SmbHost { get; set; }
    public string? SmbShare { get; set; }
    public string? SmbDirectory { get; set; }
    public string? SmbUsername { get; set; }
    public string? SmbDomain { get; set; }
    public string? SmbPassword { get; set; }

    public string? WebDavUrl { get; set; }
    public string? WebDavUsername { get; set; }
    public string? WebDavPassword { get; set; }

    public string? SftpHost { get; set; }
    public int? SftpPort { get; set; }
    public string? SftpDirectory { get; set; }
    public string? SftpUsername { get; set; }
    public string? SftpPassword { get; set; }
    public string? SftpPrivateKey { get; set; }
    public bool? ResetSftpHostKey { get; set; }

    public string? FtpHost { get; set; }
    public int? FtpPort { get; set; }
    public string? FtpDirectory { get; set; }
    public string? FtpUsername { get; set; }
    public string? FtpPassword { get; set; }

    /// <summary><c>explicit</c> (FTPS with AUTH TLS, the default), <c>implicit</c> (FTPS on 990) or <c>none</c> (plain FTP).</summary>
    public string? FtpEncryption { get; set; }

    /// <summary>PUT: true forgets the pinned TLS certificate (another host or port forgets it too).</summary>
    public bool? ResetFtpCertificate { get; set; }

    public string? ResticRepository { get; set; }
    public string? ResticPassword { get; set; }
    public string? ResticEnv { get; set; }
}

/// <summary>
/// <c>/api/v1/backup-targets</c>: where backups are written (an SMB share, a WebDAV folder, an SFTP or FTP folder, a restic repository; the local
/// data volume is the implicit target <c>null</c>). The same <see cref="BackupTargetService"/> as the Settings page; secrets are never returned.
/// </summary>
public static class BackupTargetsApi
{
    public const int MaxNameLength = 200;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/backup-targets", ListAsync);
        api.MapGet("/backup-targets/{id:long}", GetAsync);
        api.MapPost("/backup-targets", CreateAsync);
        api.MapPut("/backup-targets/{id:long}", UpdateAsync);
        api.MapDelete("/backup-targets/{id:long}", DeleteAsync);
        api.MapPost("/backup-targets/{id:long}/test", TestAsync);
        api.MapPost("/backup-targets/test", TestInputAsync);
    }

    /// <summary>The API name of a type.</summary>
    public static string TypeName(BackupTargetType type) => type switch
    {
        BackupTargetType.Smb => "smb",
        BackupTargetType.WebDav => "webdav",
        BackupTargetType.Sftp => "sftp",
        BackupTargetType.Ftp => "ftp",
        BackupTargetType.Restic => "restic",
        _ => "local",
    };

    /// <summary>The type of an API name; null when unknown (local is not a target that can be made).</summary>
    public static BackupTargetType? ParseType(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "smb" => BackupTargetType.Smb,
        "webdav" => BackupTargetType.WebDav,
        "sftp" => BackupTargetType.Sftp,
        "ftp" => BackupTargetType.Ftp,
        "restic" => BackupTargetType.Restic,
        _ => null,
    };

    /// <summary>The contract shape of a target: its settings without a password or key, which only say whether one is stored.</summary>
    public static object ToDto(BackupTarget t, int? backups = null, IReadOnlyList<string>? schedules = null) => new
    {
        id = t.Id,
        name = t.Name,
        type = TypeName(t.Type),
        isDefault = t.IsDefault,
        managedBy = t.ManagedBy,
        createdAt = ApiResults.Utc(t.CreateDate),
        smbHost = t.SmbHost,
        smbShare = t.SmbShare,
        smbDirectory = t.SmbDirectory,
        smbUsername = t.SmbUsername,
        smbDomain = t.SmbDomain,
        hasSmbPassword = t.EncryptedSmbPassword is not null,
        webDavUrl = t.WebDavUrl,
        webDavUsername = t.WebDavUsername,
        hasWebDavPassword = t.EncryptedWebDavPassword is not null,
        sftpHost = t.SftpHost,
        sftpPort = t.Type == BackupTargetType.Sftp ? t.SftpPort ?? SftpBackupStorage.DefaultPort : (int?)null,
        sftpDirectory = t.SftpDirectory,
        sftpUsername = t.SftpUsername,
        hasSftpPassword = t.EncryptedSftpPassword is not null,
        hasSftpPrivateKey = t.EncryptedSftpPrivateKey is not null,
        sftpHostKey = t.SftpHostKeyFingerprint,
        ftpHost = t.FtpHost,
        ftpPort = t.Type == BackupTargetType.Ftp ? FtpBackupStorage.PortOf(t.FtpPort, t.FtpEncryption ?? FtpEncryption.Explicit) : (int?)null,
        ftpDirectory = t.FtpDirectory,
        ftpUsername = t.FtpUsername,
        hasFtpPassword = t.EncryptedFtpPassword is not null,
        ftpEncryption = t.Type == BackupTargetType.Ftp ? FtpBackupStorage.EncryptionName(t.FtpEncryption ?? FtpEncryption.Explicit) : null,
        ftpCertificate = t.FtpCertificateFingerprint,
        resticRepository = t.ResticRepository is null ? null : ResticSettings.Redact(t.ResticRepository),
        hasResticPassword = t.EncryptedResticPassword is not null,
        backupCount = backups,
        schedules,
    };

    /// <summary>The service input of a body, or the reason it is not one. <paramref name="type"/> wins over the body's (an update keeps the stored type).</summary>
    public static (BackupTargetInput? Input, string? Error) BuildInput(BackupTargetBody? body, BackupTargetType? type = null)
    {
        if (body is null)
        {
            return (null, "A JSON body is required.");
        }

        var parsed = type ?? ParseType(body.Type);
        if (parsed is null)
        {
            return (null, "type must be smb, webdav, sftp, ftp or restic.");
        }

        if (body.Type is not null && type is not null && ParseType(body.Type) != type)
        {
            return (null, "The type of a target cannot be changed; create a new target.");
        }

        var name = body.Name?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > MaxNameLength || name.Any(char.IsControl))
        {
            return (null, $"name must be 1-{MaxNameLength} characters without control characters.");
        }

        if (body.ManagedBy is { Length: > StacksApi.MaxManagedByLength })
        {
            return (null, $"managedBy is longer than {StacksApi.MaxManagedByLength} characters.");
        }

        var encryption = FtpBackupStorage.ParseEncryption(body.FtpEncryption);
        if (encryption is null)
        {
            return (null, "ftpEncryption must be explicit, implicit or none.");
        }

        return (new BackupTargetInput
        {
            Name = name,
            Type = parsed.Value,
            IsDefault = body.IsDefault ?? false,
            ManagedBy = body.ManagedBy,
            SmbHost = body.SmbHost,
            SmbShare = body.SmbShare,
            SmbDirectory = body.SmbDirectory,
            SmbUsername = body.SmbUsername,
            SmbDomain = body.SmbDomain,
            SmbPassword = body.SmbPassword,
            WebDavUrl = body.WebDavUrl,
            WebDavUsername = body.WebDavUsername,
            WebDavPassword = body.WebDavPassword,
            SftpHost = body.SftpHost,
            SftpPort = body.SftpPort,
            SftpDirectory = body.SftpDirectory,
            SftpUsername = body.SftpUsername,
            SftpPassword = body.SftpPassword,
            SftpPrivateKey = body.SftpPrivateKey,
            ResetSftpHostKey = body.ResetSftpHostKey ?? false,
            FtpHost = body.FtpHost,
            FtpPort = body.FtpPort,
            FtpDirectory = body.FtpDirectory,
            FtpUsername = body.FtpUsername,
            FtpPassword = body.FtpPassword,
            FtpEncryption = encryption.Value,
            ResetFtpCertificate = body.ResetFtpCertificate ?? false,
            ResticRepository = body.ResticRepository,
            ResticPassword = body.ResticPassword,
            ResticEnv = body.ResticEnv,
        }, null);
    }

    private static async Task<IResult> ListAsync(HttpContext http, BackupTargetService targets)
    {
        var list = new List<object>();
        foreach (var t in await targets.GetAllAsync(http.RequestAborted))
        {
            var (backups, schedules) = await targets.UsageAsync(t.Id, http.RequestAborted);
            list.Add(ToDto(t, backups, schedules));
        }

        return ApiResults.Ok(list);
    }

    private static async Task<IResult> GetAsync(HttpContext http, long id, BackupTargetService targets)
    {
        var target = await targets.GetAsync(id, http.RequestAborted);
        if (target is null)
        {
            return ApiResults.NotFound($"Backup target {id} not found.");
        }

        var (backups, schedules) = await targets.UsageAsync(id, http.RequestAborted);
        return ApiResults.Ok(ToDto(target, backups, schedules));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, BackupTargetService targets)
    {
        var (body, bodyError) = await ApiResults.ReadBodyAsync<BackupTargetBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var (input, error) = BuildInput(body);
        if (input is null)
        {
            return ApiResults.BadRequest(error!);
        }

        if (BackupTargetService.ValidateInput(input) is { } problem)
        {
            return ApiResults.BadRequest(problem);
        }

        var created = await targets.CreateAsync(input, http.RequestAborted);
        return Results.Json(ToDto(created, 0, Array.Empty<string>()), ApiResults.Json, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(HttpContext http, long id, BackupTargetService targets)
    {
        var (body, bodyError) = await ApiResults.ReadBodyAsync<BackupTargetBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var stored = await targets.GetAsync(id, http.RequestAborted);
        if (stored is null)
        {
            return ApiResults.NotFound($"Backup target {id} not found.");
        }

        var (input, error) = BuildInput(body, stored.Type);
        if (input is null)
        {
            return ApiResults.BadRequest(error!);
        }

        try
        {
            await targets.UpdateAsync(id, input, http.RequestAborted);
        }
        catch (ArgumentException ex)
        {
            return ApiResults.BadRequest(ex.Message.Split(" (Parameter", 2)[0]);
        }

        return await GetAsync(http, id, targets);
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, long id, BackupTargetService targets)
    {
        if (await targets.GetAsync(id, http.RequestAborted) is null)
        {
            return ApiResults.NotFound($"Backup target {id} not found.");
        }

        var (ok, message) = await targets.DeleteAsync(id, http.RequestAborted);
        return ok ? Results.NoContent() : ApiResults.Conflict(message);
    }

    private static async Task<IResult> TestAsync(HttpContext http, long id, BackupTargetService targets)
    {
        var target = await targets.GetAsync(id, http.RequestAborted);
        if (target is null)
        {
            return ApiResults.NotFound($"Backup target {id} not found.");
        }

        var (ok, message, certificate) = await targets.TestDetailedAsync(target, http.RequestAborted);
        var after = await targets.GetAsync(id, http.RequestAborted);
        return ApiResults.Ok(new { ok, message, sftpHostKey = after?.SftpHostKeyFingerprint, ftpCertificate = after?.FtpCertificateFingerprint ?? certificate });
    }

    private static async Task<IResult> TestInputAsync(HttpContext http, BackupTargetService targets)
    {
        var (body, bodyError) = await ApiResults.ReadBodyAsync<BackupTargetBody>(http.Request);
        if (bodyError is not null)
        {
            return bodyError;
        }

        BackupTarget? stored = null;
        if (body?.Id is { } id)
        {
            stored = await targets.GetAsync(id, http.RequestAborted);
            if (stored is null)
            {
                return ApiResults.NotFound($"Backup target {id} not found.");
            }
        }

        var (input, error) = BuildInput(body, stored?.Type);
        if (input is null)
        {
            return ApiResults.BadRequest(error!);
        }

        var problem = BackupTargetService.ValidateInput(input, stored?.EncryptedResticPassword is not null,
            stored is not null && (stored.EncryptedSftpPassword is not null || stored.EncryptedSftpPrivateKey is not null));
        if (problem is not null)
        {
            return ApiResults.Ok(new { ok = false, message = problem });
        }

        var (ok, message, certificate) = await targets.TestInputDetailedAsync(input, stored?.Id, http.RequestAborted);
        return ApiResults.Ok(new { ok, message, ftpCertificate = certificate });
    }
}
