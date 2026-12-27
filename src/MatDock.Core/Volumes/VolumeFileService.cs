using System.Text;
using MatDock.Core.Configuration;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using MatDock.Core.Ssh;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Volumes;

/// <summary>An entry of a folder: its name (a search: its path from the root), a folder or not, its size and when it was changed last (Unix seconds, 0 when unknown).</summary>
public sealed record VolumeFileEntry(string Name, bool IsDirectory, long Size, long Modified = 0);

public sealed record FileReadResult(string Content, bool Truncated, bool IsBinary, bool NonUtf8)
{
    /// <summary>Safe to edit &amp; save (a full, valid-UTF-8, non-binary text file).</summary>
    public bool Editable => !Truncated && !IsBinary && !NonUtf8;
}

/// <summary>Browses and edits files inside a Docker volume (via a throwaway busybox container) or inside a container
/// (docker exec), on the local socket or over SSH.</summary>
public sealed partial class VolumeFileService
{
    private readonly IHostSessionFactory _hostSessionFactory;
    private readonly EnvironmentService _environmentService;
    private readonly MatDockOptions _options;
    private readonly ILogger<VolumeFileService> _logger;

    public VolumeFileService(IHostSessionFactory hostSessionFactory, EnvironmentService environmentService, IOptions<MatDockOptions> options, ILogger<VolumeFileService> logger)
    {
        _hostSessionFactory = hostSessionFactory;
        _environmentService = environmentService;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<(IReadOnlyList<VolumeFileEntry> Entries, string? Error)> ListAsync(DockerEnvironment env, FileTarget target, string? relPath, CancellationToken ct = default)
    {
        if (!target.IsValid)
        {
            return (Array.Empty<VolumeFileEntry>(), target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (rel is null)
        {
            return (Array.Empty<VolumeFileEntry>(), "Invalid path.");
        }

        if (await NoShellAsync(env, target, ct))
        {
            return await ListViaCopyAsync(env, target, rel, ct);
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                var result = await RunAsync(client, VolumeFileCommands.List(head, _options.HelperImage, target, rel), ct);
                if (result.ExitStatus != 0)
                {
                    return (Array.Empty<VolumeFileEntry>(), "Directory could not be read.");
                }

                return (ParseListing(result.StdOut), null);
            }
        }
        catch (Exception ex)
        {
            return (Array.Empty<VolumeFileEntry>(), Describe(ex));
        }
    }

    public async Task<(FileReadResult? File, string? Error)> ReadAsync(DockerEnvironment env, FileTarget target, string relPath, CancellationToken ct = default)
    {
        if (!target.IsValid)
        {
            return (null, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(rel))
        {
            return (null, "No file specified.");
        }

        if (await NoShellAsync(env, target, ct))
        {
            return await ReadViaCopyAsync(env, target, rel, ct);
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                // Read the RAW bytes (not the UTF-8-decoded string) so truncation is measured in bytes
                // and non-UTF-8/binary files are detected exactly — a decoded string would hide both.
                using var cmd = client.CreateCommand(VolumeFileCommands.Read(head, _options.HelperImage, target, rel));
                var timeout = TimeSpan.FromSeconds(Math.Max(10, _options.SshTimeoutSeconds));
                cmd.CommandTimeout = timeout;
                cmd.BufferOutput = false; // read the raw file bytes live from stdout
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                var async = cmd.BeginExecute();
                byte[] bytes;
                using (var ms = new MemoryStream())
                {
                    await cmd.OutputStream.CopyToAsync(ms, cts.Token);
                    bytes = ms.ToArray();
                }
                cmd.EndExecute(async);

                if (cmd.ExitStatus != 0)
                {
                    return (null, "File could not be read (does it exist and is it a regular file?).");
                }

                return (ToReadResult(bytes), null);
            }
        }
        catch (Exception ex)
        {
            return (null, Describe(ex));
        }
    }

    /// <summary>The editor's view of up to <see cref="VolumeFileCommands.MaxReadBytes"/>+1 raw bytes.</summary>
    private static FileReadResult ToReadResult(byte[] bytes)
    {
        var truncated = bytes.Length > VolumeFileCommands.MaxReadBytes;
        var slice = truncated ? bytes[..VolumeFileCommands.MaxReadBytes] : bytes;
        var isBinary = Array.IndexOf(slice, (byte)0) >= 0;
        var nonUtf8 = !isBinary && !truncated && !IsStrictUtf8(slice);
        var content = isBinary ? string.Empty : Encoding.UTF8.GetString(slice);
        return new FileReadResult(content, truncated, isBinary, nonUtf8);
    }

    private static bool IsStrictUtf8(byte[] bytes)
    {
        try
        {
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public async Task<(bool Ok, string Message)> WriteAsync(DockerEnvironment env, FileTarget target, string relPath, string content, CancellationToken ct = default)
        => await NoShellAsync(env, target, ct)
            ? await CopyInAsync(env, target, relPath, (s, c) => ContainerCopyFiles.WriteTarAsync(s, Name(relPath), content, c), "Saved.", ct)
            : await MutateWithStdinAsync(env, target, relPath, content, ct);

    public async Task<(bool Ok, string Message)> MakeDirAsync(DockerEnvironment env, FileTarget target, string relPath, CancellationToken ct = default)
        => await NoShellAsync(env, target, ct)
            ? await CopyInAsync(env, target, relPath, (s, c) => ContainerCopyFiles.WriteTarAsync(s, Name(relPath), (Stream?)null, c), "Folder created.", ct, isNew: true)
            : await MutateAsync(env, target, relPath, VolumeFileCommands.MakeDir, "Folder created.", ct);

    public async Task<(bool Ok, string Message)> CreateFileAsync(DockerEnvironment env, FileTarget target, string relPath, CancellationToken ct = default)
        => await NoShellAsync(env, target, ct)
            ? await CopyInAsync(env, target, relPath, (s, c) => ContainerCopyFiles.WriteTarAsync(s, Name(relPath), string.Empty, c), "File created.", ct, isNew: true)
            : await MutateAsync(env, target, relPath, VolumeFileCommands.CreateFile, "File created.", ct);

    public async Task<(bool Ok, string Message)> DeleteAsync(DockerEnvironment env, FileTarget target, string relPath, CancellationToken ct = default)
    {
        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(rel))
        {
            return (false, "The root folder cannot be deleted.");
        }

        return await CopyOnlyAsync(env, target, ct) is { } copyOnly
            ? (false, copyOnly)
            : await MutateAsync(env, target, relPath, VolumeFileCommands.Delete, "Deleted.", ct);
    }

    public async Task<(bool Ok, string Message)> MoveAsync(DockerEnvironment env, FileTarget target, string srcRel, string dstRel, CancellationToken ct = default)
        => await CopyOnlyAsync(env, target, ct) is { } copyOnly
            ? (false, copyOnly)
            : await Mutate2Async(env, target, srcRel, dstRel, VolumeFileCommands.Move, "Moved/renamed.", ct);

    public async Task<(bool Ok, string Message)> CopyAsync(DockerEnvironment env, FileTarget target, string srcRel, string dstRel, CancellationToken ct = default)
        => await CopyOnlyAsync(env, target, ct) is { } copyOnly
            ? (false, copyOnly)
            : await Mutate2Async(env, target, srcRel, dstRel, VolumeFileCommands.Copy, "Copied.", ct);

    /// <summary>Streams a file's raw bytes from the volume or container into <paramref name="output"/> (no size cap; for downloads).</summary>
    public async Task<(bool Ok, string Error)> DownloadAsync(DockerEnvironment env, FileTarget target, string relPath, Stream output, CancellationToken ct = default)
    {
        if (!target.IsValid)
        {
            return (false, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(rel))
        {
            return (false, "No file specified.");
        }

        if (await NoShellAsync(env, target, ct))
        {
            return await CopyOutAsync(env, target, rel, folder: false, s => ContainerCopyFiles.ExtractFileAsync(s, output, null, ct), ct);
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct, transfer: true);
            using (client)
            {
                using var cmd = client.CreateCommand(VolumeFileCommands.ReadAll(head, _options.HelperImage, target, rel));
                // Downloads can be large; allow more time than a normal command and stream straight through.
                var timeout = TimeSpan.FromSeconds(Math.Max(300, _options.SshTimeoutSeconds));
                cmd.CommandTimeout = timeout;
                cmd.BufferOutput = false;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);

                var async = cmd.BeginExecute();
                await cmd.OutputStream.CopyToAsync(output, cts.Token);
                cmd.EndExecute(async);
                return cmd.ExitStatus == 0 ? (true, string.Empty) : (false, "File could not be read.");
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    /// <summary>Streams uploaded bytes from <paramref name="source"/> into a (new or overwritten) file in the volume or container.</summary>
    public async Task<(bool Ok, string Message)> UploadAsync(DockerEnvironment env, FileTarget target, string relPath, Stream source, CancellationToken ct = default)
    {
        if (!target.IsValid)
        {
            return (false, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(rel))
        {
            return (false, "Invalid path.");
        }

        if (await NoShellAsync(env, target, ct))
        {
            return await CopyInAsync(env, target, rel, (s, c) => ContainerCopyFiles.WriteTarAsync(s, Name(rel), source, c), "Uploaded.", ct);
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct, transfer: true);
            using (client)
            {
                using var cmd = client.CreateCommand(VolumeFileCommands.Write(head, _options.HelperImage, target, rel));
                cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Max(300, _options.SshTimeoutSeconds));
                // SSH.NET 2026: create the input stream only AFTER BeginExecute opened the channel.
                var async = cmd.BeginExecute();
                var input = cmd.CreateInputStream();
                await source.CopyToAsync(input, ct);
                input.Close();
                cmd.EndExecute(async);
                return cmd.ExitStatus == 0 ? (true, "Uploaded.") : (false, "Upload failed.");
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    /// <summary>
    /// What a path of a volume is: a folder, a file with its size, or nothing (null with no error). A path that leads out of the volume through a link is an error.
    /// </summary>
    public async Task<(VolumeFileEntry? Entry, string? Error)> StatAsync(DockerEnvironment env, FileTarget target, string? relPath, CancellationToken ct = default)
    {
        if (!target.IsValid)
        {
            return (null, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (rel is null)
        {
            return (null, "Invalid path.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                var result = await RunAsync(client, VolumeFileCommands.Stat(head, _options.HelperImage, target, rel), ct);
                if (result.ExitStatus == 2)
                {
                    return (null, null);
                }

                if (result.ExitStatus != 0)
                {
                    return (null, result.StdErr.Contains("OUTSIDE") ? "The path leads out of the volume (a link to somewhere else)." : MapError(result));
                }

                var name = rel.Contains('/') ? rel[(rel.LastIndexOf('/') + 1)..] : rel;
                return (ParseStat(result.StdOut, name), null);
            }
        }
        catch (Exception ex)
        {
            return (null, Describe(ex));
        }
    }

    // ---- shared plumbing ----

    private async Task<(bool Ok, string Message)> MutateAsync(DockerEnvironment env, FileTarget target, string relPath,
        Func<string, string, FileTarget, string, string> build, string okMessage, CancellationToken ct)
    {
        if (!target.IsValid)
        {
            return (false, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (rel is null)
        {
            return (false, "Invalid path.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                var result = await RunAsync(client, build(head, _options.HelperImage, target, rel), ct);
                return result.ExitStatus == 0 ? (true, okMessage) : (false, MapError(result));
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    private async Task<(bool Ok, string Message)> Mutate2Async(DockerEnvironment env, FileTarget target, string srcRel, string dstRel,
        Func<string, string, FileTarget, string, string, string> build, string okMessage, CancellationToken ct)
    {
        if (!target.IsValid)
        {
            return (false, target.InvalidMessage);
        }

        var src = VolumeFileCommands.NormalizeRelPath(srcRel);
        var dst = VolumeFileCommands.NormalizeRelPath(dstRel);
        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst))
        {
            return (false, "Invalid source or target path.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                var result = await RunAsync(client, build(head, _options.HelperImage, target, src, dst), ct);
                return result.ExitStatus == 0 ? (true, okMessage) : (false, MapError(result));
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    private async Task<(bool Ok, string Message)> MutateWithStdinAsync(DockerEnvironment env, FileTarget target, string relPath, string content, CancellationToken ct)
    {
        if (!target.IsValid)
        {
            return (false, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(rel))
        {
            return (false, "Invalid path.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                using var cmd = client.CreateCommand(VolumeFileCommands.Write(head, _options.HelperImage, target, rel));
                cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Max(10, _options.SshTimeoutSeconds));
                // SSH.NET 2026: create the input stream only AFTER BeginExecute opened the channel.
                var async = cmd.BeginExecute();
                var input = cmd.CreateInputStream();
                var bytes = Encoding.UTF8.GetBytes(content);
                await input.WriteAsync(bytes, ct);
                input.Close();
                cmd.EndExecute(async);
                return cmd.ExitStatus == 0 ? (true, "Saved.") : (false, "Save failed.");
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    private async Task<(string Head, IHostSession Client)> ConnectAsync(DockerEnvironment env, CancellationToken ct, bool transfer = false)
    {
        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var client = transfer ? _hostSessionFactory.CreateForTransfer(settings) : _hostSessionFactory.Create(settings);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, settings.TimeoutSeconds)));
        await client.ConnectAsync(cts.Token);
        return (head, client);
    }

    private async Task<(int ExitStatus, string StdOut, string StdErr)> RunAsync(IHostSession client, string command, CancellationToken ct)
    {
        using var cmd = client.CreateCommand(command);
        var timeout = TimeSpan.FromSeconds(Math.Max(10, _options.SshTimeoutSeconds));
        cmd.CommandTimeout = timeout;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        await cmd.ExecuteAsync(cts.Token);
        return (cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
    }

    private static string MapError((int ExitStatus, string StdOut, string StdErr) r)
    {
        var err = r.StdErr;
        if (err.Contains("EXISTS")) return "Already exists.";
        if (err.Contains("NOTEMPTY")) return "The target folder is not empty.";
        if (err.Contains("NOTAFILE")) return "Not a regular file.";
        if (err.Contains("OUTSIDE")) return "The path leads out of the volume (a link to somewhere else).";
        return DockerErrorMessages.FirstLine(err) ?? "Action failed.";
    }

    private string Describe(Exception ex)
    {
        _logger.LogInformation(ex, "Volume file operation failed.");
        return DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}";
    }

    /// <summary>
    /// The lines of a listing or a search, <c>type TAB size TAB modified TAB name</c> (the name last, so it may hold anything but a line break; an older line without the
    /// time has three fields). Folders first, then by name.
    /// </summary>
    public static IReadOnlyList<VolumeFileEntry> ParseListing(string output)
    {
        var entries = new List<VolumeFileEntry>();
        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split('\t', 4);
            if (parts.Length < 3 || parts[0] is not ("d" or "f"))
            {
                continue;
            }

            long.TryParse(parts[1], out var size);
            long modified = 0;
            if (parts.Length == 4)
            {
                long.TryParse(parts[2], out modified);
            }

            var name = parts.Length == 4 ? parts[3] : parts[2];
            if (name.Length > 0)
            {
                entries.Add(new VolumeFileEntry(name, parts[0] == "d", size, modified));
            }
        }

        return entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The line of a stat, <c>d 0 &lt;modified&gt;</c> or <c>f &lt;size&gt; &lt;modified&gt;</c> (an older one without the time).</summary>
    public static VolumeFileEntry ParseStat(string output, string name)
    {
        var parts = output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        long.TryParse(parts.Length > 1 ? parts[1] : "0", out var size);
        long.TryParse(parts.Length > 2 ? parts[2] : "0", out var modified);
        return new VolumeFileEntry(name, parts.Length > 0 && parts[0] == "d", size, modified);
    }
}
