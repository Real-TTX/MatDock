using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace MatDock.Core.Backups;

/// <summary>CRUD + connectivity test for backup targets (NAS/SMB). "Local" is the implicit fallback.</summary>
public sealed class BackupTargetService
{
    private readonly MatDockDbContext _db;
    private readonly ISecretProtector _secrets;
    private readonly IBackupStorageFactory _storageFactory;

    public BackupTargetService(MatDockDbContext db, ISecretProtector secrets, IBackupStorageFactory storageFactory)
    {
        _db = db;
        _secrets = secrets;
        _storageFactory = storageFactory;
    }

    public Task<List<BackupTarget>> GetAllAsync(CancellationToken ct = default)
        => _db.BackupTargets.AsNoTracking().OrderByDescending(t => t.IsDefault).ThenBy(t => t.Name).ToListAsync(ct);

    public Task<BackupTarget?> GetAsync(long id, CancellationToken ct = default)
        => _db.BackupTargets.FirstOrDefaultAsync(t => t.Id == id, ct);

    /// <summary>The default target row, or <c>null</c> which means local storage.</summary>
    public Task<BackupTarget?> GetDefaultAsync(CancellationToken ct = default)
        => _db.BackupTargets.AsNoTracking().FirstOrDefaultAsync(t => t.IsDefault, ct);

    /// <summary>
    /// What is wrong with the input of a target, or null. <paramref name="hasStoredResticPassword"/>: an edit may leave the password blank to keep
    /// the stored one (the same goes for the keys, which are optional anyway).
    /// <paramref name="hasStoredSftpSecret"/>: the same for the password or key of an SFTP target.
    /// </summary>
    public static string? ValidateInput(BackupTargetInput input, bool hasStoredResticPassword = false, bool hasStoredSftpSecret = false)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            return "Please enter a name.";
        }

        switch (input.Type)
        {
            case BackupTargetType.Smb:
                if (string.IsNullOrWhiteSpace(input.SmbHost)) { return "Please enter the NAS host."; }
                if (string.IsNullOrWhiteSpace(input.SmbShare)) { return "Please enter the share."; }
                return null;

            case BackupTargetType.Restic:
                if (ResticSettings.ValidateRepository(input.ResticRepository) is { } repoProblem) { return repoProblem; }
                if (string.IsNullOrEmpty(input.ResticPassword) && !hasStoredResticPassword) { return "Enter the repository password: restic encrypts the backups with it. Keep it safe, without it they cannot be restored."; }
                return ResticSettings.ParseEnv(input.ResticEnv).Error;

            case BackupTargetType.WebDav:
                return WebDavBackupStorage.Problem(input.WebDavUrl);

            case BackupTargetType.Sftp:
                return SftpBackupStorage.Problem(input.SftpHost, input.SftpPort, input.SftpUsername, input.SftpPassword, input.SftpPrivateKey, hasStoredSftpSecret);

            case BackupTargetType.Ftp:
                return FtpBackupStorage.Problem(input.FtpHost, input.FtpPort);

            default:
                return null;
        }
    }

    public async Task<BackupTarget> CreateAsync(BackupTargetInput input, CancellationToken ct = default)
    {
        if (ValidateInput(input) is { } problem)
        {
            throw new ArgumentException(problem, nameof(input));
        }

        var target = new BackupTarget();
        ApplyInput(target, input, isCreate: true);
        _db.BackupTargets.Add(target);
        await _db.SaveChangesAsync(ct);
        if (target.IsDefault)
        {
            await ClearOtherDefaultsAsync(target.Id, ct);
        }

        return target;
    }

    public async Task<bool> UpdateAsync(long id, BackupTargetInput input, CancellationToken ct = default)
    {
        var target = await _db.BackupTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null)
        {
            return false;
        }

        if (input.Type != target.Type)
        {
            // Its backups were written the old way; reading them the new way would find nothing.
            throw new ArgumentException("The type of a target cannot be changed; create a new target.", nameof(input));
        }

        if (ValidateInput(input, hasStoredResticPassword: target.EncryptedResticPassword is not null, hasStoredSftpSecret: HasSftpSecret(target)) is { } problem)
        {
            throw new ArgumentException(problem, nameof(input));
        }

        ApplyInput(target, input, isCreate: false);
        await _db.SaveChangesAsync(ct);
        if (target.IsDefault)
        {
            await ClearOtherDefaultsAsync(target.Id, ct);
        }

        return true;
    }

    public async Task<(bool Success, string Message)> DeleteAsync(long id, CancellationToken ct = default)
    {
        var target = await _db.BackupTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null)
        {
            return (false, "Target not found.");
        }

        // Do not orphan backups: a target that still holds archives must not be removed, otherwise those
        // backups become unrestorable (the historical target row would be gone).
        var (backups, schedules) = await UsageAsync(id, ct);
        if (backups > 0)
        {
            return (false, $"Target is still used by {backups} backup(s) - delete those first.");
        }

        if (schedules.Count > 0)
        {
            return (false, $"Target is still used by the schedule(s) {string.Join(", ", schedules)} - choose another target there first.");
        }

        _db.BackupTargets.Remove(target);
        await _db.SaveChangesAsync(ct);
        return (true, "Target deleted.");
    }

    /// <summary>How many backups (volume archives and stack bundles) a target holds, and the names of the schedules that write to it.</summary>
    public async Task<(int Backups, IReadOnlyList<string> Schedules)> UsageAsync(long id, CancellationToken ct = default)
    {
        var backups = await _db.VolumeBackups.CountAsync(b => b.BackupTargetId == id, ct)
            + await _db.StackBackups.CountAsync(b => b.BackupTargetId == id, ct);
        var schedules = (await _db.ScheduledTasks.AsNoTracking().Where(t => t.OptionsJson != null).Select(t => new { t.Name, t.OptionsJson }).ToListAsync(ct))
            .Where(t => Schedules.ScheduleOptions.Parse(t.OptionsJson).BackupTargetId == id)
            .Select(t => t.Name)
            .ToList();
        return (backups, schedules);
    }

    /// <summary>Marks a target as default (<paramref name="id"/> null = local is default, clears all).</summary>
    public async Task SetDefaultAsync(long? id, CancellationToken ct = default)
    {
        var all = await _db.BackupTargets.ToListAsync(ct);
        foreach (var t in all)
        {
            t.IsDefault = id.HasValue && t.Id == id.Value;
        }

        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Tests a saved target (an SFTP target without a saved host key saves the one it sees now: trust on first use).</summary>
    public async Task<(bool Success, string Message)> TestAsync(BackupTarget target, CancellationToken ct = default)
    {
        var (ok, message, _) = await TestDetailedAsync(target, ct);
        return (ok, message);
    }

    /// <summary>
    /// <see cref="TestAsync"/> with what an FTPS server showed of its TLS certificate (null for other types and plain FTP); a saved FTP target
    /// without a pinned certificate saves it on success (trust on first use).
    /// </summary>
    public Task<(bool Success, string Message, string? FtpCertificate)> TestDetailedAsync(BackupTarget target, CancellationToken ct = default)
        => TestCoreAsync(target, target.Id > 0 ? target.Id : null, ct);

    private async Task<(bool Success, string Message, string? FtpCertificate)> TestCoreAsync(BackupTarget target, long? pinId, CancellationToken ct)
    {
        IBackupStorage? storage = null;
        try
        {
            storage = _storageFactory.Create(target);
            await storage.TestAsync(ct);
            var hostKey = (storage as SftpBackupStorage)?.HostKey.Seen;
            if (hostKey is not null && pinId is { } id && string.IsNullOrEmpty(target.SftpHostKeyFingerprint))
            {
                await PinHostKeyAsync(id, target, hostKey, ct);
            }

            var certificate = (storage as FtpBackupStorage)?.Certificate.Seen;
            if (certificate is not null && pinId is { } ftpId && string.IsNullOrEmpty(target.FtpCertificateFingerprint))
            {
                await PinCertificateAsync(ftpId, target, certificate, ct);
            }

            return (true, target.Type switch
            {
                BackupTargetType.Smb => $"Connected to \\\\{target.SmbHost}\\{target.SmbShare}.",
                BackupTargetType.Restic => "The restic repository is reachable and the password is right.",
                BackupTargetType.WebDav => $"The WebDAV folder {target.WebDavUrl} is writable.",
                BackupTargetType.Sftp => $"The folder {SftpBackupStorage.NormalizeDirectory(target.SftpDirectory)} on {target.SftpHost} is writable (host key {hostKey}).",
                BackupTargetType.Ftp => FtpMessage(target, certificate),
                _ => "Local storage is writable.",
            }, certificate);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, (storage as FtpBackupStorage)?.Certificate.Seen);
        }
    }

    private static string FtpMessage(BackupTarget target, string? certificate)
    {
        var folder = FtpBackupStorage.NormalizeDirectory(target.FtpDirectory);
        var where = $"The folder {(folder.Length == 0 ? "(login folder)" : folder)} on {target.FtpHost} is writable";
        return target.FtpEncryption == FtpEncryption.None
            ? where + " (plain FTP: not encrypted)."
            : where + $" (FTPS {FtpBackupStorage.EncryptionName(target.FtpEncryption ?? FtpEncryption.Explicit)}, certificate {certificate}).";
    }

    /// <summary>Saves the certificate an FTPS target showed, when the saved target still points at the same server and has none yet.</summary>
    private async Task PinCertificateAsync(long id, BackupTarget tested, string certificate, CancellationToken ct)
    {
        var row = await _db.BackupTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (row is { Type: BackupTargetType.Ftp, FtpCertificateFingerprint: null } && SameFtpServer(row, tested))
        {
            row.FtpCertificateFingerprint = certificate;
            await _db.SaveChangesAsync(ct);
        }
    }

    private static bool SameFtpServer(BackupTarget a, BackupTarget b)
        => string.Equals(a.FtpHost?.Trim(), b.FtpHost?.Trim(), StringComparison.OrdinalIgnoreCase)
            && FtpBackupStorage.PortOf(a.FtpPort, a.FtpEncryption ?? FtpEncryption.Explicit) == FtpBackupStorage.PortOf(b.FtpPort, b.FtpEncryption ?? FtpEncryption.Explicit);

    /// <summary>Saves the host key an SFTP target showed, when the saved target still points at the same server and has none yet.</summary>
    private async Task PinHostKeyAsync(long id, BackupTarget tested, string hostKey, CancellationToken ct)
    {
        var row = await _db.BackupTargets.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (row is { Type: BackupTargetType.Sftp, SftpHostKeyFingerprint: null }
            && string.Equals(row.SftpHost, tested.SftpHost, StringComparison.OrdinalIgnoreCase)
            && (row.SftpPort ?? SftpBackupStorage.DefaultPort) == (tested.SftpPort ?? SftpBackupStorage.DefaultPort))
        {
            row.SftpHostKeyFingerprint = hostKey;
            await _db.SaveChangesAsync(ct);
        }
    }

    private static bool HasSftpSecret(BackupTarget target)
        => target.EncryptedSftpPassword is not null || target.EncryptedSftpPrivateKey is not null;

    /// <summary>Tests unsaved form input; falls back to the stored password when left blank on edit.</summary>
    public async Task<(bool Success, string Message)> TestInputAsync(BackupTargetInput input, long? existingId, CancellationToken ct = default)
    {
        var (ok, message, _) = await TestInputDetailedAsync(input, existingId, ct);
        return (ok, message);
    }

    /// <summary><see cref="TestInputAsync"/> with what an FTPS server showed of its TLS certificate (saved only for the saved target of the same server).</summary>
    public async Task<(bool Success, string Message, string? FtpCertificate)> TestInputDetailedAsync(BackupTargetInput input, long? existingId, CancellationToken ct = default)
    {
        var probe = new BackupTarget
        {
            Name = input.Name,
            Type = input.Type,
            SmbHost = input.SmbHost,
            SmbShare = input.SmbShare,
            SmbDirectory = input.SmbDirectory,
            SmbUsername = input.SmbUsername,
            SmbDomain = input.SmbDomain,
            ResticRepository = input.ResticRepository?.Trim(),
            WebDavUrl = input.WebDavUrl?.Trim(),
            WebDavUsername = input.WebDavUsername?.Trim(),
            SftpHost = input.SftpHost?.Trim(),
            SftpPort = input.SftpPort,
            SftpDirectory = input.SftpDirectory?.Trim(),
            SftpUsername = input.SftpUsername?.Trim(),
            FtpHost = input.FtpHost?.Trim(),
            FtpPort = input.FtpPort,
            FtpDirectory = input.FtpDirectory?.Trim(),
            FtpUsername = string.IsNullOrWhiteSpace(input.FtpUsername) ? null : input.FtpUsername.Trim(),
            FtpEncryption = input.Type == BackupTargetType.Ftp ? input.FtpEncryption : null,
        };

        BackupTarget? stored;
        try
        {
            stored = existingId is { } id ? await GetAsync(id, ct) : null;

            // SFTP: blank password and key use the stored ones; the saved host key is checked unless it is being reset
            // or the server is another one.
            if (input.Type == BackupTargetType.Sftp)
            {
                var sftpPassword = string.IsNullOrEmpty(input.SftpPassword) && stored is not null
                    ? _secrets.UnprotectNullable(stored.EncryptedSftpPassword)
                    : input.SftpPassword;
                probe.EncryptedSftpPassword = string.IsNullOrEmpty(sftpPassword) ? null : _secrets.Protect(sftpPassword);
                var sftpKey = string.IsNullOrWhiteSpace(input.SftpPrivateKey) && stored is not null
                    ? _secrets.UnprotectNullable(stored.EncryptedSftpPrivateKey)
                    : input.SftpPrivateKey;
                probe.EncryptedSftpPrivateKey = string.IsNullOrWhiteSpace(sftpKey) ? null : _secrets.Protect(sftpKey);
                if (stored is not null && !input.ResetSftpHostKey && SameSftpServer(stored, probe))
                {
                    probe.SftpHostKeyFingerprint = stored.SftpHostKeyFingerprint;
                }
            }

            // FTP: a blank password uses the stored one (of the same user); the saved certificate is checked unless it is being reset or the server is another one.
            if (input.Type == BackupTargetType.Ftp)
            {
                var ftpPassword = string.IsNullOrEmpty(input.FtpPassword) && stored is not null
                    ? _secrets.UnprotectNullable(stored.EncryptedFtpPassword)
                    : input.FtpPassword;
                probe.EncryptedFtpPassword = string.IsNullOrEmpty(ftpPassword) ? null : _secrets.Protect(ftpPassword);
                if (stored is not null && !input.ResetFtpCertificate && SameFtpServer(stored, probe))
                {
                    probe.FtpCertificateFingerprint = stored.FtpCertificateFingerprint;
                }
            }

            var webDavPassword = string.IsNullOrEmpty(input.WebDavPassword) && stored is not null
                ? _secrets.UnprotectNullable(stored.EncryptedWebDavPassword)
                : input.WebDavPassword;
            probe.EncryptedWebDavPassword = string.IsNullOrEmpty(webDavPassword) ? null : _secrets.Protect(webDavPassword);

            var password = input.SmbPassword;
            if (string.IsNullOrEmpty(password) && stored is not null)
            {
                password = _secrets.UnprotectNullable(stored.EncryptedSmbPassword);
            }

            probe.EncryptedSmbPassword = string.IsNullOrEmpty(password) ? null : _secrets.Protect(password);

            // restic: what is typed wins; blank fields use the stored password and keys (the form never shows them).
            var resticPassword = string.IsNullOrEmpty(input.ResticPassword) && stored is not null
                ? _secrets.UnprotectNullable(stored.EncryptedResticPassword)
                : input.ResticPassword;
            probe.EncryptedResticPassword = string.IsNullOrEmpty(resticPassword) ? null : _secrets.Protect(resticPassword);

            var resticEnv = string.IsNullOrWhiteSpace(input.ResticEnv) && stored is not null
                ? _secrets.UnprotectNullable(stored.EncryptedResticEnv)
                : input.ResticEnv;
            probe.EncryptedResticEnv = string.IsNullOrWhiteSpace(resticEnv) ? null : _secrets.Protect(resticEnv);
        }
        catch (Exception ex)
        {
            return (false, $"Credentials could not be read: {ex.Message}", null);
        }

        // A reset key (or certificate) is only forgotten when the target is saved; the test does not pin it then.
        var pin = stored is null ? null
            : input.Type == BackupTargetType.Ftp ? (!input.ResetFtpCertificate && SameFtpServer(stored, probe) ? existingId : null)
            : !input.ResetSftpHostKey && SameSftpServer(stored, probe) ? existingId : null;
        return await TestCoreAsync(probe, pin, ct);
    }

    private static bool SameSftpServer(BackupTarget a, BackupTarget b)
        => string.Equals(a.SftpHost?.Trim(), b.SftpHost?.Trim(), StringComparison.OrdinalIgnoreCase)
            && (a.SftpPort ?? SftpBackupStorage.DefaultPort) == (b.SftpPort ?? SftpBackupStorage.DefaultPort);

    /// <summary>File extension that marks a full stack/container bundle manifest at a target.</summary>
    public const string BundleExtension = ".mdbundle.json";

    /// <summary>An archive physically present at a target, enriched with DB metadata when known.</summary>
    public sealed record TargetArchive(
        string FileName, long SizeBytes, DateTime? ModifiedUtc, bool Known,
        string? VolumeName, string? SourceEnvName, bool IsBundle);

    /// <summary>
    /// Lists the archives physically present at a target (null = local), merged with this instance's DB
    /// records so foreign/older backups written to the same target are also shown and can be restored.
    /// </summary>
    public async Task<(IReadOnlyList<TargetArchive> Archives, string? Error)> ListArchivesAsync(BackupTarget? target, CancellationToken ct = default)
    {
        IReadOnlyList<BackupFileInfo> files;
        try
        {
            files = await _storageFactory.Create(target).ListAsync(ct);
        }
        catch (Exception ex)
        {
            return (Array.Empty<TargetArchive>(), ex.Message);
        }

        var targetId = target?.Id;
        var records = await _db.VolumeBackups.AsNoTracking().Where(b => b.BackupTargetId == targetId).ToListAsync(ct);
        var byName = new Dictionary<string, VolumeBackup>(StringComparer.Ordinal);
        foreach (var r in records)
        {
            byName[r.FileName] = r;
        }

        // Stack bundles are recorded as stack backups (their manifest), not as volume backups.
        var bundles = (await _db.StackBackups.AsNoTracking().Where(b => b.BackupTargetId == targetId && b.ManifestFileName != null).ToListAsync(ct))
            .GroupBy(b => b.ManifestFileName!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var archives = files.Select(f =>
        {
            var isBundle = f.FileName.EndsWith(BundleExtension, StringComparison.OrdinalIgnoreCase);
            byName.TryGetValue(f.FileName, out var rec);
            var volume = rec?.VolumeName;
            if (volume is null && !isBundle && Volumes.VolumeBackupService.TryParseArchiveName(f.FileName, out _, out var parsedVol, out _))
            {
                volume = parsedVol;
            }

            if (isBundle && bundles.TryGetValue(f.FileName, out var bundle))
            {
                return new TargetArchive(f.FileName, f.SizeBytes, f.ModifiedUtc, true, bundle.StackName, bundle.EnvironmentName, true);
            }

            return new TargetArchive(f.FileName, f.SizeBytes, f.ModifiedUtc, rec is not null, volume, rec?.SourceEnvironmentName, isBundle);
        })
        .OrderByDescending(a => a.ModifiedUtc ?? DateTime.MinValue)
        .ToList();

        return (archives, null);
    }

    public Task<Stream> OpenArchiveAsync(BackupTarget? target, string fileName, CancellationToken ct = default)
        => _storageFactory.Create(target).OpenReadAsync(Path.GetFileName(fileName), ct);

    public async Task DeleteArchiveAsync(BackupTarget? target, string fileName, CancellationToken ct = default)
    {
        var safe = Path.GetFileName(fileName);
        await _storageFactory.Create(target).DeleteAsync(safe, ct);

        // Keep History consistent: drop any DB record that referenced this file at this target.
        var targetId = target?.Id;
        var rec = await _db.VolumeBackups.FirstOrDefaultAsync(b => b.BackupTargetId == targetId && b.FileName == safe, ct);
        if (rec is not null)
        {
            _db.VolumeBackups.Remove(rec);
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task ClearOtherDefaultsAsync(long keepId, CancellationToken ct)
    {
        var others = await _db.BackupTargets.Where(t => t.IsDefault && t.Id != keepId).ToListAsync(ct);
        if (others.Count == 0)
        {
            return;
        }

        foreach (var other in others)
        {
            other.IsDefault = false;
        }

        await _db.SaveChangesAsync(ct);
    }

    private void ApplyInput(BackupTarget target, BackupTargetInput input, bool isCreate)
    {
        target.Name = input.Name.Trim();
        target.Type = input.Type;
        target.IsDefault = input.IsDefault;

        if (input.Type == BackupTargetType.Smb)
        {
            target.SmbHost = input.SmbHost?.Trim();
            target.SmbShare = input.SmbShare?.Trim();
            target.SmbDirectory = string.IsNullOrWhiteSpace(input.SmbDirectory) ? null : input.SmbDirectory.Trim();
            target.SmbUsername = input.SmbUsername?.Trim();
            target.SmbDomain = string.IsNullOrWhiteSpace(input.SmbDomain) ? null : input.SmbDomain.Trim();
            if (!string.IsNullOrEmpty(input.SmbPassword))
            {
                target.EncryptedSmbPassword = _secrets.Protect(input.SmbPassword);
            }
            else if (isCreate)
            {
                target.EncryptedSmbPassword = null;
            }
        }
        else
        {
            target.SmbHost = target.SmbShare = target.SmbDirectory = target.SmbUsername = target.SmbDomain = null;
            target.EncryptedSmbPassword = null;
        }

        if (input.Type == BackupTargetType.Restic)
        {
            target.ResticRepository = input.ResticRepository?.Trim();
            // Blank keeps what is stored (the form never shows a password or key back).
            if (!string.IsNullOrEmpty(input.ResticPassword))
            {
                target.EncryptedResticPassword = _secrets.Protect(input.ResticPassword);
            }
            if (!string.IsNullOrWhiteSpace(input.ResticEnv))
            {
                target.EncryptedResticEnv = _secrets.Protect(input.ResticEnv);
            }
            else if (isCreate)
            {
                target.EncryptedResticEnv = null;
            }
        }
        else
        {
            target.ResticRepository = null;
            target.EncryptedResticPassword = null;
            target.EncryptedResticEnv = null;
        }

        if (input.Type == BackupTargetType.WebDav)
        {
            target.WebDavUrl = input.WebDavUrl?.Trim();
            target.WebDavUsername = string.IsNullOrWhiteSpace(input.WebDavUsername) ? null : input.WebDavUsername.Trim();
            // Blank keeps what is stored (the form never shows the password back).
            if (!string.IsNullOrEmpty(input.WebDavPassword))
            {
                target.EncryptedWebDavPassword = _secrets.Protect(input.WebDavPassword);
            }
            else if (isCreate)
            {
                target.EncryptedWebDavPassword = null;
            }
        }
        else
        {
            target.WebDavUrl = target.WebDavUsername = target.EncryptedWebDavPassword = null;
        }

        if (input.Type == BackupTargetType.Ftp)
        {
            var host = input.FtpHost?.Trim();
            var encryption = input.FtpEncryption;
            // The port that is the default of the mode is not stored (21, or 990 for implicit FTPS).
            var port = input.FtpPort is { } p && p != FtpBackupStorage.PortOf(null, encryption) ? p : (int?)null;
            // Another server has another certificate: the saved one goes with the old address (and on an explicit reset).
            if (input.ResetFtpCertificate || !string.Equals(target.FtpHost, host, StringComparison.OrdinalIgnoreCase)
                || FtpBackupStorage.PortOf(target.FtpPort, target.FtpEncryption ?? FtpEncryption.Explicit) != FtpBackupStorage.PortOf(port, encryption)
                || encryption == FtpEncryption.None)
            {
                target.FtpCertificateFingerprint = null;
            }

            target.FtpHost = host;
            target.FtpPort = port;
            target.FtpEncryption = encryption;
            target.FtpDirectory = string.IsNullOrWhiteSpace(input.FtpDirectory) ? null : input.FtpDirectory.Trim();
            target.FtpUsername = string.IsNullOrWhiteSpace(input.FtpUsername) ? null : input.FtpUsername.Trim();
            // Blank keeps what is stored (the form never shows the password back).
            if (!string.IsNullOrEmpty(input.FtpPassword))
            {
                target.EncryptedFtpPassword = _secrets.Protect(input.FtpPassword);
            }
            else if (isCreate)
            {
                target.EncryptedFtpPassword = null;
            }
        }
        else
        {
            target.FtpHost = target.FtpDirectory = target.FtpUsername = target.EncryptedFtpPassword = target.FtpCertificateFingerprint = null;
            target.FtpPort = null;
            target.FtpEncryption = null;
        }

        if (input.Type == BackupTargetType.Sftp)
        {
            var host = input.SftpHost?.Trim();
            var port = input.SftpPort is null or SftpBackupStorage.DefaultPort ? null : input.SftpPort;
            // Another server has another key: the saved one goes with the old address (and on an explicit reset).
            if (input.ResetSftpHostKey || !string.Equals(target.SftpHost, host, StringComparison.OrdinalIgnoreCase) || target.SftpPort != port)
            {
                target.SftpHostKeyFingerprint = null;
            }

            target.SftpHost = host;
            target.SftpPort = port;
            target.SftpDirectory = string.IsNullOrWhiteSpace(input.SftpDirectory) ? null : input.SftpDirectory.Trim();
            target.SftpUsername = input.SftpUsername?.Trim();
            // Blank keeps what is stored (the form never shows a password or key back).
            if (!string.IsNullOrEmpty(input.SftpPassword))
            {
                target.EncryptedSftpPassword = _secrets.Protect(input.SftpPassword);
            }
            else if (isCreate)
            {
                target.EncryptedSftpPassword = null;
            }

            if (!string.IsNullOrWhiteSpace(input.SftpPrivateKey))
            {
                target.EncryptedSftpPrivateKey = _secrets.Protect(input.SftpPrivateKey.Trim() + "\n");
            }
            else if (isCreate)
            {
                target.EncryptedSftpPrivateKey = null;
            }
        }
        else
        {
            target.SftpHost = target.SftpDirectory = target.SftpUsername = null;
            target.SftpPort = null;
            target.EncryptedSftpPassword = target.EncryptedSftpPrivateKey = target.SftpHostKeyFingerprint = null;
        }

        if (isCreate)
        {
            target.ManagedBy = string.IsNullOrWhiteSpace(input.ManagedBy) ? null : input.ManagedBy.Trim();
        }
    }
}
