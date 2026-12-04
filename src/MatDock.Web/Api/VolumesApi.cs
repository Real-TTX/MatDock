using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Volumes;

namespace MatDock.Web.Api;

/// <summary>Body of <c>POST /api/v1/volumes</c>, <c>PUT /volumes/{name}</c> and <c>POST /volumes/test</c>: the settings plus the name and the mark.</summary>
public sealed class VolumeBody
{
    public string? Name { get; set; }

    /// <summary>Set on create (e.g. <c>matos</c>); a change and a removal through the API must name the same.</summary>
    public string? ManagedBy { get; set; }

    public string? Kind { get; set; }
    public string? Description { get; set; }

    /// <summary>The folder of the host a <c>folder</c> volume binds (apiVersion 13).</summary>
    public string? FolderPath { get; set; }

    public string? SmbHost { get; set; }
    public string? SmbShare { get; set; }
    public string? SmbPath { get; set; }
    public string? SmbUsername { get; set; }
    public string? SmbPassword { get; set; }
    public string? SmbDomain { get; set; }
    public string? SmbVersion { get; set; }
    public string? NfsServer { get; set; }
    public string? NfsPath { get; set; }
    public string? NfsVersion { get; set; }
    public bool? ReadOnly { get; set; }
    public string? Options { get; set; }

    public VolumeShareInput ToInput() => new()
    {
        Kind = Kind,
        Description = Description,
        FolderPath = FolderPath,
        SmbHost = SmbHost,
        SmbShare = SmbShare,
        SmbPath = SmbPath,
        SmbUsername = SmbUsername,
        SmbPassword = SmbPassword,
        SmbDomain = SmbDomain,
        SmbVersion = SmbVersion,
        NfsServer = NfsServer,
        NfsPath = NfsPath,
        NfsVersion = NfsVersion,
        ReadOnly = ReadOnly == true,
        Options = Options,
    };
}

/// <summary>Body of <c>POST /volumes/{name}/files/folder</c> and <c>/move</c>.</summary>
public sealed class VolumeFileBody
{
    public string? Path { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
}

/// <summary>Body of <c>POST /volumes/transfer</c>: from a place of one volume to a place of another (or the same); <c>move</c> removes the source afterwards.</summary>
public sealed class VolumeTransferBody
{
    public string? FromVolume { get; set; }
    public string? From { get; set; }
    public string? ToVolume { get; set; }
    public string? To { get; set; }
    public bool Move { get; set; }
}

/// <summary>
/// <c>/api/v1/volumes</c> (apiVersion 9): the volumes of an environment with their users, sizes and share settings (never a password), local volumes and
/// network shares (SMB/CIFS, NFS) made, changed, tested and removed, and the files of a volume: list, read, download, upload, new folder, move, delete. Every
/// path stays inside the volume (no <c>..</c>, no link out of it: <see cref="VolumeFileCommands"/>). apiVersion 13: a folder of the host as a volume
/// (<c>kind: folder</c>, <c>folderPath</c>) and the free space of the filesystem of a volume (<c>GET /volumes/{name}/space</c>).
/// </summary>
public static class VolumesApi
{
    /// <summary>The largest upload one request may carry (MatOS keeps its own, lower limit).</summary>
    public const long MaxUploadBytes = 4L * 1024 * 1024 * 1024;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/volumes", ListAsync).WithSummary("The volumes of an environment: kind, users, share settings without the password; ?size=true adds the sizes.");
        api.MapGet("/volumes/{name}", GetAsync).WithSummary("One volume (?size=true with its size).");
        api.MapPost("/volumes", CreateAsync).WithSummary("Makes a local volume, a folder of the host or a network share (SMB, NFS) with a mark.");
        api.MapPut("/volumes/{name}", ReplaceAsync).WithSummary("Changes a share or a folder no container uses (made again with the same name; a blank password keeps the stored one).");
        api.MapDelete("/volumes/{name}", RemoveAsync).WithSummary("Removes a volume no container uses (?managedBy= only one with that mark).");
        api.MapPost("/volumes/test", TestInputAsync).WithSummary("Mounts the settings of a share or a folder once in a helper: does it work, can it be written.");
        api.MapPost("/volumes/{name}/test", TestAsync).WithSummary("Mounts a saved volume in a helper: does it work, can it be written.");
        api.MapGet("/volumes/{name}/space", SpaceAsync).WithSummary("The size, use and free space of the filesystem the volume lives on (apiVersion 13).");

        api.MapGet("/volumes/{name}/files", ListFilesAsync).WithSummary("The entries of a folder of the volume (?path=).");
        api.MapGet("/volumes/{name}/files/stat", StatAsync).WithSummary("Whether a path is a folder or a file, and its size.");
        api.MapGet("/volumes/{name}/files/read", ReadAsync).WithSummary("The beginning of a text file (at most 512 KB) for a preview.");
        api.MapGet("/volumes/{name}/files/download", DownloadAsync).WithSummary("A file as it is.");
        api.MapPut("/volumes/{name}/files", UploadAsync).WithSummary("Writes the body into a file (?path=; an existing file is replaced, ?overwrite=false refuses).")
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxUploadBytes));
        api.MapPost("/volumes/{name}/files/folder", MakeFolderAsync).WithSummary("Makes a folder ({path}).");
        api.MapPost("/volumes/{name}/files/move", MoveAsync).WithSummary("Moves or renames ({from, to}); the target must not exist.");
        api.MapDelete("/volumes/{name}/files", DeleteFileAsync).WithSummary("Deletes a file or a folder with all it holds (?path=).");

        // apiVersion 11: the file manager of MatOS.
        api.MapPost("/volumes/{name}/files/copy", CopyAsync).WithSummary("Copies a file or folder within the volume ({from, to}); the target must not exist.");
        api.MapPost("/volumes/transfer", TransferAsync).WithSummary("Copies or moves a file or folder to another volume ({fromVolume, from, toVolume, to, move}); never overwrites. May take long.");
        api.MapGet("/volumes/{name}/files/archive", ArchiveAsync).WithSummary("A zip of entries of one folder (?path= once per entry), made as it streams.");
        api.MapGet("/volumes/{name}/files/search", SearchAsync).WithSummary("The entries below a folder whose names hold ?q= (at most 500; more=true when there are more).");
    }

    /// <summary>What the API says of a volume: never the password, only whether one is stored.</summary>
    public static object ToDto(VolumeInfo v)
    {
        var s = v.Settings;
        return new
        {
            name = v.Name,
            driver = v.Driver,
            kind = VolumeShares.Name(s.Kind),
            mountpoint = v.Mountpoint,
            createdAt = v.CreatedAt,
            managedBy = v.ManagedBy,
            description = v.Description,
            stack = v.Stack,
            composeVolume = v.Labels.TryGetValue(VolumeShares.ComposeVolumeLabel, out var cv) ? cv : null,
            inUse = v.InUse,
            containers = v.Containers,
            sizeBytes = v.SizeBytes,
            labels = v.Labels.Where(l => !l.Key.StartsWith("com.docker.compose.", StringComparison.Ordinal)).ToDictionary(l => l.Key, l => l.Value),
            options = VolumeShares.Redact(v.Options),
            readOnly = s.ReadOnly,
            smbHost = s.Kind == VolumeKind.Smb ? s.Host : null,
            smbShare = s.Share,
            smbPath = s.Kind == VolumeKind.Smb ? s.Path : null,
            smbUsername = s.Username,
            smbDomain = s.Domain,
            smbVersion = s.Kind == VolumeKind.Smb ? s.Version : null,
            hasSmbPassword = s.HasPassword,
            nfsServer = s.Kind == VolumeKind.Nfs ? s.Host : null,
            nfsPath = s.Kind == VolumeKind.Nfs ? s.Path : null,
            nfsVersion = s.Kind == VolumeKind.Nfs ? s.Version : null,
            folderPath = s.Kind == VolumeKind.Folder ? s.Path : null,
            extraOptions = s.Options,
        };
    }

    private static async Task<IResult> SpaceAsync(HttpContext http, string name, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (found, space, spaceError) = await inventory.SpaceAsync(env, name, http.RequestAborted);
        if (!found)
        {
            return ApiResults.NotFound($"Volume '{name}' not found.");
        }

        return space is { } s
            ? ApiResults.Ok(new { totalBytes = s.Total, usedBytes = s.Used, freeBytes = s.Free })
            : ApiResults.BadGateway(spaceError ?? "The free space of the volume could not be read.");
    }

    private static async Task<IResult> ListAsync(HttpContext http, bool? size, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            return ApiResults.Ok((await inventory.ListAsync(env, size == true, http.RequestAborted)).Select(ToDto));
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> GetAsync(HttpContext http, string name, bool? size, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            return await inventory.GetAsync(env, name, size == true, http.RequestAborted) is { } volume
                ? ApiResults.Ok(ToDto(volume))
                : ApiResults.NotFound($"Volume '{name}' not found.");
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> CreateAsync(HttpContext http, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        if (body?.Name is not { Length: > 0 } name)
        {
            return ApiResults.BadRequest("The name of the volume is missing.");
        }

        var (ok, message) = await inventory.CreateAsync(env, name.Trim(), body.ToInput(), body.ManagedBy?.Trim(), http.RequestAborted);
        if (!ok)
        {
            return message.Contains("exists already", StringComparison.Ordinal) ? ApiResults.Conflict(message) : ApiResults.BadRequest(message);
        }

        var created = await inventory.GetAsync(env, name.Trim(), size: false, http.RequestAborted);
        return created is null ? ApiResults.Ok(new { ok, message }) : Results.Json(ToDto(created), ApiResults.Json, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ReplaceAsync(HttpContext http, string name, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        body ??= new VolumeBody();
        var (ok, status, message) = await inventory.ReplaceAsync(env, name, body.ToInput(), body.ManagedBy?.Trim(), http.RequestAborted);
        if (!ok)
        {
            return ApiResults.Error(status, message);
        }

        return await inventory.GetAsync(env, name, size: false, http.RequestAborted) is { } changed ? ApiResults.Ok(ToDto(changed)) : ApiResults.Ok(new { ok, message });
    }

    private static async Task<IResult> RemoveAsync(HttpContext http, string name, string? managedBy, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (ok, status, message) = await inventory.RemoveAsync(env, name, managedBy?.Trim(), http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message }) : ApiResults.Error(status, message);
    }

    private static async Task<IResult> TestInputAsync(HttpContext http, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        body ??= new VolumeBody();
        try
        {
            var (ok, message) = await inventory.TestAsync(env, body.ToInput(), body.Name?.Trim(), http.RequestAborted);
            return ApiResults.Ok(new { ok, message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResults.Ok(new { ok = false, message = ex.Message });
        }
    }

    private static async Task<IResult> TestAsync(HttpContext http, string name, EnvironmentService environments, VolumeInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            var (ok, message) = await inventory.TestAsync(env, name, http.RequestAborted);
            return ApiResults.Ok(new { ok, message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ApiResults.Ok(new { ok = false, message = ex.Message });
        }
    }

    // ---------------------------------------------------------------- files

    private static async Task<(DockerEnvironment? Env, IResult? Error)> VolumeAsync(HttpContext http, string name, EnvironmentService environments)
    {
        if (!VolumeCommands.IsValidVolumeName(name))
        {
            return (null, ApiResults.BadRequest("Invalid volume name."));
        }

        return await MatDockApi.ResolveEnvironmentAsync(http, environments);
    }

    private static IResult Refused(string message)
        => message.Contains("leads out", StringComparison.Ordinal) ? ApiResults.Error(StatusCodes.Status403Forbidden, message)
            : message.Contains("Already exists", StringComparison.Ordinal) ? ApiResults.Conflict(message)
            : message.Contains("Invalid", StringComparison.Ordinal) ? ApiResults.BadRequest(message)
            : ApiResults.Conflict(message);

    private static async Task<IResult> ListFilesAsync(HttpContext http, string name, string? path, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var rel = VolumeFileCommands.NormalizeRelPath(path);
        if (rel is null)
        {
            return ApiResults.BadRequest("Invalid path.");
        }

        var target = FileTarget.ForVolume(name);
        if (rel.Length > 0)
        {
            var (entry, statError) = await files.StatAsync(env, target, rel, http.RequestAborted);
            if (statError is not null)
            {
                return Refused(statError);
            }

            if (entry is not { IsDirectory: true })
            {
                return ApiResults.NotFound("There is no such folder.");
            }
        }

        var (entries, listError) = await files.ListAsync(env, target, rel, http.RequestAborted);
        return listError is not null
            ? ApiResults.BadGateway(listError)
            : ApiResults.Ok(new { path = rel, entries = entries.Select(e => new { name = e.Name, isDirectory = e.IsDirectory, size = e.Size, modified = e.Modified }) });
    }

    private static async Task<IResult> StatAsync(HttpContext http, string name, string? path, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (entry, statError) = await files.StatAsync(env, FileTarget.ForVolume(name), path, http.RequestAborted);
        return statError is not null ? Refused(statError)
            : entry is null ? ApiResults.NotFound("There is nothing at this path.")
            : ApiResults.Ok(new { name = entry.Name, isDirectory = entry.IsDirectory, size = entry.Size, modified = entry.Modified });
    }

    private static async Task<IResult> ReadAsync(HttpContext http, string name, string? path, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (entry, statError) = await files.StatAsync(env, FileTarget.ForVolume(name), path, http.RequestAborted);
        if (statError is not null)
        {
            return Refused(statError);
        }

        if (entry is not { IsDirectory: false })
        {
            return ApiResults.NotFound("There is no such file.");
        }

        var (file, readError) = await files.ReadAsync(env, FileTarget.ForVolume(name), path ?? string.Empty, http.RequestAborted);
        return file is null
            ? ApiResults.BadGateway(readError ?? "The file could not be read.")
            : ApiResults.Ok(new { content = file.Content, truncated = file.Truncated, isBinary = file.IsBinary, nonUtf8 = file.NonUtf8, size = entry.Size });
    }

    private static async Task DownloadAsync(HttpContext http, string name, string? path, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            await error!.ExecuteAsync(http);
            return;
        }

        var target = FileTarget.ForVolume(name);
        var (entry, statError) = await files.StatAsync(env, target, path, http.RequestAborted);
        if (statError is not null || entry is not { IsDirectory: false })
        {
            await (statError is not null ? Refused(statError) : ApiResults.NotFound("There is no such file.")).ExecuteAsync(http);
            return;
        }

        http.Response.ContentType = "application/octet-stream";
        http.Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = entry.Name, DispositionType = "attachment" }.ToString();
        http.Response.Headers.AcceptRanges = "bytes";

        // apiVersion 11: a part of the file (a video that seeks, a PDF that reads a page); several parts in one request get the whole file.
        var range = VolumeFileCommands.ParseRange(http.Request.Headers.Range.ToString(), entry.Size);
        if (range is { Length: <= 0 })
        {
            http.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            http.Response.Headers.ContentRange = $"bytes */{entry.Size}";
            return;
        }

        if (range is { } part)
        {
            http.Response.StatusCode = StatusCodes.Status206PartialContent;
            http.Response.ContentLength = part.Length;
            http.Response.Headers.ContentRange = $"bytes {part.Offset}-{part.Offset + part.Length - 1}/{entry.Size}";
            if (!(await files.DownloadRangeAsync(env, target, path ?? string.Empty, part.Offset, part.Length, http.Response.Body, http.RequestAborted)).Ok)
            {
                http.Abort();
            }

            return;
        }

        http.Response.ContentLength = entry.Size;
        var (ok, downloadError) = await files.DownloadAsync(env, target, path ?? string.Empty, http.Response.Body, http.RequestAborted);
        if (!ok)
        {
            // The header is gone already: the caller sees a short body.
            http.Abort();
            _ = downloadError;
        }
    }

    private static async Task<IResult> UploadAsync(HttpContext http, string name, string? path, bool? overwrite, bool? append, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var target = FileTarget.ForVolume(name);
        var rel = VolumeFileCommands.NormalizeRelPath(path);
        if (string.IsNullOrEmpty(rel))
        {
            return ApiResults.BadRequest("Invalid path.");
        }

        if (append == true)
        {
            // apiVersion 11: one part of an upload in parts, added to the end (the file is made by the first part); the answer says how long it is now.
            var (appended, appendMessage) = await files.AppendAsync(env, target, rel, http.Request.Body, http.RequestAborted);
            if (!appended)
            {
                return Refused(appendMessage);
            }

            var (now, _) = await files.StatAsync(env, target, rel, http.RequestAborted);
            return ApiResults.Ok(new { ok = true, message = appendMessage, path = rel, size = now?.Size });
        }

        var (entry, statError) = await files.StatAsync(env, target, rel, http.RequestAborted);
        if (statError is not null)
        {
            return Refused(statError);
        }

        if (entry is { IsDirectory: true })
        {
            return ApiResults.Conflict("A folder of that name exists.");
        }

        if (entry is not null && overwrite == false)
        {
            return ApiResults.Conflict("A file of that name exists.");
        }

        var (ok, message) = await files.UploadAsync(env, target, rel, http.Request.Body, http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message, path = rel }) : Refused(message);
    }

    private static async Task<IResult> MakeFolderAsync(HttpContext http, string name, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeFileBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        if (string.IsNullOrEmpty(VolumeFileCommands.NormalizeRelPath(body?.Path)))
        {
            return ApiResults.BadRequest("Invalid path.");
        }

        var (ok, message) = await files.MakeDirAsync(env, FileTarget.ForVolume(name), body!.Path!, http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message }) : Refused(message);
    }

    private static async Task<IResult> MoveAsync(HttpContext http, string name, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeFileBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        var from = VolumeFileCommands.NormalizeRelPath(body?.From);
        var to = VolumeFileCommands.NormalizeRelPath(body?.To);
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
        {
            return ApiResults.BadRequest("Invalid source or target path.");
        }

        if (to == from || to.StartsWith(from + "/", StringComparison.Ordinal))
        {
            return ApiResults.BadRequest("A folder cannot be moved into itself.");
        }

        var (ok, message) = await files.MoveAsync(env, FileTarget.ForVolume(name), from, to, http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message }) : Refused(message);
    }

    private static async Task<IResult> DeleteFileAsync(HttpContext http, string name, string? path, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (ok, message) = await files.DeleteAsync(env, FileTarget.ForVolume(name), path ?? string.Empty, http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message }) : Refused(message);
    }

    // ---------------------------------------------------------------- the file manager (apiVersion 11)

    private static async Task<IResult> CopyAsync(HttpContext http, string name, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeFileBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        var from = VolumeFileCommands.NormalizeRelPath(body?.From);
        var to = VolumeFileCommands.NormalizeRelPath(body?.To);
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
        {
            return ApiResults.BadRequest("Invalid source or target path.");
        }

        if (to == from || to.StartsWith(from + "/", StringComparison.Ordinal))
        {
            return ApiResults.BadRequest("A folder cannot be copied into itself.");
        }

        // The command refuses an existing target only for a move; a copy is checked here (cp would copy into a folder of that name).
        var (existing, statError) = await files.StatAsync(env, FileTarget.ForVolume(name), to, http.RequestAborted);
        if (statError is not null)
        {
            return Refused(statError);
        }

        if (existing is not null)
        {
            return ApiResults.Conflict("Already exists.");
        }

        var (ok, message) = await files.CopyAsync(env, FileTarget.ForVolume(name), from, to, http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message }) : Refused(message);
    }

    private static async Task<IResult> TransferAsync(HttpContext http, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<VolumeTransferBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        if (body is null || !VolumeCommands.IsValidVolumeName(body.FromVolume ?? string.Empty) || !VolumeCommands.IsValidVolumeName(body.ToVolume ?? string.Empty))
        {
            return ApiResults.BadRequest("Name both volumes.");
        }

        var (ok, message) = await files.TransferAsync(env, body.FromVolume!, body.From, body.ToVolume!, body.To, body.Move, http.RequestAborted);
        return ok ? ApiResults.Ok(new { ok, message }) : message.StartsWith("Invalid", StringComparison.Ordinal) || message.StartsWith("Name ", StringComparison.Ordinal) || message.Contains("into itself", StringComparison.Ordinal)
            ? ApiResults.BadRequest(message)
            : Refused(message);
    }

    private static async Task ArchiveAsync(HttpContext http, string name, string[]? path, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            await error!.ExecuteAsync(http);
            return;
        }

        var paths = (path ?? []).Select(VolumeFileCommands.NormalizeRelPath).ToList();
        if (paths.Count == 0 || paths.Any(string.IsNullOrEmpty))
        {
            await ApiResults.BadRequest("Name the files and folders (?path=, not the root).").ExecuteAsync(http);
            return;
        }

        static string Parent(string p) => p.LastIndexOf('/') is var i && i > 0 ? p[..i] : string.Empty;
        static string Leaf(string p) => p.LastIndexOf('/') is var i && i >= 0 ? p[(i + 1)..] : p;
        var folder = Parent(paths[0]!);
        if (paths.Any(p => Parent(p!) != folder))
        {
            await ApiResults.BadRequest("The entries of a zip are of one folder.").ExecuteAsync(http);
            return;
        }

        var names = paths.Select(p => Leaf(p!)).Distinct(StringComparer.Ordinal).ToList();
        var zipName = (names.Count == 1 ? names[0] : folder.Length == 0 ? name : Leaf(folder)) + ".zip";
        http.Response.ContentType = "application/zip";
        http.Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { FileName = zipName, DispositionType = "attachment" }.ToString();

        // ZipArchive writes synchronously into the stream it is given.
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>() is { } control)
        {
            control.AllowSynchronousIO = true;
        }

        var (ok, _) = await files.ArchiveAsync(env, name, folder, names, http.Response.Body, http.RequestAborted);
        if (!ok)
        {
            // The zip is cut short: the caller sees a broken file, not one that seems complete.
            http.Abort();
        }
    }

    private static async Task<IResult> SearchAsync(HttpContext http, string name, string? path, string? q, EnvironmentService environments, VolumeFileService files)
    {
        var (env, error) = await VolumeAsync(http, name, environments);
        if (env is null)
        {
            return error!;
        }

        var (entries, more, searchError) = await files.SearchAsync(env, name, path, q, http.RequestAborted);
        return searchError is not null
            ? (searchError.StartsWith("Invalid", StringComparison.Ordinal) || searchError.StartsWith("Type", StringComparison.Ordinal) ? ApiResults.BadRequest(searchError) : Refused(searchError))
            : ApiResults.Ok(new { path = VolumeFileCommands.NormalizeRelPath(path), more, entries = entries.Select(e => new { path = e.Name, isDirectory = e.IsDirectory, size = e.Size, modified = e.Modified }) });
    }
}
