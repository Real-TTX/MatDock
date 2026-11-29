namespace MatDock.Core.Entities;

/// <summary>
/// A destination where backups are written. <see cref="BackupTargetType.Local"/> uses MatDock's data
/// volume; <see cref="BackupTargetType.Smb"/> writes to a network share (NAS). SMB credentials are
/// stored encrypted at rest.
/// </summary>
public class BackupTarget : AuditableEntity
{
    public string Name { get; set; } = string.Empty;

    public BackupTargetType Type { get; set; } = BackupTargetType.Local;

    /// <summary>Preselected target for new backups/schedules.</summary>
    public bool IsDefault { get; set; }

    // --- SMB / CIFS ---
    public string? SmbHost { get; set; }

    public string? SmbShare { get; set; }

    /// <summary>Optional subdirectory within the share (e.g. "matdock/backups").</summary>
    public string? SmbDirectory { get; set; }

    public string? SmbUsername { get; set; }

    public string? SmbDomain { get; set; }

    public string? EncryptedSmbPassword { get; set; }

    // --- restic ---

    /// <summary>The restic repository: <c>s3:host/bucket/path</c>, <c>b2:bucket:path</c>, <c>rest:https://…</c>, <c>azure:</c>, <c>gs:</c>,
    /// <c>swift:</c> or an absolute path inside the MatDock container.</summary>
    public string? ResticRepository { get; set; }

    /// <summary>The repository password (restic encrypts everything with it), protected at rest.</summary>
    public string? EncryptedResticPassword { get; set; }

    /// <summary>The access keys of the repository's backend as <c>NAME=value</c> lines (<c>AWS_ACCESS_KEY_ID</c>, <c>B2_ACCOUNT_KEY</c>, …), protected at rest.</summary>
    public string? EncryptedResticEnv { get; set; }

    // --- WebDAV ---

    /// <summary>The address of the folder on the WebDAV server (Nextcloud: <c>https://host/remote.php/dav/files/USER/Backups</c>); created when missing.</summary>
    public string? WebDavUrl { get; set; }

    public string? WebDavUsername { get; set; }

    /// <summary>The password (or app password) of the WebDAV user, protected at rest.</summary>
    public string? EncryptedWebDavPassword { get; set; }

    // --- SFTP ---

    public string? SftpHost { get; set; }

    /// <summary>The SSH port; null = 22.</summary>
    public int? SftpPort { get; set; }

    /// <summary>The folder on the server (absolute, or relative to the user's home); created when missing.</summary>
    public string? SftpDirectory { get; set; }

    public string? SftpUsername { get; set; }

    /// <summary>The password, protected at rest.</summary>
    public string? EncryptedSftpPassword { get; set; }

    /// <summary>A private key (OpenSSH or PEM, without a passphrase), protected at rest.</summary>
    public string? EncryptedSftpPrivateKey { get; set; }

    /// <summary>The server's host key ("SHA256:…"), saved on the first successful connection; a different one later is refused.</summary>
    public string? SftpHostKeyFingerprint { get; set; }

    // --- FTP / FTPS ---

    public string? FtpHost { get; set; }

    /// <summary>The port; null = 21 (990 for implicit FTPS).</summary>
    public int? FtpPort { get; set; }

    /// <summary>The folder on the server (absolute, or relative to the login folder); created when missing.</summary>
    public string? FtpDirectory { get; set; }

    /// <summary>The user; null = anonymous.</summary>
    public string? FtpUsername { get; set; }

    /// <summary>The password, protected at rest.</summary>
    public string? EncryptedFtpPassword { get; set; }

    /// <summary>Explicit FTPS (the default), implicit FTPS or plain FTP; null for the other types.</summary>
    public FtpEncryption? FtpEncryption { get; set; }

    /// <summary>The SHA-256 fingerprint of the server's TLS certificate, saved on the first successful test; a different one later is refused.</summary>
    public string? FtpCertificateFingerprint { get; set; }

    /// <summary>Who created the target over the API (e.g. <c>matos</c>); null = made on MatDock's own pages. Shown as a badge.</summary>
    public string? ManagedBy { get; set; }
}
