using System.Text.RegularExpressions;
using MatDock.Core.Docker;

namespace MatDock.Core.Volumes;

/// <summary>
/// Pure builders for the remote Docker commands used by volume operations. Volume names and image
/// names are strictly validated first, so the strings can be embedded in the SSH command line without
/// risking shell injection.
/// </summary>
public static partial class VolumeCommands
{
    // Docker volume naming rules: start alphanumeric, then [a-zA-Z0-9_.-].
    // \z (not $) so a trailing newline is rejected — $ would match just before a final \n.
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,254}\z")]
    private static partial Regex VolumeNameRegex();

    // Conservative image reference (name[:tag] with optional registry/path); no shell metacharacters.
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_./-]*(:[a-zA-Z0-9_.-]+)?\z")]
    private static partial Regex ImageRegex();

    // A DOCKER_HOST value: unix:///path or tcp://host[:port]; no shell metacharacters.
    // This value is embedded UNQUOTED (DOCKER_HOST=...), so \z is important: $ would accept a
    // trailing newline that could split the shell line.
    [GeneratedRegex(@"^(unix://\/[a-zA-Z0-9_./-]+|tcp://[a-zA-Z0-9_.:-]+)\z")]
    private static partial Regex DockerHostRegex();

    // Non-interactive SSH sessions often have a minimal PATH; make sure docker is found.
    public const string PathPrefix =
        "export PATH=\"$PATH:/usr/local/bin:/usr/bin:/bin:/snap/bin:/usr/sbin:/sbin\"; ";

    public static bool IsValidVolumeName(string? name)
        => !string.IsNullOrEmpty(name) && VolumeNameRegex().IsMatch(name);

    public static bool IsValidImage(string? image)
        => !string.IsNullOrEmpty(image) && ImageRegex().IsMatch(image);

    public static bool IsValidDockerHost(string? dockerHost)
        => !string.IsNullOrEmpty(dockerHost) && DockerHostRegex().IsMatch(dockerHost);

    /// <summary>
    /// Builds the validated docker invocation head, e.g. <c>docker</c>, <c>sudo -n docker</c> or
    /// <c>DOCKER_HOST=unix:///run/user/1000/docker.sock docker</c>. Everything is validated so the
    /// result is safe to embed in a shell command line.
    /// </summary>
    public static string DockerHead(bool useSudo, string? dockerHost)
    {
        var head = string.Empty;
        if (useSudo)
        {
            head += "sudo -n ";
        }

        if (!string.IsNullOrEmpty(dockerHost))
        {
            if (!IsValidDockerHost(dockerHost))
            {
                throw new ArgumentException($"Invalid DOCKER_HOST: '{dockerHost}'.", nameof(dockerHost));
            }

            head += $"DOCKER_HOST={dockerHost} ";
        }

        return head + "docker";
    }

    public static void EnsureValid(string volume, string image)
    {
        if (!IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        if (!IsValidImage(image))
        {
            throw new ArgumentException($"Invalid image: '{image}'.", nameof(image));
        }
    }

    public static string Create(string volume, string dockerHead = "docker")
    {
        if (!IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        return PathPrefix + $"{dockerHead} volume create '{volume}'";
    }

    /// <summary>
    /// Creates <paramref name="volume"/> when it does not exist yet, as compose would for the stack <paramref name="composeProject"/>: with its labels
    /// <c>com.docker.compose.project</c> and <c>com.docker.compose.volume</c>, so <c>compose up</c> adopts it without a warning and <c>compose down --volumes</c>
    /// removes it (a restored stack, a stack moved to another host). An existing volume is left as it is. Without a project (or a volume that is not
    /// <c>&lt;project&gt;_&lt;name&gt;</c>) it is <see cref="Create(string, string)"/>.
    /// </summary>
    public static string CreateForStack(string volume, string? composeProject, string dockerHead = "docker")
    {
        if (string.IsNullOrEmpty(composeProject) || !ComposeProjectRegex().IsMatch(composeProject)
            || !volume.StartsWith(composeProject + "_", StringComparison.Ordinal) || volume.Length == composeProject.Length + 1)
        {
            return Create(volume, dockerHead);
        }

        if (!IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        var logical = volume[(composeProject.Length + 1)..];
        return PathPrefix + $"{dockerHead} volume inspect '{volume}' >/dev/null 2>&1 || {dockerHead} volume create"
            + $" --label 'com.docker.compose.project={composeProject}' --label 'com.docker.compose.volume={logical}' '{volume}'";
    }

    // A compose project name: lowercase letters, digits, dashes and underscores, starting with a letter or digit.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]*\z")]
    private static partial Regex ComposeProjectRegex();

    // Driver and --opt keys: letters, digits, underscore, dot, hyphen (no shell metacharacters).
    [GeneratedRegex(@"^[a-zA-Z0-9_.-]+\z")]
    private static partial Regex OptKeyRegex();

    /// <summary>
    /// Builds <c>docker volume create [--driver &lt;driver&gt;] [--opt &lt;k&gt;='&lt;v&gt;']... '&lt;name&gt;'</c>.
    /// Name, driver and option keys are validated; option VALUES (paths, addresses, credentials) are
    /// single-quoted so they may contain arbitrary characters without breaking the shell line.
    /// </summary>
    public static string CreateWithOptions(string volume, string? driver, IReadOnlyList<(string Key, string Value)> options, string dockerHead = "docker")
        => CreateWithOptions(volume, driver, options, [], dockerHead);

    /// <summary>The same with labels (<c>--label key=value</c>; keys as option keys, values quoted).</summary>
    public static string CreateWithOptions(string volume, string? driver, IReadOnlyList<(string Key, string Value)> options,
        IReadOnlyList<(string Key, string Value)> labels, string dockerHead = "docker")
    {
        if (!IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        var sb = new System.Text.StringBuilder();
        sb.Append(PathPrefix).Append(dockerHead).Append(" volume create");

        if (!string.IsNullOrWhiteSpace(driver))
        {
            if (!OptKeyRegex().IsMatch(driver))
            {
                throw new ArgumentException($"Invalid driver: '{driver}'.", nameof(driver));
            }
            sb.Append(" --driver ").Append(driver);
        }

        foreach (var (key, value) in options)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }
            if (!OptKeyRegex().IsMatch(key))
            {
                throw new ArgumentException($"Invalid option key: '{key}'.", nameof(options));
            }
            sb.Append(" --opt ").Append(key).Append('=').Append(VolumeFileCommands.ShellQuote(value ?? string.Empty));
        }

        foreach (var (key, value) in labels)
        {
            if (!OptKeyRegex().IsMatch(key ?? string.Empty))
            {
                throw new ArgumentException($"Invalid label: '{key}'.", nameof(labels));
            }
            sb.Append(" --label ").Append(VolumeFileCommands.ShellQuote(key + "=" + (value ?? string.Empty)));
        }

        sb.Append(" '").Append(volume).Append('\'');
        return sb.ToString();
    }

    /// <summary>Every volume as <c>docker volume inspect</c> says it (one JSON array: driver, options, labels, created), <c>[]</c> without volumes.</summary>
    public static string InspectAll(string dockerHead = "docker")
        => PathPrefix + "names=$(" + dockerHead + " volume ls -q) || exit 1; if [ -z \"$names\" ]; then echo '[]'; else " + dockerHead + " volume inspect $names; fi";

    /// <summary>Every container (running or not) with the names of its mounts: <c>name&lt;TAB&gt;vol1,vol2,/host/path</c> per line.</summary>
    public static string ContainerMounts(string dockerHead = "docker")
        => PathPrefix + dockerHead + " ps -a --no-trunc --format '{{.Names}}\\t{{.Mounts}}" + HelperContainers.Column + "'";

    /// <summary>The size of every local volume as Docker counts it (one JSON array of <c>{Name, Size, Links}</c>; it reads the disk, so it takes a moment).</summary>
    public static string VolumeSizes(string dockerHead = "docker")
        => PathPrefix + dockerHead + " system df -v --format '{{json .Volumes}}'";

    /// <summary>
    /// Mounts <paramref name="volume"/> into a throwaway helper and lists it; then a file is written and removed. Prints <c>WRITABLE</c> or <c>READONLY</c>
    /// and the number of entries at the top; a mount that fails exits non-zero with Docker's reason. <paramref name="containerName"/> (<see cref="HelperName"/>)
    /// names the helper, so a test that ran out of time can remove it (<see cref="RemoveHelper"/>) before its volume.
    /// </summary>
    public static string TestMount(string volume, string image, string dockerHead = "docker", string? containerName = null)
    {
        if (!IsValidVolumeName(volume) || !IsValidImage(image))
        {
            throw new ArgumentException($"Invalid volume or image: '{volume}'.", nameof(volume));
        }

        const string script = "ls -A /data > /dev/null || exit 3; n=$(ls -A /data | wc -l); f=/data/.matdock-test-$$; "
            + "if ( echo test > \"$f\" ) 2>/dev/null && rm -f -- \"$f\"; then echo \"WRITABLE $n\"; else echo \"READONLY $n\"; fi";
        return PathPrefix + dockerHead + " " + HelperContainers.Run + " --log-driver none" + NameArgument(containerName) + " -v '" + volume + "':/data "
            + VolumeFileCommands.ShellQuote(image) + " sh -c " + VolumeFileCommands.ShellQuote(script);
    }

    /// <summary>
    /// The filesystem <paramref name="volume"/> lives on, as <c>df -kP</c> sees it in a throwaway helper that mounts it read-only (sizes in KiB; the last line
    /// is the volume's, <see cref="VolumeShares.ParseDiskFree"/>). The caller makes sure the volume exists first: <c>docker run -v</c> would make a missing one.
    /// </summary>
    public static string DiskFree(string volume, string image, string dockerHead = "docker", string? containerName = null)
    {
        EnsureValid(volume, image);
        return PathPrefix + dockerHead + " " + HelperContainers.Run + " --log-driver none" + NameArgument(containerName) + " -v '" + volume + "':/data:ro "
            + VolumeFileCommands.ShellQuote(image) + " df -kP /data";
    }

    /// <summary>
    /// Where the folder <paramref name="dataPath"/> of MatDock's own container <paramref name="containerId"/> comes from: <c>bind /srv/matdock</c> for a folder of
    /// the host, <c>volume …</c> for a volume, nothing when it is not a mount.
    /// </summary>
    public static string MountSource(string containerId, string dataPath, string dockerHead = "docker")
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(containerId ?? string.Empty, "^[0-9a-f]{12,64}\\z"))
        {
            throw new ArgumentException($"Invalid container id: '{containerId}'.", nameof(containerId));
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(dataPath ?? string.Empty, "^/[A-Za-z0-9_./-]*\\z"))
        {
            throw new ArgumentException($"Invalid path: '{dataPath}'.", nameof(dataPath));
        }

        var format = "{{range .Mounts}}{{if eq .Destination \"" + dataPath + "\"}}{{.Type}} {{.Source}}{{end}}{{end}}";
        return PathPrefix + dockerHead + " inspect --type container --format " + VolumeFileCommands.ShellQuote(format) + " " + containerId;
    }

    /// <summary>
    /// Command that tars the volume contents to stdout (source side). The archive is read over the attached stdout, so the helper runs
    /// with <c>--log-driver none</c>: with Docker's default json-file driver every byte of the archive would also be written into the
    /// container log on the host's disk, and a helper still running after an aborted transfer fills that disk.
    /// <paramref name="containerName"/> (see <see cref="HelperName"/>) names the helper so an aborted transfer can remove it
    /// (<see cref="RemoveHelper"/>) instead of leaving it running.
    /// </summary>
    public static string Export(string volume, string image, string dockerHead = "docker", string? containerName = null)
    {
        EnsureValid(volume, image);
        return PathPrefix + $"{dockerHead} {HelperContainers.Run} --log-driver none{NameArgument(containerName)} -v '{volume}':/from:ro '{image}' tar -C /from -cf - .";
    }

    /// <summary>A unique name for a helper container (<c>matdock-&lt;purpose&gt;-&lt;12 hex&gt;</c>), for <see cref="Export"/> and <see cref="RemoveHelper"/>.</summary>
    public static string HelperName(string purpose)
    {
        if (!OptKeyRegex().IsMatch(purpose))
        {
            throw new ArgumentException($"Invalid helper purpose: '{purpose}'.", nameof(purpose));
        }

        return $"matdock-{purpose}-{Guid.NewGuid():N}"[..(8 + purpose.Length + 13)];
    }

    /// <summary>Removes a named helper container whatever state it is in; succeeds quietly when it is already gone.</summary>
    public static string RemoveHelper(string containerName, string dockerHead = "docker")
    {
        if (!IsValidVolumeName(containerName))
        {
            throw new ArgumentException($"Invalid container name: '{containerName}'.", nameof(containerName));
        }

        return PathPrefix + $"{dockerHead} rm -f '{containerName}' >/dev/null 2>&1 || true";
    }

    private static string NameArgument(string? containerName)
    {
        if (containerName is null)
        {
            return string.Empty;
        }

        // Container names follow the same character rules as volume names.
        if (!IsValidVolumeName(containerName))
        {
            throw new ArgumentException($"Invalid container name: '{containerName}'.", nameof(containerName));
        }

        return $" --name '{containerName}'";
    }

    /// <summary>
    /// Command that untars stdin into the volume (target side). When <paramref name="clearFirst"/> is
    /// true the target contents are wiped before extraction, so the result matches the archive exactly
    /// (used for "overwrite").
    /// </summary>
    public static string Import(string volume, string image, string dockerHead = "docker", bool clearFirst = false)
    {
        EnsureValid(volume, image);
        // No container log either: tar only reads stdin here, nothing in its output is worth keeping on the host's disk.
        return clearFirst
            ? PathPrefix + $"{dockerHead} {HelperContainers.Run} -i --log-driver none -v '{volume}':/to '{image}' sh -c 'rm -rf /to/* /to/.[!.]* /to/..?* 2>/dev/null; exec tar -C /to -xf -'"
            : PathPrefix + $"{dockerHead} {HelperContainers.Run} -i --log-driver none -v '{volume}':/to '{image}' tar -C /to -xf -";
    }

    /// <summary>Verifies a volume exists (exit code 0) without creating it.</summary>
    public static string Inspect(string volume, string dockerHead = "docker")
    {
        if (!IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        return PathPrefix + $"{dockerHead} volume inspect '{volume}'";
    }

    /// <summary>Full volume detail as a single JSON object (driver, mountpoint, options, labels).</summary>
    public static string InspectJson(string volume, string dockerHead = "docker")
    {
        if (!IsValidVolumeName(volume))
        {
            throw new ArgumentException($"Invalid volume name: '{volume}'.", nameof(volume));
        }

        // Braces built by concatenation so the Go template survives (see note below).
        return PathPrefix + dockerHead + " volume inspect '" + volume + "' --format '{{json .}}'";
    }

    /// <summary>Counts entries in a volume; used to detect a non-empty target before overwriting.</summary>
    public static string CountEntries(string volume, string image, string dockerHead = "docker")
    {
        EnsureValid(volume, image);
        return PathPrefix + $"{dockerHead} {HelperContainers.Run} -v '{volume}':/data:ro '{image}' sh -c 'ls -A /data | wc -l'";
    }

    // NOTE: the Go-template braces below are built by concatenation (not string interpolation) on
    // purpose — in an interpolated string "{{json .}}" collapses to "{json .}" and breaks the command.
    public static string ServerVersion(string dockerHead = "docker")
        => PathPrefix + dockerHead + " version --format '{{json .Server}}'";

    public static string VolumeList(string dockerHead = "docker")
        => PathPrefix + dockerHead + " volume ls --format '{{json .}}'";

    /// <summary>Names (one per line) of volumes not referenced by any container — Docker's "dangling" filter.</summary>
    public static string VolumeListDangling(string dockerHead = "docker")
        => PathPrefix + dockerHead + " volume ls -q --filter dangling=true";

    /// <summary>
    /// Emits one JSON object per unused (dangling) volume (<c>volume inspect --format '{{json .}}'</c>),
    /// so the caller can classify each as a local volume or a remote network share (NFS/CIFS). Exits
    /// non-zero if listing fails.
    /// </summary>
    public static string InspectDangling(string dockerHead = "docker")
        => PathPrefix + "names=$(" + dockerHead + " volume ls -q --filter dangling=true) || exit 1; "
         + "for v in $names; do " + dockerHead + " volume inspect \"$v\" --format '{{json .}}'; done";

    /// <summary>Removes the given volumes by name (<c>docker volume rm 'a' 'b' …</c>). Names are validated.</summary>
    public static string RemoveVolumes(IReadOnlyList<string> names, string dockerHead = "docker")
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(PathPrefix).Append(dockerHead).Append(" volume rm");
        foreach (var name in names)
        {
            if (!IsValidVolumeName(name))
            {
                throw new ArgumentException($"Invalid volume name: '{name}'.", nameof(names));
            }
            sb.Append(" '").Append(name).Append('\'');
        }
        return sb.ToString();
    }
}
