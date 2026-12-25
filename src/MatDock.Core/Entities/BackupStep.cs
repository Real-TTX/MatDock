namespace MatDock.Core.Entities;

/// <summary>What has to be done when the work that wrote a <see cref="BackupStep"/> never came to its end.</summary>
public enum BackupStepKind
{
    /// <summary>A container was stopped for a backup or a restore: start it again (<see cref="BackupStep.Value"/> is its id).</summary>
    StartContainer = 1,

    /// <summary>An archive is being written: remove it unless a backup names it (the file name).</summary>
    RemoveArchive = 2,

    /// <summary>A helper container runs: remove it (its name).</summary>
    RemoveHelper = 3,

    /// <summary>A volume is being restored: put its data back (<c>volume|id</c>).</summary>
    UndoRestore = 4,

    /// <summary>A volume was restored: remove the data from before (<c>volume|id</c>).</summary>
    FinishRestore = 5,
}

/// <summary>
/// One step of a backup or restore that is open right now, written down before it is taken and removed when it is over. What is left of a MatDock that was
/// stopped in the middle is settled at the next start (<see cref="Backups.BackupRecovery"/>). Working data, not a record: rows are really deleted.
/// </summary>
public class BackupStep
{
    public long Id { get; set; }

    /// <summary>The MatDock process that wrote it (<see cref="Backups.BackupJournal.Run"/>); empty when it gave the step up for the recovery to try again.</summary>
    public string RunId { get; set; } = string.Empty;

    public long EnvironmentId { get; set; }

    public BackupStepKind Kind { get; set; }

    public string Value { get; set; } = string.Empty;

    /// <summary>Where the archive of <see cref="BackupStepKind.RemoveArchive"/> is; null = local.</summary>
    public long? BackupTargetId { get; set; }

    public DateTime CreateDate { get; set; }
}
