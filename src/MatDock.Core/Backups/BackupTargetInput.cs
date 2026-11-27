using MatDock.Core.Entities;

namespace MatDock.Core.Backups;

/// <summary>Create/update carrier for a backup target. SMB password is plaintext here (kept if blank on edit).</summary>
public sealed class BackupTargetInput
{
    public string Name { get; set; } = string.Empty;
    public BackupTargetType Type { get; set; } = BackupTargetType.Smb;
    public bool IsDefault { get; set; }

    public string? SmbHost { get; set; }
    public string? SmbShare { get; set; }
    public string? SmbDirectory { get; set; }
    public string? SmbUsername { get; set; }
    public string? SmbDomain { get; set; }
    public string? SmbPassword { get; set; }

    // restic
    public string? ResticRepository { get; set; }

    /// <summary>Plaintext here; kept as stored when blank on edit.</summary>
    public string? ResticPassword { get; set; }

    /// <summary><c>NAME=value</c> lines; kept as stored when blank on edit.</summary>
    public string? ResticEnv { get; set; }

    // WebDAV
    public string? WebDavUrl { get; set; }
    public string? WebDavUsername { get; set; }

    /// <summary>Plaintext here; kept as stored when blank on edit.</summary>
    public string? WebDavPassword { get; set; }

    // SFTP
    public string? SftpHost { get; set; }
    public int? SftpPort { get; set; }
    public string? SftpDirectory { get; set; }
    public string? SftpUsername { get; set; }

    /// <summary>Plaintext here; kept as stored when blank on edit.</summary>
    public string? SftpPassword { get; set; }

    /// <summary>Plaintext here; kept as stored when blank on edit.</summary>
    public string? SftpPrivateKey { get; set; }

    /// <summary>Forget the saved host key (the server was set up again on purpose); the next connection saves the new one.</summary>
    public bool ResetSftpHostKey { get; set; }

    /// <summary>Who creates it over the API (e.g. <c>matos</c>); ignored on MatDock's own pages.</summary>
    public string? ManagedBy { get; set; }
}
