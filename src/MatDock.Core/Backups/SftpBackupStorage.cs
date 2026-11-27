using System.Text;
using MatDock.Core.Ssh;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace MatDock.Core.Backups;

/// <summary>
/// Decrypted connection details for an SFTP target. <paramref name="Directory"/> is the folder on the server (absolute, or relative to the
/// user's home); <paramref name="HostKeyFingerprint"/> the saved SHA256 fingerprint (null = trust on first use).
/// </summary>
public sealed record SftpConnectionInfo(
    string Host, int Port, string? Directory, string Username, string? Password, string? PrivateKey, string? HostKeyFingerprint);

/// <summary>
/// Stores backups in a folder of an SSH server over SFTP (a NAS, a Linux box, a hosting account) with SSH.NET: an archive is streamed while it
/// is made, the folder (and its parents) is created when missing. Password or private-key sign-in; both stored encrypted with the target.
/// The host key is pinned: once a fingerprint is saved a different key is refused, as a man in the middle would show one.
/// </summary>
public sealed class SftpBackupStorage : IBackupStorage
{
    public const int DefaultPort = 22;

    private readonly SftpConnectionInfo _info;

    public SftpBackupStorage(SftpConnectionInfo info)
    {
        _info = info;
    }

    /// <summary>What the server showed of its host key on the last connection (filled during <see cref="TestAsync"/> and every other call).</summary>
    public HostKeyCheck HostKey { get; } = new();

    /// <summary>Why the input cannot be an SFTP target, or null.</summary>
    public static string? Problem(string? host, int? port, string? username, string? password, string? privateKey, bool hasStoredSecret)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains("://", StringComparison.Ordinal) || host.Any(char.IsWhiteSpace))
        {
            return "Please enter the host name or IP address of the SFTP server (without sftp://).";
        }

        if (port is < 1 or > 65535)
        {
            return "The port must be between 1 and 65535.";
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            return "Please enter the user name.";
        }

        if (string.IsNullOrEmpty(password) && string.IsNullOrWhiteSpace(privateKey) && !hasStoredSecret)
        {
            return "Enter a password or a private key.";
        }

        if (!string.IsNullOrWhiteSpace(privateKey) && LoadKey(privateKey) is null)
        {
            return "The private key could not be read (OpenSSH or PEM format, without a passphrase).";
        }

        return null;
    }

    public Task<Stream> OpenWriteAsync(string fileName, CancellationToken cancellationToken = default)
    {
        var client = Connect();
        try
        {
            var dir = EnsureDirectory(client);
            var stream = client.Open(Join(dir, SafeName(fileName)), FileMode.Create, FileAccess.Write);
            return Task.FromResult<Stream>(new OwningStream(stream, client));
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
            var stream = client.OpenRead(Join(Directory(client), SafeName(fileName)));
            return Task.FromResult<Stream>(new OwningStream(stream, client));
        }
        catch (SftpPathNotFoundException)
        {
            client.Dispose();
            throw new FileNotFoundException("The backup file no longer exists on the SFTP server.", fileName);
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
            client.DeleteFile(Join(Directory(client), SafeName(fileName)));
        }
        catch (SftpPathNotFoundException)
        {
            // gone already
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
        var dir = Directory(client);
        if (!client.Exists(dir))
        {
            return Task.FromResult<IReadOnlyList<BackupFileInfo>>(Array.Empty<BackupFileInfo>());
        }

        try
        {
            var files = client.ListDirectory(dir)
                .Where(f => f.IsRegularFile && !f.Name.StartsWith(".write-test-", StringComparison.Ordinal))
                .Select(f => new BackupFileInfo(f.Name, f.Length, f.LastWriteTimeUtc))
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
            var probe = Join(dir, $".write-test-{Guid.NewGuid():N}");
            client.WriteAllText(probe, "ok");
            client.DeleteFile(probe);
        }
        catch (Exception ex)
        {
            throw Wrap(ex, "write a test file", null);
        }

        return Task.CompletedTask;
    }

    /// <summary>The folder joined with a file name the way SFTP paths are written.</summary>
    public static string Join(string directory, string fileName)
        => directory.Length == 0 ? fileName : directory.TrimEnd('/') + "/" + fileName;

    /// <summary>The configured folder as an SFTP path: backslashes become slashes, empty = the user's home (".").</summary>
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

        return text.Length == 0 ? "." : text;
    }

    private static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        if (string.IsNullOrEmpty(name) || name is "." or "..")
        {
            throw new ArgumentException($"Invalid backup file name: '{fileName}'.", nameof(fileName));
        }

        return name;
    }

    private string Directory(SftpClient client)
    {
        var dir = NormalizeDirectory(_info.Directory);
        return dir == "." ? client.WorkingDirectory : dir;
    }

    /// <summary>Creates the folder and its parents when missing; returns its path.</summary>
    private string EnsureDirectory(SftpClient client)
    {
        var dir = Directory(client);
        if (client.Exists(dir))
        {
            return dir;
        }

        var absolute = dir.StartsWith('/');
        var built = absolute ? "/" : string.Empty;
        foreach (var segment in dir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            built = built.Length == 0 ? segment : built.TrimEnd('/') + "/" + segment;
            if (!client.Exists(built))
            {
                client.CreateDirectory(built);
            }
        }

        return dir;
    }

    private SftpClient Connect()
    {
        var methods = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(_info.PrivateKey))
        {
            var key = LoadKey(_info.PrivateKey) ?? throw new IOException("SFTP: the private key could not be read.");
            methods.Add(new PrivateKeyAuthenticationMethod(_info.Username, key));
        }

        if (!string.IsNullOrEmpty(_info.Password))
        {
            var password = _info.Password;
            methods.Add(new PasswordAuthenticationMethod(_info.Username, password));
            var interactive = new KeyboardInteractiveAuthenticationMethod(_info.Username);
            interactive.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts)
                {
                    prompt.Response = password;
                }
            };
            methods.Add(interactive);
        }

        if (methods.Count == 0)
        {
            throw new IOException("SFTP: there is no password and no private key to sign in with.");
        }

        var connection = new ConnectionInfo(_info.Host, _info.Port <= 0 ? DefaultPort : _info.Port, _info.Username, methods.ToArray())
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        var client = new SftpClient(connection) { OperationTimeout = TimeSpan.FromMinutes(5) };
        client.HostKeyReceived += (_, e) =>
        {
            var seen = HostKeyCheck.Format(e.FingerPrintSHA256);
            HostKey.Seen = seen;
            e.CanTrust = HostKeyCheck.Trusts(_info.HostKeyFingerprint, seen);
            HostKey.Rejected = !e.CanTrust;
        };

        try
        {
            client.Connect();
            return client;
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (HostKey.Rejected)
            {
                throw new IOException($"SFTP: the host key of {_info.Host} has changed (now {HostKey.Seen}, saved {_info.HostKeyFingerprint}). "
                    + "If the server was set up again on purpose, clear the saved key of the target.", ex);
            }

            throw Wrap(ex, "connect", null);
        }
    }

    private static IPrivateKeySource? LoadKey(string pem)
    {
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(pem.Trim() + "\n"));
            return new PrivateKeyFile(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private Exception Wrap(Exception ex, string what, string? fileName)
    {
        if (ex is IOException { Message: var m } && m.StartsWith("SFTP:", StringComparison.Ordinal))
        {
            return ex;
        }

        var reason = ex switch
        {
            SshAuthenticationException => "the user name, password or key is wrong",
            SftpPermissionDeniedException => "the user may not do that here",
            SftpPathNotFoundException => "the folder or file is not there",
            SshConnectionException or System.Net.Sockets.SocketException => $"the server did not answer ({ex.Message})",
            SshOperationTimeoutException => "the server did not answer in time",
            _ => ex.Message,
        };
        return new IOException($"SFTP: could not {what}{(fileName is null ? string.Empty : $" '{fileName}'")} at {_info.Host}: {reason}.", ex);
    }

    /// <summary>The stream of a file that also closes its connection when disposed.</summary>
    private sealed class OwningStream(Stream inner, SftpClient client) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            client.Dispose();
            await base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                client.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
