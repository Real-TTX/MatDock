namespace MatDock.Core.Containers;

/// <summary>A container as reported by <c>docker ps -a --format '{{json .}}'</c>.</summary>
public sealed class DockerContainer
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Image { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;   // running, exited, paused, created, ...
    public string Status { get; init; } = string.Empty;  // human text, e.g. "Up 3 hours"
    public string? Ports { get; init; }

    /// <summary>docker-compose project (label com.docker.compose.project), or null for standalone.</summary>
    public string? Project { get; init; }

    /// <summary>docker-compose service name (label com.docker.compose.service).</summary>
    public string? Service { get; init; }

    /// <summary>The networks the container is attached to (by name).</summary>
    public IReadOnlyList<string> Networks { get; init; } = Array.Empty<string>();

    /// <summary>All labels of the container (from <c>docker ps</c>; values with commas kept whole, <see cref="ContainerService.ParseLabels"/>).</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>The tags its labels name (<c>matdock.tags</c>, else <c>dockhand.tags</c>).</summary>
    public IReadOnlyList<string> Tags => Stacks.TagService.FromLabels(Labels);

    /// <summary>Per-container "open in browser" URL override (label <c>matdock.openurl</c>); may be unvalidated.</summary>
    public string? OpenUrlOverride { get; init; }

    // Live usage, merged from `docker stats` (only present for running containers).
    /// <summary>CPU as Docker reports it: percent of ONE core (a container busy on two cores of eight is 200).</summary>
    public double? CpuPercent { get; set; }

    /// <summary>The CPUs of the engine the container runs on, when known.</summary>
    public int? HostCores { get; set; }

    /// <summary>CPU as a share of the whole host (<see cref="CpuPercent"/> over the cores): what the meters and the stack sums show.</summary>
    public double? CpuOfHost => CpuPercent is { } cpu && HostCores is > 0 ? cpu / HostCores.Value : CpuPercent;
    public double? MemPercent { get; set; }
    public string? MemUsage { get; set; }  // e.g. "100MiB / 7.8GiB"

    /// <summary>What the container received and sent over the network since it started (bytes, <c>NetIO</c> of <c>docker stats</c>).</summary>
    public long? NetRxBytes { get; set; }

    public long? NetTxBytes { get; set; }

    /// <summary>What the container read from and wrote to block devices since it started (bytes, <c>BlockIO</c> of <c>docker stats</c>).</summary>
    public long? BlockReadBytes { get; set; }

    public long? BlockWriteBytes { get; set; }

    public bool IsRunning => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);
}

public enum ContainerAction
{
    Start,
    Stop,
    Restart,
    Pause,
    Unpause,
    Kill
}

/// <summary>A mount of a container (from <c>docker inspect .Mounts</c>): a named volume or a bind.</summary>
public sealed record ContainerMount(string Type, string? Name, string? Source, string Destination, bool ReadWrite)
{
    public bool IsVolume => string.Equals(Type, "volume", StringComparison.OrdinalIgnoreCase);
}
