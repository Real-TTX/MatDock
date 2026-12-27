namespace MatDock.Core.Execution;

/// <summary>
/// What a command on an SSH connection of its own sends, on its way to whoever reads it, with a limit: when the reader is slower than the host, the
/// writer (the receiving thread of the connection) waits, the connection fills up and the host waits too. The stream of SSH.NET has no limit: a backup
/// to a slow NAS piled up gigabytes in memory, a core was busy moving them, and everything else on that connection waited for it.
/// </summary>
public sealed class TransferPipe(int capacity = TransferPipe.DefaultCapacity) : Stream
{
    public const int DefaultCapacity = 8 * 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Queue<byte[]> _chunks = new();
    private readonly ManualResetEventSlim _room = new(true);
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _head;
    private int _length;
    private bool _over;

    /// <summary>What waits to be read (bytes).</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _length;
            }
        }
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>Waits while the pipe is full. After the end nothing is taken any more.</summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        var chunk = buffer.ToArray();
        while (true)
        {
            lock (_gate)
            {
                if (_over)
                {
                    return;
                }

                // One chunk always fits into an empty pipe, whatever its size.
                if (_length == 0 || _length + chunk.Length <= capacity)
                {
                    _chunks.Enqueue(chunk);
                    _length += chunk.Length;
                    _arrived.TrySetResult();
                    return;
                }

                _room.Reset();
            }

            _room.Wait();
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty)
        {
            Task arrived;
            lock (_gate)
            {
                if (_length > 0)
                {
                    return Take(buffer.Span);
                }

                if (_over)
                {
                    return 0;
                }

                if (_arrived.Task.IsCompleted)
                {
                    _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                arrived = _arrived.Task;
            }

            await arrived.WaitAsync(cancellationToken);
        }

        return 0;
    }

    private int Take(Span<byte> into)
    {
        var taken = 0;
        while (taken < into.Length && _chunks.TryPeek(out var chunk))
        {
            var part = Math.Min(chunk.Length - _head, into.Length - taken);
            chunk.AsSpan(_head, part).CopyTo(into[taken..]);
            taken += part;
            _head += part;
            if (_head == chunk.Length)
            {
                _chunks.Dequeue();
                _head = 0;
            }
        }

        _length -= taken;
        _room.Set();
        return taken;
    }

    /// <summary>Nobody reads the rest: it is dropped, and the writer never waits again.</summary>
    public void Abandon()
    {
        lock (_gate)
        {
            _chunks.Clear();
            _head = _length = 0;
            End();
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>The end of the data (the command is over): what is there can still be read, a writer that waits is let go.</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                End();
            }
        }

        base.Dispose(disposing);
    }

    private void End()
    {
        _over = true;
        _room.Set();
        _arrived.TrySetResult();
    }
}
