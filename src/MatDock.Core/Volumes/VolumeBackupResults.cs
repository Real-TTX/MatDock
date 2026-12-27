namespace MatDock.Core.Volumes;

public sealed class BackupResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public long BytesTransferred { get; init; }
    public long? BackupId { get; init; }

    /// <summary>The archive that was written: its file name at the target and its SHA-256.</summary>
    public string? FileName { get; init; }

    public string? Sha256 { get; init; }

    /// <summary>Left out on purpose (its data lives elsewhere, see <see cref="Docker.DockerVolumeDetail.HoldsDataElsewhere"/>): neither a backup nor a failure.</summary>
    public bool Skipped { get; init; }

    /// <summary>What was stopped for the backup and does not run again yet, or null. Worth a word even when the backup is good.</summary>
    public string? AppDown { get; init; }

    /// <summary>It broke on the way (the target or the host went away): another try may work.</summary>
    public bool Broken { get; init; }

    public static BackupResult Skip(string message) => new() { Success = false, Skipped = true, Message = message };

    public static BackupResult Ok(long bytes, long backupId, string? warning = null, string? fileName = null, string? sha256 = null, string? appDown = null) => new()
    {
        Success = true,
        BytesTransferred = bytes,
        BackupId = backupId,
        FileName = fileName,
        Sha256 = sha256,
        AppDown = appDown,
        Message = warning is null
            ? $"Backup created - {VolumeMigrationResult.FormatBytes(bytes)}."
            : $"Backup created - {VolumeMigrationResult.FormatBytes(bytes)}. ⚠ {warning}"
    };

    public static BackupResult Fail(string message) => new() { Success = false, Message = message };
}

public sealed class RestoreResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public long BytesTransferred { get; init; }

    public static RestoreResult Ok(long bytes, string? warning = null) => new()
    {
        Success = true,
        BytesTransferred = bytes,
        Message = warning is null
            ? $"Restore successful - {VolumeMigrationResult.FormatBytes(bytes)} restored."
            : $"Restore successful - {VolumeMigrationResult.FormatBytes(bytes)} restored. ⚠ {warning}"
    };

    public static RestoreResult Fail(string message) => new() { Success = false, Message = message };
}
