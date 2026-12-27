using SMBLibrary;
using SMBLibrary.Client;

namespace MatDock.Core.Backups;

/// <summary>A file at a share, open on a connection of its own.</summary>
/// <param name="Drop">Cuts the connection without a word: one that does not answer would let every goodbye wait for its answer too.</param>
/// <param name="Length">How much the share has of a file that is opened again to be written on; null = nobody asked.</param>
internal sealed record SmbOpenFile(ISMBFileStore Store, object Handle, int Chunk, IDisposable Session, Action Drop, long? Length = null) : IDisposable
{
    public void Dispose()
    {
        try { Store.CloseFile(Handle); } catch { /* best effort */ }
        try { Session.Dispose(); } catch { /* best effort */ }
    }
}

/// <summary>
/// A file at a share that outlives a break: a NAS that wakes its disks, checks a RAID or restarts its network answers late or drops the connection. Each step
/// says where it reads or writes, so on a new connection it is simply taken again and the transfer goes on.
/// </summary>
/// <param name="open">Opens the file; the argument is true when it is opened again and must keep what is in it.</param>
/// <param name="waits">How long to wait before each new connection; after the last one the transfer fails. Any step that works starts over.</param>
/// <param name="first">The same for the first time it is opened, when nothing is under way yet that would be lost.</param>
/// <param name="ct">Ends the opening; afterwards <see cref="Dispose"/> does.</param>
internal sealed class SmbFile : IDisposable
{
    /// <summary>About three minutes, plus the time each try waits for its answer.</summary>
    public static readonly IReadOnlyList<TimeSpan> Waits = [.. new[] { 1, 5, 15, 30, 60, 60 }.Select(s => TimeSpan.FromSeconds(s))];

    private readonly Func<bool, SmbOpenFile> _open;
    private IReadOnlyList<TimeSpan> _waits;
    private readonly CancellationTokenSource _closed = new();
    private readonly Lock _gate = new();
    private SmbOpenFile? _file;
    private bool _again;

    public SmbFile(Func<bool, SmbOpenFile> open, IReadOnlyList<TimeSpan>? waits = null, IReadOnlyList<TimeSpan>? first = null, CancellationToken ct = default)
    {
        (_open, _waits) = (open, first ?? waits ?? Waits);
        try
        {
            using var end = ct.Register(Dispose);
            Run("The file could not be opened at the share", (_, _) => NTStatus.STATUS_SUCCESS);
        }
        catch when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        if (ct.IsCancellationRequested)
        {
            Dispose();
            throw new OperationCanceledException(ct);
        }

        _waits = waits ?? Waits;
    }

    /// <summary>
    /// What the share has said it wrote. It may have it in its memory only: a NAS that crashed comes back with less, and writing on would leave a hole of zeros
    /// in a backup that counts as good.
    /// </summary>
    public long Written { get; set; }

    /// <summary>The most a step may move at once.</summary>
    public int Chunk => _file?.Chunk ?? 65536;

    /// <summary>Takes one step, on a new connection when this one does not answer any more.</summary>
    public NTStatus Run(string what, Func<ISMBFileStore, object, NTStatus> step)
    {
        for (var attempt = 0; ; attempt++)
        {
            string problem;
            try
            {
                var file = _file;
                if (file is null)
                {
                    file = Take(_open(_again));
                    _again = true;
                    if (file.Length < Written)
                    {
                        Leave()?.Dispose();
                        throw new SmbRefusedException($"{what}: the share lost a part of it that it had confirmed ({file.Length} of {Written} bytes are left), it may have restarted.");
                    }
                }

                var status = step(file.Store, file.Handle);
                if (status is NTStatus.STATUS_SUCCESS or NTStatus.STATUS_END_OF_FILE)
                {
                    return status;
                }

                problem = Describe(status);
                if (IsFinal(status))
                {
                    throw new SmbRefusedException($"{what}: {problem}.");
                }
            }
            catch (Exception ex) when (ex is not SmbRefusedException)
            {
                // The connection itself is gone: SMBLibrary throws whatever its socket or its state made of it.
                problem = ex.Message.TrimEnd('.');
            }

            try { Leave()?.Drop(); } catch { /* it is gone */ }
            if (attempt >= _waits.Count || _closed.IsCancellationRequested)
            {
                throw new IOException($"{what}: {problem} (tried {attempt + 1} times).");
            }

            _closed.Token.WaitHandle.WaitOne(_waits[attempt]);
        }
    }

    /// <summary>Opening takes a while, and whoever wanted the file may have gone meanwhile: then nobody would close it.</summary>
    private SmbOpenFile Take(SmbOpenFile opened)
    {
        lock (_gate)
        {
            if (!_closed.IsCancellationRequested)
            {
                return _file = opened;
            }
        }

        opened.Dispose();
        throw new ObjectDisposedException(nameof(SmbFile));
    }

    private SmbOpenFile? Leave()
    {
        lock (_gate)
        {
            var file = _file;
            _file = null;
            return file;
        }
    }

    /// <summary>What another try would not change.</summary>
    public static bool IsFinal(NTStatus status) => status is NTStatus.STATUS_DISK_FULL or NTStatus.STATUS_ACCESS_DENIED or NTStatus.STATUS_MEDIA_WRITE_PROTECTED
        or NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND
        or NTStatus.STATUS_LOGON_FAILURE or NTStatus.STATUS_BAD_NETWORK_NAME;

    /// <summary>The error of a step before the file is open: one that would come again is not tried again.</summary>
    public static IOException Failure(NTStatus status, string message) => IsFinal(status) ? new SmbRefusedException(message) : new IOException(message);

    public static string Describe(NTStatus status) => status switch
    {
        NTStatus.STATUS_IO_TIMEOUT => "the share did not answer in time",
        NTStatus.STATUS_INVALID_SMB => "the share closed the connection",
        NTStatus.STATUS_DISK_FULL => "the share is full",
        NTStatus.STATUS_ACCESS_DENIED => "the share denies access",
        NTStatus.STATUS_MEDIA_WRITE_PROTECTED => "the share is read-only",
        NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND => "the file is not there",
        _ => $"the share answered {status}",
    };

    public void Dispose()
    {
        lock (_gate)
        {
            _closed.Cancel();
        }

        Leave()?.Dispose();
    }
}

/// <summary>The share said no, and would again.</summary>
internal sealed class SmbRefusedException(string message) : IOException(message);

/// <summary>Write-only stream over a file at a share.</summary>
internal sealed class SmbWriteStream(SmbFile file) : Stream
{
    private long _offset;

    public override bool CanWrite => true;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _offset; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var done = 0;
        while (done < count)
        {
            var written = 0;
            file.Run("The backup could not be written to the share", (store, handle) =>
            {
                var status = store.WriteFile(out written, handle, _offset, buffer[(offset + done)..(offset + done + Math.Min(count - done, file.Chunk))]);
                return status == NTStatus.STATUS_SUCCESS && written <= 0 ? throw new IOException("the share wrote nothing") : status;
            });
            _offset += written;
            file.Written = _offset;
            done += written;
        }
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            file.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Read-only stream over a file at a share.</summary>
internal sealed class SmbReadStream(SmbFile file) : Stream
{
    private long _offset;
    private byte[] _data = [];
    private int _at;

    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _offset; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_at == _data.Length)
        {
            byte[]? data = null;
            var status = file.Run("The backup could not be read from the share", (store, handle) => store.ReadFile(out data, handle, _offset, file.Chunk));
            if (status == NTStatus.STATUS_END_OF_FILE || data is not { Length: > 0 })
            {
                return 0;
            }

            (_data, _at) = (data, 0);
            _offset += data.Length;
        }

        var n = Math.Min(count, _data.Length - _at);
        Array.Copy(_data, _at, buffer, offset, n);
        _at += n;
        return n;
    }

    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            file.Dispose();
        }

        base.Dispose(disposing);
    }
}
