using System.Text.RegularExpressions;

namespace MatDock.Core.Volumes;

/// <summary>
/// What kind of storage a volume is: a folder of Docker on the host, a network share (SMB/CIFS, NFS), a folder of the host of one's own choice
/// (<see cref="Folder"/>: Docker's local driver binds it, apiVersion 13), or another driver.
/// </summary>
public enum VolumeKind
{
    Local,
    Smb,
    Nfs,
    Other,
    Folder,
}

/// <summary>
/// The settings of a volume as the API takes them (<c>POST /api/v1/volumes</c>, <c>PUT /volumes/{name}</c>, <c>POST /volumes/test</c>). Only the fields of the
/// kind count; the password is write-only (a blank one on a change keeps the stored one).
/// </summary>
public sealed class VolumeShareInput
{
    /// <summary><c>local</c>, <c>folder</c>, <c>smb</c> or <c>nfs</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>The folder of the host a <c>folder</c> volume binds (<c>/srv/photos</c>): absolute, normalized, never a place of the system.</summary>
    public string? FolderPath { get; set; }

    public string? Description { get; set; }

    public string? SmbHost { get; set; }

    public string? SmbShare { get; set; }

    /// <summary>A folder inside the share (optional): the volume starts there.</summary>
    public string? SmbPath { get; set; }

    public string? SmbUsername { get; set; }

    public string? SmbPassword { get; set; }

    public string? SmbDomain { get; set; }

    /// <summary>The protocol version (<c>3.0</c> by default; <c>1.0</c> for very old devices).</summary>
    public string? SmbVersion { get; set; }

    public string? NfsServer { get; set; }

    public string? NfsPath { get; set; }

    /// <summary><c>4</c> by default, or <c>3</c>.</summary>
    public string? NfsVersion { get; set; }

    /// <summary>The share is mounted read-only for every container.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>More mount options of the share, comma separated (<c>uid=1000,gid=1000</c>); never a password or user.</summary>
    public string? Options { get; set; }
}

/// <summary>What a volume's options say, read back from Docker: everything but the password, which is only <see cref="HasPassword"/>.</summary>
public sealed record VolumeShareSettings(
    VolumeKind Kind,
    string? Host,
    string? Share,
    string? Path,
    string? Username,
    string? Domain,
    string? Version,
    bool HasPassword,
    bool ReadOnly,
    string? Options)
{
    public static readonly VolumeShareSettings None = new(VolumeKind.Local, null, null, null, null, null, null, false, false, null);
}

/// <summary>
/// The pure part of MatDock's network volumes: the options of <c>docker volume create</c> for an SMB or NFS share (the local driver mounts them on the host)
/// or a folder of the host (bound by the local driver, <see cref="CheckFolder"/>), the same read back, and the options with the password hidden. Docker keeps the options in its own store (root only on the host); the API never returns the
/// password, and a change without a new one takes the stored one from Docker.
/// </summary>
public static partial class VolumeShares
{
    /// <summary>The mark of the tool that made a volume (<c>matos</c>): shown as a badge, and only that tool changes or removes it through the API.</summary>
    public const string ManagedByLabel = "matdock.managedBy";

    /// <summary>A few words on what the volume is for.</summary>
    public const string DescriptionLabel = "matdock.description";

    /// <summary>The project label compose puts on the volumes of a stack.</summary>
    public const string ComposeProjectLabel = "com.docker.compose.project";

    public const string ComposeVolumeLabel = "com.docker.compose.volume";

    /// <summary>What a share gets unless its options say otherwise: every container user may read and write (a CIFS mount has one owner for every file).</summary>
    private static readonly (string Key, string Value)[] SmbDefaults = [("file_mode", "0777"), ("dir_mode", "0777")];

    // Keys the form sets itself: never accepted in Options, never shown in Options.
    private static readonly HashSet<string> SmbManaged = new(StringComparer.OrdinalIgnoreCase)
        { "addr", "ip", "username", "user", "password", "pass", "domain", "dom", "workgroup", "vers", "guest", "ro", "rw", "credentials" };

    private static readonly HashSet<string> NfsManaged = new(StringComparer.OrdinalIgnoreCase)
        { "addr", "nfsvers", "vers", "ro", "rw" };

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,252}[A-Za-z0-9])?\z|^\[?[0-9A-Fa-f:.]+\]?\z")]
    private static partial Regex HostRegex();

    // A share name: no separators, quotes or control characters (spaces are fine).
    [GeneratedRegex(@"^[^/\\,'""\x00-\x1f]{1,80}\z")]
    private static partial Regex ShareRegex();

    [GeneratedRegex(@"^(1\.0|2\.0|2\.1|3|3\.0|3\.02|3\.1\.1|3\.11|default)\z")]
    private static partial Regex SmbVersionRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.=:/-]+\z")]
    private static partial Regex OptionRegex();

    [GeneratedRegex(@"(^|,)(password|pass)=[^,]*", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordRegex();

    /// <summary>The kind of a request (<c>local</c>, <c>folder</c>, <c>smb</c>/<c>cifs</c>, <c>nfs</c>), or null for anything else.</summary>
    public static VolumeKind? KindOf(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        null or "" or "local" => VolumeKind.Local,
        "folder" => VolumeKind.Folder,
        "smb" or "cifs" => VolumeKind.Smb,
        "nfs" => VolumeKind.Nfs,
        _ => null,
    };

    public static string Name(VolumeKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>
    /// The driver and options of <c>docker volume create</c> for <paramref name="input"/>, or the reason it is refused. <paramref name="storedPassword"/> stands in
    /// for a blank password (a change of a saved share); <paramref name="refusedFolders"/> are further places of the host a folder must not be, lie in or hold
    /// (MatDock's own data, <see cref="CheckFolder"/>).
    /// </summary>
    public static (string? Driver, List<(string Key, string Value)> Options, string? Error) Build(VolumeShareInput input, string? storedPassword = null,
        IReadOnlyCollection<string>? refusedFolders = null)
    {
        var options = new List<(string, string)>();
        var kind = KindOf(input.Kind);
        switch (kind)
        {
            case VolumeKind.Local:
                return (null, options, null);

            case VolumeKind.Folder:
            {
                var (path, error) = CheckFolder(input.FolderPath, refusedFolders);
                if (error is not null)
                {
                    return (null, options, error);
                }

                if (input.ReadOnly)
                {
                    return (null, options, "A folder is not made read-only here: an app that only reads it mounts it read-only in its compose file (:ro).");
                }

                if (!string.IsNullOrWhiteSpace(input.Options))
                {
                    return (null, options, "A folder takes no further mount options.");
                }

                // docker volume create --driver local --opt type=none --opt o=bind --opt device=<path>: the folder is bound where Docker mounts the volume.
                options.Add(("type", "none"));
                options.Add(("o", "bind"));
                options.Add(("device", path!));
                return ("local", options, null);
            }

            case VolumeKind.Smb:
            {
                var host = input.SmbHost?.Trim().TrimStart('\\', '/');
                var share = input.SmbShare?.Trim().Trim('\\', '/');
                if (string.IsNullOrEmpty(host) || !HostRegex().IsMatch(host))
                {
                    return (null, options, "The server of the share is missing or not a name or address (nas.local, 192.168.1.20).");
                }

                if (string.IsNullOrEmpty(share) || !ShareRegex().IsMatch(share))
                {
                    return (null, options, "The name of the share is missing or has a character a share cannot have (/ \\ , or a quote).");
                }

                var path = CleanPath(input.SmbPath);
                if (path is null)
                {
                    return (null, options, "The folder in the share must not contain .. or a comma.");
                }

                var user = input.SmbUsername?.Trim();
                var password = string.IsNullOrEmpty(input.SmbPassword) ? storedPassword : input.SmbPassword;
                var domain = input.SmbDomain?.Trim();
                foreach (var (label, value) in new[] { ("user", user), ("password", password), ("domain", domain) })
                {
                    if (value is not null && (value.Contains(',') || value.Any(char.IsControl)))
                    {
                        return (null, options, $"The {label} must not contain a comma or a line break (the mount options are separated by commas).");
                    }
                }

                var version = string.IsNullOrWhiteSpace(input.SmbVersion) ? "3.0" : input.SmbVersion.Trim();
                if (!SmbVersionRegex().IsMatch(version))
                {
                    return (null, options, "The SMB version is one of 1.0, 2.0, 2.1, 3.0, 3.02, 3.1.1 or default.");
                }

                if (ParseExtra(input.Options, SmbManaged) is not { } extra)
                {
                    return (null, options, "More options are key=value pairs separated by commas (uid=1000,gid=1000), without user, password or domain.");
                }

                // addr: Docker's local driver resolves the name itself (the kernel's CIFS mount needs an address).
                var o = new List<string> { "addr=" + host.Trim('[', ']') };
                if (string.IsNullOrEmpty(user))
                {
                    o.Add("guest");
                }
                else
                {
                    o.Add("username=" + user);
                    o.Add("password=" + (password ?? string.Empty));
                }

                if (!string.IsNullOrEmpty(domain))
                {
                    o.Add("domain=" + domain);
                }

                o.Add("vers=" + version);
                foreach (var (key, value) in SmbDefaults.Where(d => extra.All(e => !e.StartsWith(d.Key + "=", StringComparison.OrdinalIgnoreCase))))
                {
                    o.Add(key + "=" + value);
                }

                if (input.ReadOnly)
                {
                    o.Add("ro");
                }

                o.AddRange(extra);
                options.Add(("type", "cifs"));
                options.Add(("device", "//" + host + "/" + share + (path.Length == 0 ? string.Empty : "/" + path)));
                options.Add(("o", string.Join(',', o)));
                return ("local", options, null);
            }

            case VolumeKind.Nfs:
            {
                var server = input.NfsServer?.Trim();
                if (string.IsNullOrEmpty(server) || !HostRegex().IsMatch(server))
                {
                    return (null, options, "The NFS server is missing or not a name or address.");
                }

                var path = CleanPath(input.NfsPath);
                if (string.IsNullOrEmpty(path))
                {
                    return (null, options, "The exported path is missing (/srv/photos) or contains .. or a comma.");
                }

                var version = string.IsNullOrWhiteSpace(input.NfsVersion) ? "4" : input.NfsVersion.Trim();
                if (version is not ("3" or "4" or "4.0" or "4.1" or "4.2"))
                {
                    return (null, options, "The NFS version is 3 or 4 (4.1, 4.2).");
                }

                if (ParseExtra(input.Options, NfsManaged) is not { } extra)
                {
                    return (null, options, "More options are key=value pairs separated by commas (soft,timeo=50).");
                }

                var o = new List<string> { "addr=" + server.Trim('[', ']'), "nfsvers=" + version };
                if (input.ReadOnly)
                {
                    o.Add("ro");
                }

                o.AddRange(extra);
                options.Add(("type", "nfs"));
                options.Add(("o", string.Join(',', o)));
                options.Add(("device", ":/" + path));
                return ("local", options, null);
            }

            default:
                return (null, options, "The kind of a volume is local, folder, smb or nfs.");
        }
    }

    /// <summary>What the options of a volume say (as <c>docker volume inspect</c> lists them), without the password.</summary>
    public static VolumeShareSettings Read(string? driver, IReadOnlyDictionary<string, string>? options)
    {
        options ??= new Dictionary<string, string>();
        options.TryGetValue("type", out var type);
        type = type?.ToLowerInvariant();
        var local = string.IsNullOrEmpty(driver) || driver == "local";
        if (local && string.IsNullOrEmpty(type))
        {
            return VolumeShareSettings.None;
        }

        var pairs = SplitOptions(options.TryGetValue("o", out var o) ? o : null);
        string? Get(params string[] keys) => pairs.FirstOrDefault(p => keys.Contains(p.Key, StringComparer.OrdinalIgnoreCase)).Value;
        bool Has(string key) => pairs.Any(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        options.TryGetValue("device", out var device);

        // A folder of the host bound by the local driver (type=none, o=bind), made here or by hand: the device is the folder.
        if (local && type == "none" && (Has("bind") || Has("rbind")) && !string.IsNullOrWhiteSpace(device))
        {
            var rest = pairs.Where(p => !(p.Key.Equals("bind", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("rbind", StringComparison.OrdinalIgnoreCase)
                                          || p.Key.Equals("ro", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("rw", StringComparison.OrdinalIgnoreCase)))
                .Select(Join).ToList();
            return VolumeShareSettings.None with
            {
                Kind = VolumeKind.Folder,
                Path = device.Trim(),
                ReadOnly = Has("ro"),
                Options = rest.Count == 0 ? null : string.Join(',', rest),
            };
        }

        if (!local || type is not ("cifs" or "smb" or "smbfs" or "nfs" or "nfs4"))
        {
            return VolumeShareSettings.None with { Kind = VolumeKind.Other };
        }

        if (type.StartsWith("nfs", StringComparison.Ordinal))
        {
            var rest = pairs.Where(p => !NfsManaged.Contains(p.Key)).Select(Join).ToList();
            return new VolumeShareSettings(VolumeKind.Nfs, Get("addr"), null, device?.TrimStart(':').Trim('/'), null, null, Get("nfsvers", "vers"),
                false, Has("ro"), rest.Count == 0 ? null : string.Join(',', rest));
        }

        // //host/share/folder
        var parts = (device ?? string.Empty).Replace('\\', '/').TrimStart('/').Split('/', 3);
        var others = pairs.Where(p => !SmbManaged.Contains(p.Key) && !SmbDefaults.Contains((p.Key, p.Value))).Select(Join).ToList();
        return new VolumeShareSettings(
            VolumeKind.Smb,
            parts.Length > 0 && parts[0].Length > 0 ? parts[0] : Get("addr"),
            parts.Length > 1 ? parts[1] : null,
            parts.Length > 2 ? parts[2] : null,
            Get("username", "user"),
            Get("domain", "dom", "workgroup"),
            Get("vers"),
            !string.IsNullOrEmpty(Get("password", "pass")),
            Has("ro"),
            others.Count == 0 ? null : string.Join(',', others));
    }

    /// <summary>The stored password of a share (to keep it through a change), or null.</summary>
    public static string? StoredPassword(IReadOnlyDictionary<string, string>? options)
        => options is not null && options.TryGetValue("o", out var o)
            ? SplitOptions(o).FirstOrDefault(p => p.Key.Equals("password", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("pass", StringComparison.OrdinalIgnoreCase)).Value
            : null;

    /// <summary>The options with every password replaced by <c>***</c>: what the API may show.</summary>
    public static Dictionary<string, string> Redact(IReadOnlyDictionary<string, string>? options)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in options ?? new Dictionary<string, string>())
        {
            result[key] = key == "o" ? PasswordRegex().Replace(value ?? string.Empty, m => m.Groups[1].Value + m.Groups[2].Value + "=***") : value;
        }

        return result;
    }

    /// <summary>
    /// Docker's size text (<c>42.43kB</c>, <c>1.2GB</c>, <c>0B</c>; decimal units as <c>docker system df</c> writes them) in bytes, or null (<c>N/A</c>: a share).
    /// </summary>
    public static long? ParseSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = SizeRegex().Match(text.Trim());
        if (!match.Success || !double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var factor = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "B" or "" => 1d,
            "KB" => 1e3,
            "MB" => 1e6,
            "GB" => 1e9,
            "TB" => 1e12,
            "PB" => 1e15,
            _ => 0d,
        };
        return factor == 0 ? null : (long)Math.Round(number * factor);
    }

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)\s*([kKMGTP]?B)?\z")]
    private static partial Regex SizeRegex();

    /// <summary>The containers that mount each volume, from <see cref="VolumeCommands.ContainerMounts"/> (<c>name&lt;TAB&gt;mount,mount</c>; host paths are skipped).</summary>
    public static Dictionary<string, List<string>> ParseMounts(string output)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0)
            {
                continue;
            }

            var container = line[..tab].Trim();
            foreach (var mount in line[(tab + 1)..].TrimEnd('\r').Split('\t')[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (mount.StartsWith('/') || !VolumeCommands.IsValidVolumeName(mount))
                {
                    continue;
                }

                if (!result.TryGetValue(mount, out var list))
                {
                    result[mount] = list = [];
                }

                if (!list.Contains(container))
                {
                    list.Add(container);
                }
            }
        }

        return result;
    }

    // ---------------------------------------------------------------- folders of the host (apiVersion 13)

    /// <summary>The longest folder path taken (far below PATH_MAX: a path that long is a mistake).</summary>
    public const int MaxFolderPathLength = 1024;

    /// <summary>
    /// Places of the system a folder volume never binds, nor anything below them, nor a folder that holds one (<c>/var</c> holds <c>/var/lib/docker</c>):
    /// the programs, the configuration and the kernel's files of the host, Docker's own data and its socket. <c>/lib</c>, <c>/lib64</c>, … are refused by
    /// <see cref="CheckFolder"/> too.
    /// </summary>
    public static readonly IReadOnlyList<string> SystemFolders =
    [
        "/bin", "/boot", "/dev", "/etc", "/proc", "/root", "/run", "/sbin", "/snap", "/sys", "/usr",
        "/var/lib/docker", "/var/lib/containerd", "/var/run", "/var/snap/docker",
    ];

    // Docker Desktop reaches the drives of Windows below /run (/run/desktop/mnt/host/c/...): a folder in a drive there is a folder of the PC, not of the system.
    [GeneratedRegex(@"^/run/desktop/mnt/host/[a-z]/[^/]")]
    private static partial Regex DockerDesktopDriveRegex();

    /// <summary>
    /// Checks the folder of a <c>folder</c> volume and gives it back as it is used, or the reason it is refused: absolute and normalized (no <c>.</c> or
    /// <c>..</c> as a part, no <c>//</c>, no slash at the end), no comma (Docker's mount options are separated by commas), quote, backslash or control
    /// character, at most <see cref="MaxFolderPathLength"/> characters; never <c>/</c>, a place of <see cref="SystemFolders"/> or <c>/lib*</c>, or one of
    /// <paramref name="alsoRefused"/> (MatDock's own data), nor below one or holding one. Below a drive of Docker Desktop (<c>/run/desktop/mnt/host/c/…</c>)
    /// is a folder of the PC and allowed.
    /// </summary>
    public static (string? Path, string? Error) CheckFolder(string? folderPath, IReadOnlyCollection<string>? alsoRefused = null)
    {
        var path = folderPath?.Trim() ?? string.Empty;
        if (path.Length == 0)
        {
            return (null, "The folder of this machine is missing (an absolute path like /srv/photos).");
        }

        if (path.Length > MaxFolderPathLength)
        {
            return (null, $"The folder is longer than {MaxFolderPathLength} characters.");
        }

        if (path.Any(char.IsControl) || path.IndexOfAny([',', '\'', '"', '\\', '`']) >= 0)
        {
            return (null, "The folder must not contain a comma, a quote, a backslash or a line break (the mount options are separated by commas).");
        }

        if (!path.StartsWith('/'))
        {
            return (null, "The folder is an absolute path of this machine, starting with / (/srv/photos).");
        }

        if (path == "/")
        {
            return (null, "The whole disk (/) cannot be a volume: choose a folder in it (/srv/photos).");
        }

        if (path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal))
        {
            return (null, "The folder is written without a slash at its end and without // (/srv/photos).");
        }

        if (path.Split('/').Skip(1).Any(part => part is "." or ".."))
        {
            return (null, "The folder must not contain . or .. as a part: name it as it is (/srv/photos).");
        }

        var desktopDrive = DockerDesktopDriveRegex().IsMatch(path);
        foreach (var place in SystemFolders)
        {
            if (path == place || path.StartsWith(place + "/", StringComparison.Ordinal))
            {
                if (desktopDrive && place == "/run")
                {
                    continue;
                }

                return (null, $"The folder {path} is a place of the system ({place}): a volume there could change or break this machine. Choose a folder of your own (/srv/photos).");
            }

            if (place.StartsWith(path + "/", StringComparison.Ordinal))
            {
                return (null, $"The folder {path} holds a place of the system ({place}): every app with this volume would see it. Choose a folder of its own (/srv/photos).");
            }
        }

        var top = path.Split('/')[1];
        if (top.StartsWith("lib", StringComparison.Ordinal))
        {
            return (null, $"The folder {path} is a place of the system (/{top}): a volume there could change or break this machine. Choose a folder of your own (/srv/photos).");
        }

        foreach (var other in alsoRefused ?? [])
        {
            var place = other.Trim().TrimEnd('/');
            if (place.Length == 0 || !place.StartsWith('/'))
            {
                continue;
            }

            if (path == place || path.StartsWith(place + "/", StringComparison.Ordinal) || place.StartsWith(path + "/", StringComparison.Ordinal))
            {
                return (null, $"The folder {path} is or holds MatDock's own data ({place}): its keys and its database stay out of every app.");
            }
        }

        return (path, null);
    }

    /// <summary>Why a folder volume was refused after it could not be mounted: Docker's reason without its prefixes (typically the folder is not there).</summary>
    public static string FolderUnusable(string path, string? reason)
    {
        var detail = (reason ?? string.Empty).Trim();
        foreach (var prefix in new[] { "docker:", "Error response from daemon:" })
        {
            if (detail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                detail = detail[prefix.Length..].Trim();
            }
        }

        return $"The folder {path} does not exist on this machine or cannot be used: {(detail.Length == 0 ? "it could not be mounted" : detail)}";
    }

    /// <summary>
    /// The size, the use and the free space of the filesystem of a volume from <c>df -kP</c> on its mount (<see cref="VolumeCommands.DiskFree"/>), in bytes:
    /// the last line read from its end (the name of a share may hold spaces); null when it cannot be read.
    /// </summary>
    public static (long Total, long Used, long Free)? ParseDiskFree(string? output)
    {
        var line = (output ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => !l.StartsWith("Filesystem", StringComparison.OrdinalIgnoreCase));
        var fields = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        static long? Number(string text)
            => long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;

        if (fields.Length < 6 || Number(fields[^5]) is not { } total || Number(fields[^4]) is not { } used || Number(fields[^3]) is not { } free)
        {
            return null;
        }

        return (total * 1024, used * 1024, free * 1024);
    }

    // ---------------------------------------------------------------- helpers

    private static string? CleanPath(string? path)
    {
        var text = (path ?? string.Empty).Replace('\\', '/').Trim().Trim('/');
        if (text.Contains(',') || text.Any(char.IsControl) || text.Contains('\'') || text.Contains('"'))
        {
            return null;
        }

        return VolumeFileCommands.NormalizeRelPath(text);
    }

    private static List<string>? ParseExtra(string? text, HashSet<string> managed)
    {
        var result = new List<string>();
        foreach (var raw in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var key = raw.Split('=', 2)[0];
            if (!OptionRegex().IsMatch(raw) || managed.Contains(key))
            {
                return null;
            }

            result.Add(raw);
        }

        return result;
    }

    private static List<KeyValuePair<string, string>> SplitOptions(string? o)
        => (o ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .Select(p => new KeyValuePair<string, string>(p[0], p.Length > 1 ? p[1] : string.Empty))
            .ToList();

    private static string Join(KeyValuePair<string, string> pair) => pair.Value.Length == 0 ? pair.Key : pair.Key + "=" + pair.Value;
}
