using System.Formats.Tar;
using System.IO.Compression;
using MatDock.Core.Entities;

namespace MatDock.Core.Volumes;

/// <summary>
/// The file manager's work on a volume (apiVersion 11): a part of a file, the parts of a large upload, a zip, a search and copying or moving between volumes
/// (<see cref="VolumeFileCommands"/>). Volumes only: the file system of a container keeps the browser's tools.
/// </summary>
public sealed partial class VolumeFileService
{
    /// <summary>How long a copy or move between volumes may take.</summary>
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromHours(12);

    /// <summary>Streams <paramref name="length"/> bytes of a file from <paramref name="offset"/> into <paramref name="output"/> (a Range request).</summary>
    public async Task<(bool Ok, string Error)> DownloadRangeAsync(DockerEnvironment env, FileTarget target, string relPath, long offset, long length, Stream output, CancellationToken ct = default)
    {
        if (!target.IsValid)
        {
            return (false, target.InvalidMessage);
        }

        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(rel) || target.IsContainer)
        {
            return (false, "No file specified.");
        }

        return await StreamOutAsync(env, head => VolumeFileCommands.ReadRange(head, _options.HelperImage, target, rel, offset, length), output, ct);
    }

    /// <summary>Appends the bytes of <paramref name="source"/> to a file of a volume (made when missing): one part of an upload in parts.</summary>
    public async Task<(bool Ok, string Message)> AppendAsync(DockerEnvironment env, FileTarget target, string relPath, Stream source, CancellationToken ct = default)
    {
        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (!target.IsValid || target.IsContainer || string.IsNullOrEmpty(rel))
        {
            return (false, "Invalid path.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct, transfer: true);
            using (client)
            {
                using var cmd = client.CreateCommand(VolumeFileCommands.Append(head, _options.HelperImage, target, rel));
                cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Max(300, _options.SshTimeoutSeconds));
                var async = cmd.BeginExecute();
                var input = cmd.CreateInputStream();
                await source.CopyToAsync(input, ct);
                input.Close();
                cmd.EndExecute(async);
                return cmd.ExitStatus == 0 ? (true, "Appended.") : (false, MapError((cmd.ExitStatus ?? -1, string.Empty, cmd.Error ?? string.Empty)));
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    /// <summary>
    /// Writes a zip of entries of one folder into <paramref name="output"/>: the helper sends a tar, which becomes the zip as it comes (nothing is kept on disk).
    /// Folders keep their structure, links are left out. Returns false when nothing could be read (the zip is then cut short).
    /// </summary>
    public async Task<(bool Ok, string Error)> ArchiveAsync(DockerEnvironment env, string volume, string folderRel, IReadOnlyList<string> names, Stream output, CancellationToken ct = default)
    {
        if (!VolumeCommands.IsValidVolumeName(volume) || VolumeFileCommands.NormalizeRelPath(folderRel) is not { } folder || names.Count == 0)
        {
            return (false, "Invalid path.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct, transfer: true);
            using (client)
            {
                using var cmd = client.CreateCommand(VolumeFileCommands.Archive(head, _options.HelperImage, volume, folder, names));
                cmd.CommandTimeout = TransferTimeout;
                cmd.BufferOutput = false;
                var async = cmd.BeginExecute();
                await TarToZipAsync(cmd.OutputStream, output, ct);
                cmd.EndExecute(async);
                return cmd.ExitStatus == 0 ? (true, string.Empty) : (false, MapError((cmd.ExitStatus ?? -1, string.Empty, cmd.Error ?? string.Empty)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, Describe(ex));
        }
    }

    /// <summary>A tar as it streams in, written out as a zip: folders and files with their times, links and devices left out.</summary>
    public static async Task TarToZipAsync(Stream tar, Stream output, CancellationToken ct)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using var reader = new TarReader(tar, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            var name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            if (name.Length == 0 || name.Split('/').Any(s => s == ".."))
            {
                continue;
            }

            var modified = entry.ModificationTime;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    zip.CreateEntry(name.TrimEnd('/') + "/").LastWriteTime = modified;
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    var file = zip.CreateEntry(name, CompressionLevel.Fastest);
                    file.LastWriteTime = modified;
                    await using (var target = file.Open())
                    {
                        if (entry.DataStream is { } data)
                        {
                            await data.CopyToAsync(target, ct);
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>The entries below a folder whose names hold <paramref name="query"/>: at most <see cref="VolumeFileCommands.MaxSearchResults"/>, and whether there were more.</summary>
    public async Task<(IReadOnlyList<VolumeFileEntry> Entries, bool More, string? Error)> SearchAsync(DockerEnvironment env, string volume, string? relPath, string? query, CancellationToken ct = default)
    {
        var rel = VolumeFileCommands.NormalizeRelPath(relPath);
        if (!VolumeCommands.IsValidVolumeName(volume) || rel is null)
        {
            return ([], false, "Invalid path.");
        }

        if (VolumeFileCommands.SearchText(query).Length == 0)
        {
            return ([], false, "Type what to look for.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                var result = await RunAsync(client, VolumeFileCommands.Search(head, _options.HelperImage, volume, rel, query!), ct);
                if (result.ExitStatus != 0)
                {
                    return ([], false, MapError(result));
                }

                var entries = ParseListing(result.StdOut);
                return entries.Count > VolumeFileCommands.MaxSearchResults
                    ? (entries.Take(VolumeFileCommands.MaxSearchResults).ToList(), true, null)
                    : (entries, false, null);
            }
        }
        catch (Exception ex)
        {
            return ([], false, Describe(ex));
        }
    }

    /// <summary>
    /// Copies or moves a file or folder from one volume to another (or within one), never over something that exists; the root of a volume copies what it holds
    /// into an empty folder. It may take long: the caller runs it in the background.
    /// </summary>
    public async Task<(bool Ok, string Message)> TransferAsync(DockerEnvironment env, string fromVolume, string? fromRel, string toVolume, string? toRel, bool move, CancellationToken ct = default)
    {
        var from = VolumeFileCommands.NormalizeRelPath(fromRel);
        var to = VolumeFileCommands.NormalizeRelPath(toRel);
        if (!VolumeCommands.IsValidVolumeName(fromVolume) || !VolumeCommands.IsValidVolumeName(toVolume) || from is null || to is null)
        {
            return (false, "Invalid volume or path.");
        }

        if (from.Length > 0 && to.Length == 0)
        {
            return (false, "Name the place in the target volume.");
        }

        if (fromVolume == toVolume && (to == from || from.Length == 0 || to.StartsWith(from + "/", StringComparison.Ordinal)))
        {
            return (false, "A folder cannot be copied or moved into itself.");
        }

        try
        {
            var (head, client) = await ConnectAsync(env, ct);
            using (client)
            {
                using var cmd = client.CreateCommand(VolumeFileCommands.Transfer(head, _options.HelperImage, fromVolume, from, toVolume, to, move));
                cmd.CommandTimeout = TransferTimeout;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TransferTimeout);
                await cmd.ExecuteAsync(cts.Token);
                var result = (cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
                return result.Item1 == 0 ? (true, move ? "Moved." : "Copied.") : (false, MapError(result));
            }
        }
        catch (Exception ex)
        {
            return (false, Describe(ex));
        }
    }

    private async Task<(bool Ok, string Error)> StreamOutAsync(DockerEnvironment env, Func<string, string> build, Stream output, CancellationToken ct)
    {
        try
        {
            var (head, client) = await ConnectAsync(env, ct, transfer: true);
            using (client)
            {
                using var cmd = client.CreateCommand(build(head));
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
}
