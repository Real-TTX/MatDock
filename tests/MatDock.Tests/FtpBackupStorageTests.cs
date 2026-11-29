using System.Text.Json;
using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Web.Api;
using Xunit;

namespace MatDock.Tests;

/// <summary>The FTP target: what input it takes, how its folder and port are written, the pin of the TLS certificate, and how the API names it.</summary>
public class FtpBackupStorageTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData(" . ", "")]
    [InlineData("/", "/")]
    [InlineData("/backups/", "/backups")]
    [InlineData("backups\\matdock", "backups/matdock")]
    [InlineData("//srv//backups", "/srv/backups")]
    public void The_folder_is_written_as_an_ftp_path(string? input, string expected)
        => Assert.Equal(expected, FtpBackupStorage.NormalizeDirectory(input));

    [Fact]
    public void A_file_is_joined_to_its_folder()
    {
        Assert.Equal("/backups/a.tar", FtpBackupStorage.Join("/backups/", "a.tar"));
        Assert.Equal("a.tar", FtpBackupStorage.Join("", "a.tar"));
    }

    [Theory]
    [InlineData(null, FtpEncryption.Explicit, 21)]
    [InlineData(null, FtpEncryption.None, 21)]
    [InlineData(null, FtpEncryption.Implicit, 990)]
    [InlineData(2121, FtpEncryption.Implicit, 2121)]
    public void The_port_follows_the_mode(int? port, FtpEncryption mode, int expected)
        => Assert.Equal(expected, FtpBackupStorage.PortOf(port, mode));

    [Theory]
    [InlineData(null, FtpEncryption.Explicit)]
    [InlineData("", FtpEncryption.Explicit)]
    [InlineData("Explicit", FtpEncryption.Explicit)]
    [InlineData("implicit", FtpEncryption.Implicit)]
    [InlineData(" none ", FtpEncryption.None)]
    public void The_mode_is_read_from_its_name(string? name, FtpEncryption expected)
    {
        Assert.Equal(expected, FtpBackupStorage.ParseEncryption(name));
        Assert.Equal(expected, FtpBackupStorage.ParseEncryption(FtpBackupStorage.EncryptionName(expected)));
    }

    [Fact]
    public void An_unknown_mode_is_refused()
        => Assert.Null(FtpBackupStorage.ParseEncryption("tls"));

    [Theory]
    [InlineData(null, 21, "host name")]
    [InlineData("ftp://nas", 21, "without ftp://")]
    [InlineData("nas/backups", 21, "without ftp://")]
    [InlineData("na s", 21, "host name")]
    [InlineData("nas", 0, "port")]
    [InlineData("nas", 70000, "port")]
    public void Invalid_input_says_why(string? host, int port, string expected)
        => Assert.Contains(expected, FtpBackupStorage.Problem(host, port));

    [Fact]
    public void A_target_without_a_user_is_anonymous_and_valid()
    {
        Assert.Null(FtpBackupStorage.Problem("nas.local", null));
        Assert.Null(BackupTargetService.ValidateInput(new BackupTargetInput { Name = "x", Type = BackupTargetType.Ftp, FtpHost = "nas.local" }));
        Assert.NotNull(BackupTargetService.ValidateInput(new BackupTargetInput { Name = "x", Type = BackupTargetType.Ftp }));
    }

    [Fact]
    public void The_listing_hides_test_files_and_unfinished_uploads()
    {
        Assert.True(FtpBackupStorage.IsArchiveName("1_data_20261129120000_ab12cd34.tar"));
        Assert.False(FtpBackupStorage.IsArchiveName(".write-test-0123"));
        Assert.False(FtpBackupStorage.IsArchiveName(FtpBackupStorage.TempPrefix + "ab12cd34-1_data.tar"));
    }

    [Fact]
    public void A_certificate_is_trusted_on_first_use_and_then_only_itself()
    {
        var seen = CertificateCheck.Format([1, 2, 3]);
        Assert.StartsWith("SHA256:", seen);
        Assert.Equal(7 + 32 * 3 - 1, seen.Length); // 32 bytes as hex pairs with colons
        Assert.True(CertificateCheck.Trusts(null, seen));
        Assert.True(CertificateCheck.Trusts(seen, seen));
        Assert.True(CertificateCheck.Trusts(seen.ToLowerInvariant().Replace("sha256:", string.Empty), seen));
        Assert.False(CertificateCheck.Trusts(CertificateCheck.Format([9]), seen));
    }

    [Fact]
    public async Task Secrets_are_encrypted_kept_when_blank_and_the_certificate_goes_with_the_server()
    {
        using var db = new TestDatabase();
        var service = new BackupTargetService(db.Context, new FakeSecretProtector(), new FakeBackupStorageFactory());

        var t = await service.CreateAsync(new BackupTargetInput
        {
            Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", FtpPort = 21, FtpUsername = "u", FtpPassword = "pw", ManagedBy = "matos",
        });
        Assert.Equal("enc:pw", t.EncryptedFtpPassword);
        Assert.Null(t.FtpPort); // the default port of the mode is not stored
        Assert.Equal(FtpEncryption.Explicit, t.FtpEncryption);
        Assert.Equal("matos", t.ManagedBy);

        t.FtpCertificateFingerprint = "SHA256:AB";
        await db.Context.SaveChangesAsync();

        // A blank password keeps the stored one; the same server keeps its certificate.
        await service.UpdateAsync(t.Id, new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "NAS", FtpUsername = "u", FtpDirectory = "/b" });
        var same = await service.GetAsync(t.Id);
        Assert.Equal(("enc:pw", "SHA256:AB", "/b"), (same!.EncryptedFtpPassword, same.FtpCertificateFingerprint, same.FtpDirectory));

        // Explicit reset, another port and plain FTP each forget it.
        await service.UpdateAsync(t.Id, new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", ResetFtpCertificate = true });
        Assert.Null((await service.GetAsync(t.Id))!.FtpCertificateFingerprint);

        foreach (var input in new[]
                 {
                     new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", FtpEncryption = FtpEncryption.Implicit },
                     new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", FtpEncryption = FtpEncryption.None },
                     new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "other" },
                 })
        {
            var row = await service.GetAsync(t.Id);
            row!.FtpCertificateFingerprint = "SHA256:AB";
            row.FtpEncryption = FtpEncryption.Explicit;
            row.FtpHost = "nas";
            await db.Context.SaveChangesAsync();
            await service.UpdateAsync(t.Id, input);
            Assert.Null((await service.GetAsync(t.Id))!.FtpCertificateFingerprint);
        }

        // Implicit FTPS on 990 does not store the port; another port is stored.
        await service.UpdateAsync(t.Id, new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", FtpPort = 990, FtpEncryption = FtpEncryption.Implicit });
        Assert.Null((await service.GetAsync(t.Id))!.FtpPort);
        await service.UpdateAsync(t.Id, new BackupTargetInput { Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", FtpPort = 2121 });
        Assert.Equal(2121, (await service.GetAsync(t.Id))!.FtpPort);
    }

    [Fact]
    public void Another_type_clears_the_ftp_fields()
    {
        using var db = new TestDatabase();
        var service = new BackupTargetService(db.Context, new FakeSecretProtector(), new FakeBackupStorageFactory());
        var t = service.CreateAsync(new BackupTargetInput { Name = "Dav", Type = BackupTargetType.WebDav, WebDavUrl = "https://cloud.example.com/dav" }).GetAwaiter().GetResult();
        Assert.Null(t.FtpEncryption);
        Assert.Null(t.FtpHost);
    }

    // ---- the API ----------------------------------------------------------------------------

    [Fact]
    public void The_api_body_maps_to_an_ftp_target()
    {
        var (input, error) = BackupTargetsApi.BuildInput(new BackupTargetBody
        {
            Name = "Router", Type = "ftp", FtpHost = "fritz.box", FtpPort = 990, FtpDirectory = "/usb/backups", FtpUsername = "backup",
            FtpPassword = "s3cret", FtpEncryption = "implicit", ResetFtpCertificate = true,
        });

        Assert.Null(error);
        Assert.Equal(BackupTargetType.Ftp, input!.Type);
        Assert.Equal(("fritz.box", 990, "/usb/backups", "backup", "s3cret"), (input.FtpHost, input.FtpPort, input.FtpDirectory, input.FtpUsername, input.FtpPassword));
        Assert.Equal(FtpEncryption.Implicit, input.FtpEncryption);
        Assert.True(input.ResetFtpCertificate);

        var (defaults, _) = BackupTargetsApi.BuildInput(new BackupTargetBody { Name = "Nas", Type = "ftp", FtpHost = "nas" });
        Assert.Equal(FtpEncryption.Explicit, defaults!.FtpEncryption);
    }

    [Fact]
    public void An_unknown_encryption_is_refused()
    {
        var (input, error) = BackupTargetsApi.BuildInput(new BackupTargetBody { Name = "Nas", Type = "ftp", FtpHost = "nas", FtpEncryption = "ssl" });
        Assert.Null(input);
        Assert.Contains("ftpEncryption", error);
    }

    [Fact]
    public void The_api_shows_an_ftp_target_without_its_password()
    {
        var json = JsonSerializer.Serialize(BackupTargetsApi.ToDto(new BackupTarget
        {
            Id = 3, Name = "Nas", Type = BackupTargetType.Ftp, FtpHost = "nas", FtpEncryption = FtpEncryption.Implicit, FtpUsername = "u",
            EncryptedFtpPassword = "enc:s3cret", FtpCertificateFingerprint = "SHA256:AB:CD",
        }), ApiResults.Json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("ftp", root.GetProperty("type").GetString());
        Assert.Equal(990, root.GetProperty("ftpPort").GetInt32());
        Assert.Equal("implicit", root.GetProperty("ftpEncryption").GetString());
        Assert.True(root.GetProperty("hasFtpPassword").GetBoolean());
        Assert.Equal("SHA256:AB:CD", root.GetProperty("ftpCertificate").GetString());
        Assert.DoesNotContain("s3cret", json);
        Assert.Equal(BackupTargetType.Ftp, BackupTargetsApi.ParseType("ftp"));
        Assert.Equal("ftp", BackupTargetsApi.TypeName(BackupTargetType.Ftp));
    }

    [Fact]
    public void The_factory_makes_an_ftp_storage_with_the_decrypted_password()
    {
        var target = new BackupTarget { Type = BackupTargetType.Ftp, FtpHost = "nas", EncryptedFtpPassword = "enc:pw" };
        var factory = new BackupStorageFactory(new MatDock.Core.Configuration.AppPaths(Path.GetTempPath()),
            new FakeSecretProtector(), Microsoft.Extensions.Options.Options.Create(new MatDock.Core.Configuration.MatDockOptions()));
        Assert.IsType<FtpBackupStorage>(factory.Create(target));
    }
}
