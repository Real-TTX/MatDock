using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;
using FluentFTP.Exceptions;
using MatDock.Core.Entities;

namespace MatDock.Core.Backups;

/// <summary>
/// Decrypted connection details for an FTP target. <paramref name="Directory"/> is the folder on the server (absolute, or relative to the login folder);
/// <paramref name="Username"/> null or blank signs in anonymously; <paramref name="CertificateFingerprint"/> the saved SHA-256 fingerprint of the server's TLS
/// certificate (null = trust on first use).
/// </summary>
public sealed record FtpConnectionInfo(
    string Host, int? Port, string? Directory, string? Username, string? Password, FtpEncryption Encryption, string? CertificateFingerprint);

/// <summary>What the server showed of its TLS certificate on the last connection (filled during <see cref="FtpBackupStorage.TestAsync"/> and every other call).</summary>
public sealed class CertificateCheck
{
    /// <summary>The fingerprint the server showed ("SHA256:AB:CD:…"), or null before TLS got that far (or plain FTP).</summary>
    public string? Seen { get; set; }

    /// <summary>The server showed another certificate than the saved one; the connection was refused.</summary>
    public bool Rejected { get; set; }

    /// <summary>The fingerprint of a certificate as it is saved and shown: SHA-256 of its DER bytes, upper-case hex pairs separated by colons.</summary>
    public static string Format(byte[] der)
        => "SHA256:" + string.Join(':', SHA256.HashData(der).Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Whether a server that shows <paramref name="seen"/> is trusted when <paramref name="expected"/> is saved (nothing saved = trust on first use).</summary>
    public static bool Trusts(string? expected, string seen)
        => string.IsNullOrEmpty(expected) || string.Equals(Normalize(expected), Normalize(seen), StringComparison.Ordinal);

    private static string Normalize(string fingerprint)
    {
        var text = fingerprint.Trim();
        if (text.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[7..];
        }

        return text.Replace(":", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
    }
}

/// <summary>
/// Stores backups in a folder of an FTP server with FluentFTP: plain FTP, explicit FTPS (AUTH TLS on the plain port, the default) or implicit FTPS (990).
/// Passive mode only (EPSV first, then PASV; a PASV answer with an unroutable address is reached at the host of the control connection). An archive is
/// streamed while it is made, under a temporary name, and renamed into place when it is complete; the folder (and its parents) is created when missing.
/// The TLS certificate is pinned: once a fingerprint is saved a different certificate is refused, and a self-signed one is accepted only through that pin
/// (the first successful test saves it, as the host key of an SFTP target).
/// </summary>
public sealed class FtpBackupStorage : IBackupStorage
{
    public const int DefaultPort = 21;
    public const int DefaultImplicitPort = 990;

    /// <summary>The prefix of a file while it is written; renamed to its own name when complete.</summary>
    public const string TempPrefix = ".upload-";

    private const string ProbePrefix = ".write-test-";

    private readonly FtpConnectionInfo _info;

    public FtpBackupStorage(FtpConnectionInfo info)
    {
        _info = info;
    }

    /// <summary>What the server showed of its certificate on the last connection.</summary>
    public CertificateCheck Certificate { get; } = new();

    /// <summary>The port when none is given: 990 for implicit FTPS, else 21.</summary>
    public static int PortOf(int? port, FtpEncryption encryption)
        => port is > 0 ? port.Value : encryption == FtpEncryption.Implicit ? DefaultImplicitPort : DefaultPort;

    /// <summary>The API name of an encryption mode.</summary>
    public static string EncryptionName(FtpEncryption encryption) => encryption switch
    {
        FtpEncryption.Implicit => "implicit",
        FtpEncryption.None => "none",
        _ => "explicit",
    };

    /// <summary>The mode of an API name; blank = explicit, null when unknown.</summary>
    public static FtpEncryption? ParseEncryption(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "" or "explicit" => FtpEncryption.Explicit,
        "implicit" => FtpEncryption.Implicit,
        "none" => FtpEncryption.None,
        _ => null,
    };

    /// <summary>Why the input cannot be an FTP target, or null.</summary>
    public static string? Problem(string? host, int? port)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains("://", StringComparison.Ordinal) || host.Any(char.IsWhiteSpace) || host.Contains('/'))
        {
            return "Please enter the host name or IP address of the FTP server (without ftp://).";
        }

        if (port is < 1 or > 65535)
        {
            return "The port must be between 1 and 65535.";
        }

        return null;
    }

    /// <summary>The configured folder as an FTP path: backslashes become slashes, empty = the login folder ("").</summary>
    public static string NormalizeDirectory(string? directory)
    {
        var text = (directory ?? string.Empty).Trim().Replace('\\', '/');
        while (text.Contains("//", StringComparison.Ordinal))
        {
            text = text.Replace("//", "/", StringComparison.Ordinal);
        }

        if (text.Length > 1)
        {
            text = text.TrimEnd('/');
        }

        return text is "." or "./" ? string.Empty : text;
    }

    /// <summary>The folder joined with a file name the way FTP paths are written (an empty folder = the login folder).</summary>
    public static string Join(string directory, string fileName)
        => directory.Length == 0 ? fileName : directory.TrimEnd('/') + "/" + fileName;

    public Task<Stream> OpenWriteAsync(string fileName, CancellationToken cancellationToken = default)
    {
        var name = SafeName(fileName);
        var client = Connect();
        try
        {
            var dir = EnsureDirectory(client);
            var temp = Join(dir, TempPrefix + Guid.NewGuid().ToString("N")[..8] + "-" + name);
            var stream = client.OpenWrite(temp, FtpDataType.Binary, checkIfFileExists: false);
            return Task.FromResult<Stream>(new UploadStream(stream, client, temp, Join(dir, name), this));
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw Wrap(ex, "write", fileName);
        }
    }

    public Task<Stream> OpenReadAsync(string fileName, CancellationToken cancellationToken = default)
    {
        var client = Connect();
        try
        {
            var path = Join(NormalizeDirectory(_info.Directory), SafeName(fileName));
            if (!client.FileExists(path))
            {
                throw new FileNotFoundException("The backup file no longer exists on the FTP server.", fileName);
            }

            var stream = client.OpenRead(path, FtpDataType.Binary, 0L, checkIfFileExists: false);
            return Task.FromResult<Stream>(new DownloadStream(stream, client));
        }
        catch (FileNotFoundException)
        {
            client.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            client.Dispose();
            throw Wrap(ex, "read", fileName);
        }
    }

    public Task DeleteAsync(string fileName, CancellationToken cancellationToken = default)
    {
        using var client = Connect();
        try
        {
            var path = Join(NormalizeDirectory(_info.Directory), SafeName(fileName));
            if (client.FileExists(path))
            {
                client.DeleteFile(path);
            }
        }
        catch (Exception ex)
        {
            throw Wrap(ex, "delete", fileName);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BackupFileInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var client = Connect();
        try
        {
            var dir = NormalizeDirectory(_info.Directory);
            if (dir.Length > 0 && !client.DirectoryExists(dir))
            {
                return Task.FromResult<IReadOnlyList<BackupFileInfo>>(Array.Empty<BackupFileInfo>());
            }

            var files = client.GetListing(dir.Length == 0 ? client.GetWorkingDirectory() : dir)
                .Where(f => f.Type == FtpObjectType.File && IsArchiveName(f.Name))
                .Select(f => new BackupFileInfo(f.Name, f.Size, f.Modified == DateTime.MinValue ? null : DateTime.SpecifyKind(f.Modified, DateTimeKind.Utc)))
                .ToList();
            return Task.FromResult<IReadOnlyList<BackupFileInfo>>(files);
        }
        catch (Exception ex)
        {
            throw Wrap(ex, "list", null);
        }
    }

    public Task TestAsync(CancellationToken cancellationToken = default)
    {
        using var client = Connect();
        try
        {
            var dir = EnsureDirectory(client);
            var probe = Join(dir, ProbePrefix + Guid.NewGuid().ToString("N"));
            var status = client.UploadBytes("ok"u8.ToArray(), probe, FtpRemoteExists.NoCheck, createRemoteDir: false);
            if (status != FtpStatus.Success)
            {
                throw new IOException("the test file could not be written");
            }

            client.DeleteFile(probe);
        }
        catch (Exception ex)
        {
            throw Wrap(ex, "write a test file", null);
        }

        return Task.CompletedTask;
    }

    /// <summary>A file the listing shows: not a test file and not an archive that is still being written.</summary>
    public static bool IsArchiveName(string name)
        => !name.StartsWith(ProbePrefix, StringComparison.Ordinal) && !name.StartsWith(TempPrefix, StringComparison.Ordinal);

    private static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        if (string.IsNullOrEmpty(name) || name is "." or "..")
        {
            throw new ArgumentException($"Invalid backup file name: '{fileName}'.", nameof(fileName));
        }

        return name;
    }

    /// <summary>Creates the folder and its parents when missing; returns its path ("" = the login folder).</summary>
    private static string EnsureDirectory(FtpClient client, string dir)
    {
        if (dir.Length > 0 && !client.DirectoryExists(dir))
        {
            client.CreateDirectory(dir, force: true);
        }

        return dir;
    }

    private string EnsureDirectory(FtpClient client) => EnsureDirectory(client, NormalizeDirectory(_info.Directory));

    private FtpClient Connect()
    {
        var user = string.IsNullOrWhiteSpace(_info.Username) ? "anonymous" : _info.Username.Trim();
        var password = string.IsNullOrWhiteSpace(_info.Username) ? (string.IsNullOrEmpty(_info.Password) ? "anonymous@" : _info.Password) : _info.Password ?? string.Empty;
        var config = new FtpConfig
        {
            EncryptionMode = _info.Encryption switch
            {
                FtpEncryption.None => FtpEncryptionMode.None,
                FtpEncryption.Implicit => FtpEncryptionMode.Implicit,
                _ => FtpEncryptionMode.Explicit,
            },
            DataConnectionEncryption = _info.Encryption != FtpEncryption.None,
            // EPSV, then PASV (an unroutable PASV address is replaced by the host of the control connection); never active mode.
            DataConnectionType = FtpDataConnectionType.AutoPassive,
            ConnectTimeout = 20_000,
            ReadTimeout = 60_000,
            DataConnectionConnectTimeout = 20_000,
            DataConnectionReadTimeout = 300_000,
            RetryAttempts = 1,
            ValidateAnyCertificate = false,
        };

        var client = new FtpClient(_info.Host.Trim(), new NetworkCredential(user, password), PortOf(_info.Port, _info.Encryption), config);
        client.ValidateCertificate += (_, e) =>
        {
            var seen = CertificateCheck.Format(e.Certificate.GetRawCertData());
            Certificate.Seen ??= seen;
            if (!string.Equals(Certificate.Seen, seen, StringComparison.Ordinal))
            {
                // The data connection showed another certificate than the control connection: refused.
                Certificate.Rejected = true;
                e.Accept = false;
                return;
            }

            // Pinned: exactly that certificate, also a self-signed one. Not pinned yet: trust on first use (the test saves it).
            e.Accept = CertificateCheck.Trusts(_info.CertificateFingerprint, seen);
            Certificate.Rejected = !e.Accept;
        };

        try
        {
            client.Connect();
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (Certificate.Rejected)
            {
                throw new IOException($"FTP: the TLS certificate of {_info.Host} has changed (now {Certificate.Seen}, saved {_info.CertificateFingerprint}). "
                    + "If the server got a new certificate on purpose, clear the saved certificate of the target.", ex);
            }

            throw Wrap(ex, "connect", null);
        }
    }

    private Exception Wrap(Exception ex, string what, string? fileName)
    {
        if (ex is IOException { Message: var m } && m.StartsWith("FTP:", StringComparison.Ordinal))
        {
            return ex;
        }

        var reason = ex switch
        {
            FtpAuthenticationException => "the user name or password is wrong",
            FtpSecurityNotAvailableException => "the server does not offer TLS (choose plain FTP, or implicit FTPS)",
            FtpCommandException { CompletionCode: "550" or "553" } c => $"the server refused it ({c.Message})",
            FtpCommandException c => c.Message,
            TimeoutException => "the server did not answer in time",
            System.Net.Sockets.SocketException => $"the server did not answer ({ex.Message})",
            System.Security.Authentication.AuthenticationException => $"TLS failed ({ex.Message})",
            FtpException { InnerException: { } inner } => inner.Message,
            _ => ex.Message,
        };
        return new IOException($"FTP: could not {what}{(fileName is null ? string.Empty : $" '{fileName}'")} at {_info.Host}: {reason}.", ex);
    }

    /// <summary>The stream of a download that also closes its connection when disposed.</summary>
    private sealed class DownloadStream(Stream inner, FtpClient client) : WrappedStream(inner)
    {
        protected override void Close(bool disposing)
        {
            Inner.Dispose();
            client.Dispose();
        }
    }

    /// <summary>
    /// The stream of an upload: when it is disposed the transfer is finished (the server's reply read), the temporary file renamed to its own name
    /// and the connection closed. A transfer the server did not confirm leaves no file under the own name.
    /// </summary>
    private sealed class UploadStream(Stream inner, FtpClient client, string tempPath, string finalPath, FtpBackupStorage owner) : WrappedStream(inner)
    {
        protected override void Close(bool disposing)
        {
            try
            {
                Inner.Dispose();
                var reply = client.GetReply();
                if (!reply.Success)
                {
                    TryDelete();
                    throw new IOException($"FTP: the server did not confirm the upload of '{Path.GetFileName(finalPath)}' at {owner._info.Host}: {reply.Code} {reply.Message}.");
                }

                // The name is unique; MoveFile with Overwrite in case a server keeps an older file of the same name.
                if (!client.MoveFile(tempPath, finalPath, FtpRemoteExists.Overwrite))
                {
                    TryDelete();
                    throw new IOException($"FTP: '{Path.GetFileName(finalPath)}' could not be renamed into place at {owner._info.Host}.");
                }
            }
            catch (Exception ex) when (ex is not IOException { Message: var m } || !m.StartsWith("FTP:", StringComparison.Ordinal))
            {
                TryDelete();
                throw owner.Wrap(ex, "finish the upload of", Path.GetFileName(finalPath));
            }
            finally
            {
                client.Dispose();
            }
        }

        private void TryDelete()
        {
            try
            {
                if (client.IsConnected)
                {
                    client.DeleteFile(tempPath);
                }
            }
            catch (Exception)
            {
                // best effort: the listing hides a temporary file anyway
            }
        }
    }

    /// <summary>A forward-only stream over another one; <see cref="Close(bool)"/> runs once.</summary>
    private abstract class WrappedStream(Stream inner) : Stream
    {
        private bool _closed;

        protected Stream Inner { get; } = inner;

        public override bool CanRead => Inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => Inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => Inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Inner.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => Inner.Write(buffer, offset, count);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => Inner.WriteAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected abstract void Close(bool disposing);

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_closed)
            {
                _closed = true;
                Close(disposing);
            }

            base.Dispose(disposing);
        }
    }
}
