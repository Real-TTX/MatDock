namespace MatDock.Core.Entities;

/// <summary>
/// A remote Docker host reachable over SSH. Secrets (password / private key / passphrase)
/// are stored encrypted at rest via <c>ISecretProtector</c> and are never persisted in clear text.
/// Mapped to the <c>Environment</c> table.
/// </summary>
public class DockerEnvironment : AuditableEntity
{
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>How MatDock reaches Docker for this environment: over SSH (default) or the local socket.</summary>
    public ConnectionType ConnectionType { get; set; } = ConnectionType.Ssh;

    /// <summary>Optional base URL to open services on this host (e.g. https://host); containers can override via the <c>matdock.openurl</c> label.</summary>
    public string? BaseUrl { get; set; }

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 22;

    public string Username { get; set; } = string.Empty;

    public AuthType AuthType { get; set; } = AuthType.Password;

    /// <summary>
    /// When false the environment is deactivated: skipped by scheduled/automated runs and hidden from
    /// operational selection lists, but retained (config + secrets) and re-enableable in the admin list.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Who created the environment over the API (e.g. <c>matos</c>: a node of MatOS); null = made on MatDock's own pages. Shown as a badge.</summary>
    public string? ManagedBy { get; set; }

    /// <summary>Data-Protection-encrypted SSH password (used when <see cref="AuthType"/> is Password).</summary>
    public string? EncryptedPassword { get; set; }

    /// <summary>Data-Protection-encrypted PEM private key (used when <see cref="AuthType"/> is PrivateKey).</summary>
    public string? EncryptedPrivateKey { get; set; }

    /// <summary>Data-Protection-encrypted passphrase for the private key (optional).</summary>
    public string? EncryptedPrivateKeyPassphrase { get; set; }

    public EnvironmentStatus Status { get; set; } = EnvironmentStatus.Unknown;

    /// <summary>How to reach Docker on this host (auto-detected by the connection test).</summary>
    public bool UseSudo { get; set; }

    /// <summary>Optional DOCKER_HOST (e.g. a rootless socket <c>unix:///run/user/1000/docker.sock</c>); auto-detected.</summary>
    public string? DockerHost { get; set; }

    /// <summary>A bridge (<see cref="ConnectionType.Bridge"/>): the environment on the other MatDock (its name or id) the commands run on.</summary>
    public string? RemoteEnvironment { get; set; }

    /// <summary>The SSH host key (SHA256 fingerprint) seen at the first successful connection; later connections must
    /// show the same key. Null until then, and again after the host, port or user changed or the key was forgotten.</summary>
    public string? HostKeyFingerprint { get; set; }

    /// <summary>Docker API over TCP: the CA that signed the daemon's certificate (PEM); null = plain TCP without TLS.</summary>
    public string? TlsCa { get; set; }

    /// <summary>Docker API over TCP: the client certificate (PEM).</summary>
    public string? TlsCert { get; set; }

    /// <summary>Docker API over TCP: the client key (PEM), Data-Protection-encrypted.</summary>
    public string? EncryptedTlsKey { get; set; }

    public DateTime? LastCheckedAt { get; set; }

    public string? LastCheckMessage { get; set; }

    public string? DockerVersion { get; set; }

    /// <summary>The limits of this host for the alerts, in percent; null = the global limit of the notification settings, 0 = no alert.</summary>
    public int? AlertCpuPercent { get; set; }

    public int? AlertMemPercent { get; set; }

    public int? AlertDiskPercent { get; set; }
}
