using MatDock.Core.Configuration;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Backups;

/// <inheritdoc />
public sealed class BackupStorageFactory : IBackupStorageFactory
{
    private readonly AppPaths _paths;
    private readonly ISecretProtector _secrets;
    private readonly MatDockOptions _options;

    public BackupStorageFactory(AppPaths paths, ISecretProtector secrets, IOptions<MatDockOptions> options)
    {
        _paths = paths;
        _secrets = secrets;
        _options = options.Value;
    }

    public IBackupStorage Create(BackupTarget? target)
    {
        if (target is null || target.Type == BackupTargetType.Local)
        {
            return new LocalBackupStorage(_paths);
        }

        if (target.Type == BackupTargetType.Restic)
        {
            var (env, error) = ResticSettings.ParseEnv(_secrets.UnprotectNullable(target.EncryptedResticEnv));
            if (error is not null)
            {
                throw new InvalidOperationException(error);
            }

            var repo = new ResticRepoInfo(
                target.ResticRepository ?? string.Empty,
                _secrets.UnprotectNullable(target.EncryptedResticPassword) ?? string.Empty,
                env);
            return new ResticBackupStorage(repo, _options.ResticPath, Path.Combine(_paths.DataPath, "restic-cache"));
        }

        if (target.Type == BackupTargetType.WebDav)
        {
            return new WebDavBackupStorage(new WebDavConnectionInfo(
                target.WebDavUrl ?? string.Empty, target.WebDavUsername, _secrets.UnprotectNullable(target.EncryptedWebDavPassword)));
        }

        if (target.Type == BackupTargetType.Sftp)
        {
            return new SftpBackupStorage(new SftpConnectionInfo(
                target.SftpHost ?? string.Empty,
                target.SftpPort ?? SftpBackupStorage.DefaultPort,
                target.SftpDirectory,
                target.SftpUsername ?? string.Empty,
                _secrets.UnprotectNullable(target.EncryptedSftpPassword),
                _secrets.UnprotectNullable(target.EncryptedSftpPrivateKey),
                target.SftpHostKeyFingerprint));
        }

        if (target.Type == BackupTargetType.Ftp)
        {
            return new FtpBackupStorage(new FtpConnectionInfo(
                target.FtpHost ?? string.Empty,
                target.FtpPort,
                target.FtpDirectory,
                target.FtpUsername,
                _secrets.UnprotectNullable(target.EncryptedFtpPassword),
                target.FtpEncryption ?? FtpEncryption.Explicit,
                target.FtpCertificateFingerprint));
        }

        var info = new SmbConnectionInfo(
            target.SmbHost ?? string.Empty,
            target.SmbShare ?? string.Empty,
            target.SmbDirectory,
            target.SmbUsername,
            _secrets.UnprotectNullable(target.EncryptedSmbPassword),
            target.SmbDomain);

        return new SmbBackupStorage(info);
    }
}
