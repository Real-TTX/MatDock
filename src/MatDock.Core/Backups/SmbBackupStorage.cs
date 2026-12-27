using System.Net;
using System.Net.Sockets;
using SMBLibrary;
using SMBLibrary.Client;

namespace MatDock.Core.Backups;

/// <summary>Decrypted connection details for an SMB target.</summary>
public sealed record SmbConnectionInfo(string Host, string Share, string? Directory, string? Username, string? Password, string? Domain);

/// <summary>
/// Stores backups on an SMB/CIFS network share (NAS) using the pure-C# SMBLibrary client — no OS mount
/// needed in the container. NOTE: exercised against a real NAS is still to be verified.
/// </summary>
public sealed class SmbBackupStorage : IBackupStorage
{
    /// <summary>
    /// How long the share may take for one answer. The five seconds of SMBLibrary end a backup whenever a NAS wakes a disk or writes its cache down.
    /// </summary>
    private static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(20);

    /// <summary>FILE_READ_ATTRIBUTES: the right to ask how long the file is.</summary>
    private const AccessMask ReadAttributes = (AccessMask)0x80;

    private readonly SmbConnectionInfo _info;

    public SmbBackupStorage(SmbConnectionInfo info)
    {
        _info = info;
    }

    /// <summary>Somebody waits for a page or a download: a share that is off is said soon.</summary>
    private static readonly IReadOnlyList<TimeSpan> ReadFirst = [TimeSpan.FromSeconds(2)];

    // On a thread of its own: connecting cannot be ended, but nobody has to wait for it (a file that opens too late closes itself).
    public Task<Stream> OpenWriteAsync(string fileName, CancellationToken cancellationToken = default)
        => Task.Run<Stream>(() => new SmbWriteStream(new SmbFile(again => Open(fileName, write: true, again), ct: cancellationToken)), cancellationToken).WaitAsync(cancellationToken);

    public Task<Stream> OpenReadAsync(string fileName, CancellationToken cancellationToken = default)
        => Task.Run<Stream>(() => new SmbReadStream(new SmbFile(again => Open(fileName, write: false, again), first: ReadFirst, ct: cancellationToken)), cancellationToken).WaitAsync(cancellationToken);

    public Task<Stream> OpenReadPatientlyAsync(string fileName)
        => Task.Run<Stream>(() => new SmbReadStream(new SmbFile(again => Open(fileName, write: false, again))));

    private SmbOpenFile Open(string fileName, bool write, bool again)
    {
        var session = SmbSession.Open(_info, TransferTimeout);
        try
        {
            if (write && !again)
            {
                session.EnsureDirectory(_info.Directory);
            }

            // Shared for writing too: after a break the share may still hold the file open for the old connection.
            var path = BuildPath(_info.Directory, fileName);
            var status = session.FileStore.CreateFile(out var handle, out _, path,
                (write ? AccessMask.GENERIC_WRITE | ReadAttributes : AccessMask.GENERIC_READ) | AccessMask.SYNCHRONIZE, SMBLibrary.FileAttributes.Normal,
                ShareAccess.Read | ShareAccess.Write, write && !again ? CreateDisposition.FILE_OVERWRITE_IF : CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
            if (status != NTStatus.STATUS_SUCCESS)
            {
                throw SmbFile.Failure(status, $"The file '{path}' could not be {(write && !again ? "created" : "opened")}: {SmbFile.Describe(status)}.");
            }

            long? length = null;
            if (write && again)
            {
                status = session.FileStore.GetFileInformation(out var file, handle, FileInformationClass.FileStandardInformation);
                length = status == NTStatus.STATUS_SUCCESS && file is FileStandardInformation standard ? standard.EndOfFile
                    : throw SmbFile.Failure(status, $"The share does not say how long '{path}' is: {SmbFile.Describe(status)}.");
            }

            return new SmbOpenFile(session.FileStore, handle, ChunkSize(write ? session.Client.MaxWriteSize : session.Client.MaxReadSize), session, session.Client.Disconnect, length);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public Task DeleteAsync(string fileName, CancellationToken cancellationToken = default)
    {
        using var session = SmbSession.Open(_info, AnswerTimeout);
        var path = BuildPath(_info.Directory, fileName);
        var status = session.FileStore.CreateFile(out var handle, out _, path,
            AccessMask.DELETE, SMBLibrary.FileAttributes.Normal, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete,
            CreateDisposition.FILE_OPEN, CreateOptions.FILE_DELETE_ON_CLOSE, null);
        if (status == NTStatus.STATUS_SUCCESS)
        {
            session.FileStore.CloseFile(handle); // FILE_DELETE_ON_CLOSE removes it
        }
        else if (status is not (NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND))
        {
            // Said, so that a half archive is not taken for removed: the recovery tries again.
            throw new IOException($"The file '{path}' could not be removed: {SmbFile.Describe(status)}.");
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BackupFileInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var session = SmbSession.Open(_info, AnswerTimeout);
            var dir = (_info.Directory ?? string.Empty).Replace('/', '\\').Trim('\\');
            var status = session.FileStore.CreateFile(out var handle, out _, dir,
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, SMBLibrary.FileAttributes.Directory,
                ShareAccess.Read | ShareAccess.Write, CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
            if (status != NTStatus.STATUS_SUCCESS)
            {
                return Task.FromResult<IReadOnlyList<BackupFileInfo>>(Array.Empty<BackupFileInfo>());
            }

            session.FileStore.QueryDirectory(out var entries, handle, "*", FileInformationClass.FileDirectoryInformation);
            session.FileStore.CloseFile(handle);

            var list = new List<BackupFileInfo>();
            if (entries is not null)
            {
                foreach (var e in entries)
                {
                    if (e is FileDirectoryInformation f && (f.FileAttributes & SMBLibrary.FileAttributes.Directory) == 0
                        && f.FileName is not "." and not "..")
                    {
                        list.Add(new BackupFileInfo(f.FileName, f.EndOfFile, f.LastWriteTime));
                    }
                }
            }

            return Task.FromResult<IReadOnlyList<BackupFileInfo>>(list);
        }
        catch
        {
            return Task.FromResult<IReadOnlyList<BackupFileInfo>>(Array.Empty<BackupFileInfo>());
        }
    }

    public Task TestAsync(CancellationToken cancellationToken = default)
    {
        using var session = SmbSession.Open(_info, AnswerTimeout);
        session.EnsureDirectory(_info.Directory);
        return Task.CompletedTask;
    }

    private static int ChunkSize(uint negotiated)
        // Never exceed the negotiated maximum; only cap the upper bound for memory.
        => negotiated == 0 ? 65536 : (int)Math.Min(negotiated, 1_048_576u);

    private static string BuildPath(string? directory, string fileName)
    {
        var name = Path.GetFileName(fileName);
        var dir = (directory ?? string.Empty).Replace('/', '\\').Trim('\\');
        return dir.Length == 0 ? name : $"{dir}\\{name}";
    }
}

/// <summary>An open SMB connection (client + tree). Dispose closes tree, logoff and disconnect.</summary>
internal sealed class SmbSession : IDisposable
{
    public required SMB2Client Client { get; init; }
    public required ISMBFileStore FileStore { get; init; }

    public static SmbSession Open(SmbConnectionInfo info, TimeSpan answer)
    {
        var client = new SMB2Client((int)answer.TotalMilliseconds);
        var address = ResolveHost(info.Host);
        if (!client.Connect(address, SMBTransportType.DirectTCPTransport))
        {
            throw new IOException($"SMB: could not connect to {info.Host} (port 445).");
        }

        var login = client.Login(info.Domain ?? string.Empty, info.Username ?? string.Empty, info.Password ?? string.Empty);
        if (login != NTStatus.STATUS_SUCCESS)
        {
            client.Disconnect();
            throw SmbFile.Failure(login, $"SMB login failed ({login}).");
        }

        var fileStore = client.TreeConnect(info.Share, out var status);
        if (status != NTStatus.STATUS_SUCCESS || fileStore is null)
        {
            client.Logoff();
            client.Disconnect();
            throw SmbFile.Failure(status, $"SMB share '{info.Share}' not reachable ({status}).");
        }

        return new SmbSession { Client = client, FileStore = fileStore };
    }

    /// <summary>Creates the directory tree (best effort) so the file can be written.</summary>
    public void EnsureDirectory(string? directory)
    {
        var dir = (directory ?? string.Empty).Replace('/', '\\').Trim('\\');
        if (dir.Length == 0)
        {
            return;
        }

        var cumulative = string.Empty;
        foreach (var segment in dir.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            cumulative = cumulative.Length == 0 ? segment : $"{cumulative}\\{segment}";
            var status = FileStore.CreateFile(out var handle, out _, cumulative,
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, SMBLibrary.FileAttributes.Directory,
                ShareAccess.Read | ShareAccess.Write, CreateDisposition.FILE_OPEN_IF,
                CreateOptions.FILE_DIRECTORY_FILE, null);
            if (status == NTStatus.STATUS_SUCCESS)
            {
                FileStore.CloseFile(handle);
            }
        }
    }

    private static IPAddress ResolveHost(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            return ip;
        }

        var addresses = Dns.GetHostAddresses(host);
        return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
               ?? addresses.FirstOrDefault()
               ?? throw new IOException($"SMB: host '{host}' could not be resolved.");
    }

    public void Dispose()
    {
        try { FileStore.Disconnect(); } catch { /* best effort */ }
        try { Client.Logoff(); } catch { /* best effort */ }
        try { Client.Disconnect(); } catch { /* best effort */ }
    }
}
