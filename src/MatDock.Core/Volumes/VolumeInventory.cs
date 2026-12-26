using System.Text.Json;
using MatDock.Core.Configuration;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Volumes;

/// <summary>One volume of an environment as the API shows it: what Docker says, which containers mount it, its size when asked (the options with the password).</summary>
public sealed record VolumeInfo(
    string Name,
    string Driver,
    string? Mountpoint,
    string? CreatedAt,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyDictionary<string, string> Options,
    IReadOnlyList<string> Containers,
    long? SizeBytes)
{
    public VolumeShareSettings Settings => VolumeShares.Read(Driver, Options);

    public string? ManagedBy => Labels.TryGetValue(VolumeShares.ManagedByLabel, out var v) && v.Length > 0 ? v : null;

    public string? Description => Labels.TryGetValue(VolumeShares.DescriptionLabel, out var v) && v.Length > 0 ? v : null;

    /// <summary>The compose project the volume belongs to (a volume of a stack), or null.</summary>
    public string? Stack => Labels.TryGetValue(VolumeShares.ComposeProjectLabel, out var v) && v.Length > 0 ? v : null;

    public bool InUse => Containers.Count > 0;
}

/// <summary>
/// The volumes of an environment for the API (<c>/api/v1/volumes</c>): the list with users and sizes, a local volume, a network share (SMB, NFS) or a folder of
/// the host (apiVersion 13: mounted once at once, refused when it is not there) made with the mark of the tool that asked, a share or folder changed (removed and
/// made again with the same name, while no container uses it: the data lies on the share or in the folder), a test that mounts it in a throwaway helper, the free
/// space of its filesystem, and the removal of a volume no container uses (the files of a share or a folder stay where they are).
/// </summary>
public sealed class VolumeInventory
{
    private readonly IHostSessionFactory _sessions;
    private readonly EnvironmentService _environments;
    private readonly MatDockOptions _options;
    private readonly ILogger<VolumeInventory> _logger;
    private readonly SelfContainer? _self;

    public VolumeInventory(IHostSessionFactory sessions, EnvironmentService environments, IOptions<MatDockOptions> options, ILogger<VolumeInventory> logger,
        SelfContainer? self = null)
    {
        _sessions = sessions;
        _environments = environments;
        _options = options.Value;
        _logger = logger;
        _self = self;
    }

    /// <summary>Every volume with the containers that mount it; <paramref name="sizes"/> asks Docker for the sizes too (it reads the disk).</summary>
    /// <param name="helpers">False for the pages: without the containers MatDock itself runs for a moment (<see cref="HelperContainers"/>).</param>
    public async Task<IReadOnlyList<VolumeInfo>> ListAsync(DockerEnvironment env, bool sizes, CancellationToken ct = default, bool helpers = true)
    {
        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            var inspect = await RunAsync(client, VolumeCommands.InspectAll(head), ct, TimeSpan.FromSeconds(60));
            if (inspect.ExitStatus != 0)
            {
                throw new InvalidOperationException(DockerErrorMessages.InterpretDockerError(inspect.StdErr, inspect.StdOut));
            }

            var mounts = await RunAsync(client, VolumeCommands.ContainerMounts(head), ct, TimeSpan.FromSeconds(30));
            var users = mounts.ExitStatus == 0 ? VolumeShares.ParseMounts(helpers ? mounts.StdOut : HelperContainers.Split(mounts.StdOut).Others) : new Dictionary<string, List<string>>();

            var sizeOf = new Dictionary<string, long?>(StringComparer.Ordinal);
            if (sizes)
            {
                var df = await RunAsync(client, VolumeCommands.VolumeSizes(head), ct, TimeSpan.FromSeconds(120));
                if (df.ExitStatus == 0)
                {
                    sizeOf = ParseSizes(df.StdOut);
                }
            }

            return ParseInspect(inspect.StdOut)
                .Select(v => v with
                {
                    Containers = users.TryGetValue(v.Name, out var list) ? list : [],
                    SizeBytes = sizeOf.TryGetValue(v.Name, out var size) ? size : null,
                })
                .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public async Task<VolumeInfo?> GetAsync(DockerEnvironment env, string name, bool size, CancellationToken ct = default)
        => VolumeCommands.IsValidVolumeName(name) ? (await ListAsync(env, size, ct)).FirstOrDefault(v => v.Name == name) : null;

    /// <summary>Makes a volume: local, or a share by <paramref name="input"/>, with the mark and the description as labels.</summary>
    public async Task<(bool Ok, string Message)> CreateAsync(DockerEnvironment env, string name, VolumeShareInput input, string? managedBy, CancellationToken ct = default,
        string? storedPassword = null)
    {
        if (!VolumeCommands.IsValidVolumeName(name))
        {
            return (false, "The name is letters, digits and . _ - (it starts with a letter or a digit).");
        }

        var (driver, options, error) = VolumeShares.Build(input, storedPassword);
        if (error is not null)
        {
            return (false, error);
        }

        if (!string.IsNullOrEmpty(managedBy) && !System.Text.RegularExpressions.Regex.IsMatch(managedBy, "^[a-zA-Z0-9_.-]{1,64}\\z"))
        {
            return (false, "managedBy is letters, digits and . _ -.");
        }

        var labels = new List<(string, string)>();
        if (!string.IsNullOrEmpty(managedBy))
        {
            labels.Add((VolumeShares.ManagedByLabel, managedBy));
        }

        var description = input.Description?.Trim();
        if (!string.IsNullOrEmpty(description))
        {
            if (description.Length > 200 || description.Any(char.IsControl))
            {
                return (false, "The description is one line of at most 200 characters.");
            }

            labels.Add((VolumeShares.DescriptionLabel, description));
        }

        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            var exists = await RunAsync(client, VolumeCommands.Inspect(name, head), ct);
            if (exists.ExitStatus == 0)
            {
                return (false, $"A volume \"{name}\" exists already.");
            }

            var folder = VolumeShares.KindOf(input.Kind) == VolumeKind.Folder;
            if (folder && VolumeShares.CheckFolder(input.FolderPath, await RefusedFoldersAsync(env, client, head, ct)).Error is { } refused)
            {
                return (false, refused);
            }

            var result = await RunAsync(client, VolumeCommands.CreateWithOptions(name, driver, options, labels, head), ct);
            if (result.ExitStatus != 0)
            {
                if (folder)
                {
                    // A create that ran out of time may still have made it; a folder volume is only kept when it could be mounted.
                    await RunAsync(client, VolumeCommands.RemoveVolumes([name], head), CancellationToken.None);
                }

                return (false, DockerErrorMessages.InterpretDockerError(result.StdErr, result.StdOut));
            }

            if (!folder)
            {
                return (true, $"Volume \"{name}\" created.");
            }

            // Docker binds the folder only when a container mounts the volume: mounted once now, a folder that is not there is said at once, not at the
            // start of an app. MatDock never makes the folder on the host.
            var path = options.First(o => o.Key == "device").Value;
            var (mounted, reason) = await MountTestAsync(client, head, name, ct);
            if (mounted)
            {
                return (true, $"Volume \"{name}\" created on the folder {path}.");
            }

            await RunAsync(client, VolumeCommands.RemoveVolumes([name], head), CancellationToken.None);
            return (false, VolumeShares.FolderUnusable(path, reason));
        }
    }

    /// <summary>
    /// The space of the filesystem a volume lives on (a local volume: the disk of Docker's data; a share: the share; a folder: the disk of the folder), from
    /// <c>df</c> in a helper that mounts it read-only. Null for a volume that is not there; an error when it cannot be mounted or read.
    /// </summary>
    public async Task<(bool Found, (long Total, long Used, long Free)? Space, string? Error)> SpaceAsync(DockerEnvironment env, string name, CancellationToken ct = default)
    {
        if (!VolumeCommands.IsValidVolumeName(name))
        {
            return (false, null, null);
        }

        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            // docker run -v would make a volume that is not there.
            var exists = await RunAsync(client, VolumeCommands.Inspect(name, head), ct);
            if (exists.ExitStatus != 0)
            {
                return (false, null, null);
            }

            var helper = VolumeCommands.HelperName("space");
            var df = await RunAsync(client, VolumeCommands.DiskFree(name, _options.HelperImage, head, helper), ct, HelperTimeout);
            if (df.ExitStatus != 0)
            {
                await RunAsync(client, VolumeCommands.RemoveHelper(helper, head), CancellationToken.None);
                return (true, null, DockerErrorMessages.FirstLine(df.StdErr) ?? DockerErrorMessages.FirstLine(df.StdOut) ?? "The volume could not be mounted.");
            }

            return VolumeShares.ParseDiskFree(df.StdOut) is { } space
                ? (true, space, null)
                : (true, null, "The free space of the volume could not be read.");
        }
    }

    /// <summary>
    /// Changes a share or a folder: it is removed and made again with the same name (a volume's options cannot change), so the containers that name it find it.
    /// Only one with <paramref name="managedBy"/>'s mark and while no container uses it; a blank password keeps the stored one. When the new one cannot be made
    /// (a folder that is not there), the old one comes back. The data stays where it is (on the share, in the old folder): nothing is copied.
    /// </summary>
    public async Task<(bool Ok, int Status, string Message)> ReplaceAsync(DockerEnvironment env, string name, VolumeShareInput input, string? managedBy, CancellationToken ct = default)
    {
        var current = await GetAsync(env, name, size: false, ct);
        if (current is null)
        {
            return (false, 404, $"Volume \"{name}\" not found.");
        }

        if (!string.Equals(current.ManagedBy, managedBy, StringComparison.OrdinalIgnoreCase))
        {
            return (false, 409, $"Volume \"{name}\" carries another mark ({current.ManagedBy ?? "none"}): it is changed where it was made.");
        }

        var kind = current.Settings.Kind;
        if (kind is not (VolumeKind.Smb or VolumeKind.Nfs or VolumeKind.Folder))
        {
            return (false, 409, "Only a network share or a folder is changed; a local volume keeps its settings (its data lies in it).");
        }

        if (VolumeShares.KindOf(input.Kind) is { } wanted && input.Kind is not null && wanted != kind)
        {
            return (false, 400, "The kind of a volume stays.");
        }

        input.Kind = VolumeShares.Name(kind);
        if (current.InUse)
        {
            return (false, 409, $"Volume \"{name}\" is used by {string.Join(", ", current.Containers)}: stop them first.");
        }

        var stored = VolumeShares.StoredPassword(current.Options);
        var (_, _, error) = VolumeShares.Build(input, stored);
        if (error is not null)
        {
            return (false, 400, error);
        }

        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            var removed = await RunAsync(client, VolumeCommands.RemoveVolumes([name], head), ct);
            if (removed.ExitStatus != 0)
            {
                return (false, 409, DockerErrorMessages.InterpretDockerError(removed.StdErr, removed.StdOut));
            }
        }

        var (ok, message) = await CreateAsync(env, name, input, managedBy, ct, stored);
        if (ok)
        {
            return (true, 200, $"Volume \"{name}\" changed.");
        }

        // Put the old one back as it was.
        var labels = current.Labels.Select(l => (l.Key, l.Value)).ToList();
        var options = current.Options.Select(o => (o.Key, o.Value)).ToList();
        try
        {
            var (head2, client2) = await ConnectAsync(env, ct);
            using (client2)
            {
                await RunAsync(client2, VolumeCommands.CreateWithOptions(name, current.Driver, options, labels, head2), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The volume {Volume} could not be made again after a failed change.", name);
        }

        return (false, 400, message);
    }

    /// <summary>
    /// Tests a share before it is saved: a throwaway volume with these options is mounted in a helper, listed and written to, then removed. <paramref name="like"/>
    /// fills a blank password from a saved volume.
    /// </summary>
    public async Task<(bool Ok, string Message)> TestAsync(DockerEnvironment env, VolumeShareInput input, string? like, CancellationToken ct = default)
    {
        string? stored = null;
        if (!string.IsNullOrEmpty(like) && await GetAsync(env, like, size: false, ct) is { } saved)
        {
            stored = VolumeShares.StoredPassword(saved.Options);
        }

        var (driver, options, error) = VolumeShares.Build(input, stored);
        if (error is not null)
        {
            return (false, error);
        }

        var name = "matdock-test-" + Guid.NewGuid().ToString("N")[..12];
        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            var folder = VolumeShares.KindOf(input.Kind) == VolumeKind.Folder;
            if (folder && VolumeShares.CheckFolder(input.FolderPath, await RefusedFoldersAsync(env, client, head, ct)).Error is { } refused)
            {
                return (false, refused);
            }

            var created = await RunAsync(client, VolumeCommands.CreateWithOptions(name, driver, options, [("matdock.test", "true")], head), ct);
            if (created.ExitStatus != 0)
            {
                // A create that ran out of time may still have made it.
                await RunAsync(client, VolumeCommands.RemoveVolumes([name], head), CancellationToken.None);
                return (false, DockerErrorMessages.InterpretDockerError(created.StdErr, created.StdOut));
            }

            try
            {
                var (ok, message) = await MountTestAsync(client, head, name, ct);
                return ok || !folder ? (ok, message) : (false, VolumeShares.FolderUnusable(options.First(o => o.Key == "device").Value, message));
            }
            finally
            {
                await RunAsync(client, VolumeCommands.RemoveVolumes([name], head), CancellationToken.None);
            }
        }
    }

    /// <summary>Tests a saved volume: mounted in a helper (beside the containers that use it), listed and written to.</summary>
    public async Task<(bool Ok, string Message)> TestAsync(DockerEnvironment env, string name, CancellationToken ct = default)
    {
        if (!VolumeCommands.IsValidVolumeName(name))
        {
            return (false, "Invalid volume name.");
        }

        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            return await MountTestAsync(client, head, name, ct);
        }
    }

    /// <summary>Removes a volume no container uses; with <paramref name="managedBy"/> only one with that mark.</summary>
    public async Task<(bool Ok, int Status, string Message)> RemoveAsync(DockerEnvironment env, string name, string? managedBy, CancellationToken ct = default)
    {
        var current = await GetAsync(env, name, size: false, ct);
        if (current is null)
        {
            return (false, 404, $"Volume \"{name}\" not found.");
        }

        if (!string.IsNullOrEmpty(managedBy) && !string.Equals(current.ManagedBy, managedBy, StringComparison.OrdinalIgnoreCase))
        {
            return (false, 409, $"Volume \"{name}\" carries another mark ({current.ManagedBy ?? "none"}).");
        }

        if (current.InUse)
        {
            return (false, 409, $"Volume \"{name}\" is used by {string.Join(", ", current.Containers)}.");
        }

        var (head, client) = await ConnectAsync(env, ct);
        using (client)
        {
            var result = await RunAsync(client, VolumeCommands.RemoveVolumes([name], head), ct);
            return result.ExitStatus == 0
                ? (true, 200, $"Volume \"{name}\" removed.")
                : (false, 409, DockerErrorMessages.InterpretDockerError(result.StdErr, result.StdOut));
        }
    }

    // ---------------------------------------------------------------- parsing (public for the tests)

    /// <summary>The volumes of <c>docker volume inspect</c> (a JSON array; containers and sizes empty).</summary>
    public static IReadOnlyList<VolumeInfo> ParseInspect(string json)
    {
        var result = new List<VolumeInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var v in doc.RootElement.EnumerateArray())
            {
                string? Text(string name) => v.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                Dictionary<string, string> Map(string name)
                {
                    var map = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (v.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var e in p.EnumerateObject())
                        {
                            map[e.Name] = e.Value.ValueKind == JsonValueKind.String ? e.Value.GetString() ?? string.Empty : e.Value.ToString();
                        }
                    }

                    return map;
                }

                if (Text("Name") is not { Length: > 0 } name)
                {
                    continue;
                }

                result.Add(new VolumeInfo(name, Text("Driver") ?? "local", Text("Mountpoint"), Text("CreatedAt"), Map("Labels"), Map("Options"), [], null));
            }
        }
        catch (JsonException)
        {
            // Nothing readable: no volumes.
        }

        return result;
    }

    /// <summary>The sizes of <c>docker system df -v --format '{{json .Volumes}}'</c> by name (null for a share: Docker says N/A).</summary>
    public static Dictionary<string, long?> ParseSizes(string json)
    {
        var result = new Dictionary<string, long?>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var v in doc.RootElement.EnumerateArray())
            {
                if (v.TryGetProperty("Name", out var name) && name.GetString() is { Length: > 0 } n)
                {
                    result[n] = v.TryGetProperty("Size", out var size) ? VolumeShares.ParseSize(size.ToString()) : null;
                }
            }
        }
        catch (JsonException)
        {
            // No sizes.
        }

        return result;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>How long a helper that mounts a volume may take (a share far away, or a folder of Windows under Docker Desktop, mounts slowly).</summary>
    private TimeSpan HelperTimeout => TimeSpan.FromSeconds(Math.Max(120, _options.SshTimeoutSeconds));

    private async Task<(bool Ok, string Message)> MountTestAsync(IHostSession client, string head, string volume, CancellationToken ct)
    {
        var helper = VolumeCommands.HelperName("test");
        var result = await RunAsync(client, VolumeCommands.TestMount(volume, _options.HelperImage, head, helper), ct, HelperTimeout);
        if (result.ExitStatus != 0)
        {
            // A helper the time ran out for still holds the volume: it goes first, so the volume can be removed.
            await RunAsync(client, VolumeCommands.RemoveHelper(helper, head), CancellationToken.None);
            if (result.ExitStatus == -1 && string.IsNullOrWhiteSpace(result.StdErr))
            {
                return (false, $"The mount did not finish within {HelperTimeout.TotalSeconds:0} seconds.");
            }

            var reason = DockerErrorMessages.FirstLine(result.StdErr) ?? DockerErrorMessages.FirstLine(result.StdOut) ?? "The share could not be mounted.";
            return (false, reason);
        }

        var line = result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
        var parts = line.Split(' ', 2);
        var count = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
        var entries = count == 1 ? "1 entry" : $"{count} entries";
        return parts[0] == "WRITABLE"
            ? (true, $"Mounted: {entries} at the top, writable.")
            : (true, $"Mounted: {entries} at the top, read-only (nothing can be written there).");
    }

    /// <summary>
    /// MatDock's own data as a folder of the host of <paramref name="env"/>, which no folder volume may be, lie in or hold: on the local environment the folder
    /// of the host bound at the data path of MatDock's container (a named volume lies below <c>/var/lib/docker</c>, refused anyway), or the data path itself
    /// when MatDock does not run in a container. Empty for other environments, and when it cannot be told.
    /// </summary>
    private async Task<IReadOnlyCollection<string>> RefusedFoldersAsync(DockerEnvironment env, IHostSession client, string head, CancellationToken ct)
    {
        if (env.ConnectionType != ConnectionType.Local)
        {
            return [];
        }

        var dataPath = (_options.DataPath ?? string.Empty).Trim();
        dataPath = dataPath.Length > 1 ? dataPath.TrimEnd('/') : dataPath;
        if (!dataPath.StartsWith('/'))
        {
            return [];
        }

        if (_self?.Id is not { } id)
        {
            // In a container whose id could not be told the data path is not a folder of the host.
            return File.Exists("/.dockerenv") ? [] : [dataPath];
        }

        try
        {
            var result = await RunAsync(client, VolumeCommands.MountSource(id, dataPath, head), ct);
            var line = result.ExitStatus == 0 ? DockerErrorMessages.FirstLine(result.StdOut) : null;
            return line is not null && line.StartsWith("bind /", StringComparison.Ordinal) ? [line["bind ".Length..].Trim()] : [];
        }
        catch (ArgumentException ex)
        {
            _logger.LogDebug(ex, "The source of MatDock's data folder could not be asked for.");
            return [];
        }
    }

    private async Task<(string Head, IHostSession Client)> ConnectAsync(DockerEnvironment env, CancellationToken ct)
    {
        var settings = _environments.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var client = _sessions.Create(settings);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, settings.TimeoutSeconds)));
        await client.ConnectAsync(cts.Token);
        return (head, client);
    }

    private async Task<(int ExitStatus, string StdOut, string StdErr)> RunAsync(IHostSession client, string command, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cmd = client.CreateCommand(command);
        var limit = timeout ?? TimeSpan.FromSeconds(Math.Max(10, _options.SshTimeoutSeconds));
        cmd.CommandTimeout = limit;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        await cmd.ExecuteAsync(cts.Token);
        return (cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
    }
}
