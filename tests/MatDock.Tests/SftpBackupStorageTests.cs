using MatDock.Core.Backups;
using MatDock.Core.Entities;
using Xunit;

namespace MatDock.Tests;

/// <summary>The SFTP target: what input it takes, how its folder is written, and that its secrets and host key are kept the right way.</summary>
public class SftpBackupStorageTests
{
    [Theory]
    [InlineData(null, ".")]
    [InlineData("", ".")]
    [InlineData("  ", ".")]
    [InlineData("/", "/")]
    [InlineData("/backups/", "/backups")]
    [InlineData("backups\\matdock", "backups/matdock")]
    [InlineData("//srv//backups", "/srv/backups")]
    public void The_folder_is_written_as_an_sftp_path(string? input, string expected)
        => Assert.Equal(expected, SftpBackupStorage.NormalizeDirectory(input));

    [Fact]
    public void A_file_is_joined_to_its_folder()
    {
        Assert.Equal("/backups/a.tar", SftpBackupStorage.Join("/backups/", "a.tar"));
        Assert.Equal("/a.tar", SftpBackupStorage.Join("/", "a.tar"));
    }

    [Theory]
    [InlineData(null, 22, "u", "p", null, false, "host name")]
    [InlineData("sftp://box", 22, "u", "p", null, false, "without sftp://")]
    [InlineData("box", 0, "u", "p", null, false, "port")]
    [InlineData("box", 22, "", "p", null, false, "user name")]
    [InlineData("box", 22, "u", null, null, false, "password or a private key")]
    [InlineData("box", 22, "u", null, "not a key", false, "private key could not be read")]
    public void Invalid_input_says_why(string? host, int port, string? user, string? password, string? key, bool stored, string expected)
        => Assert.Contains(expected, SftpBackupStorage.Problem(host, port, user, password, key, stored));

    [Fact]
    public void A_stored_secret_may_stay_blank()
    {
        Assert.Null(SftpBackupStorage.Problem("box", null, "u", null, null, hasStoredSecret: true));
        Assert.Null(BackupTargetService.ValidateInput(new BackupTargetInput { Name = "x", Type = BackupTargetType.Sftp, SftpHost = "box", SftpUsername = "u", SftpPassword = "p" }));
        Assert.NotNull(BackupTargetService.ValidateInput(new BackupTargetInput { Name = "x", Type = BackupTargetType.Sftp, SftpHost = "box", SftpUsername = "u" }));
        Assert.Null(BackupTargetService.ValidateInput(new BackupTargetInput { Name = "x", Type = BackupTargetType.Sftp, SftpHost = "box", SftpUsername = "u" }, hasStoredSftpSecret: true));
    }

    [Fact]
    public async Task Secrets_are_encrypted_kept_when_blank_and_the_host_key_goes_with_the_server()
    {
        using var db = new TestDatabase();
        var service = new BackupTargetService(db.Context, new FakeSecretProtector(), new FakeBackupStorageFactory());

        var t = await service.CreateAsync(new BackupTargetInput
        {
            Name = "Box", Type = BackupTargetType.Sftp, SftpHost = "box", SftpPort = 22, SftpUsername = "u", SftpPassword = "pw", ManagedBy = "matos",
        });
        Assert.Equal("enc:pw", t.EncryptedSftpPassword);
        Assert.Null(t.SftpPort); // the default port is not stored
        Assert.Equal("matos", t.ManagedBy);

        t.SftpHostKeyFingerprint = "SHA256:abc";
        await db.Context.SaveChangesAsync();

        await service.UpdateAsync(t.Id, new BackupTargetInput { Name = "Box", Type = BackupTargetType.Sftp, SftpHost = "box", SftpUsername = "u", SftpDirectory = "/b" });
        var same = await service.GetAsync(t.Id);
        Assert.Equal(("enc:pw", "SHA256:abc", "/b", "matos"), (same!.EncryptedSftpPassword, same.SftpHostKeyFingerprint, same.SftpDirectory, same.ManagedBy));

        await service.UpdateAsync(t.Id, new BackupTargetInput { Name = "Box", Type = BackupTargetType.Sftp, SftpHost = "other", SftpUsername = "u" });
        Assert.Null((await service.GetAsync(t.Id))!.SftpHostKeyFingerprint);
    }
}
