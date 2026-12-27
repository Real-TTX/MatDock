using System.Runtime.CompilerServices;
using MatDock.Core.Backups;
using MatDock.Core.Containers;
using MatDock.Core.Execution;
using Renci.SshNet;
using SMBLibrary;
using SMBLibrary.Client;
using Xunit;

namespace MatDock.Tests;

/// <summary>Large data on its way: the pipe that makes the host wait, and a share that breaks in the middle.</summary>
public sealed class TransferTests
{
    /// <summary>No test waits for real containers to settle.</summary>
    [ModuleInitializer]
    internal static void Hurry() => ContainerQuiesce.BetweenLooks = ContainerQuiesce.BetweenTries = TimeSpan.FromMilliseconds(5);

    [Fact]
    public async Task A_full_pipe_holds_the_writer_until_somebody_reads_and_loses_nothing()
    {
        using var pipe = new TransferPipe(1000);
        var data = new byte[50_000];
        new Random(7).NextBytes(data);
        var writer = Task.Run(() =>
        {
            foreach (var chunk in data.Chunk(300))
            {
                pipe.Write(chunk);
            }

            pipe.Dispose();
        });

        await Task.Delay(200);
        Assert.False(writer.IsCompleted);
        Assert.InRange(pipe.Waiting, 1, 1000);

        using var got = new MemoryStream();
        await pipe.CopyToAsync(got, 777);
        await writer.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(data, got.ToArray());
    }

    [Fact]
    public async Task The_end_of_a_command_and_a_reader_that_gives_up_let_the_writer_go()
    {
        foreach (var abandon in new[] { true, false })
        {
            var pipe = new TransferPipe(10);
            var writer = Task.Run(() => { pipe.Write(new byte[10]); pipe.Write(new byte[10]); pipe.Write(new byte[10]); });
            await Task.Delay(50);
            Assert.False(writer.IsCompleted);

            if (abandon)
            {
                pipe.Abandon();
            }
            else
            {
                pipe.Dispose();
            }

            await writer.WaitAsync(TimeSpan.FromSeconds(10));
            var left = new MemoryStream();
            await pipe.CopyToAsync(left);
            Assert.Equal(abandon ? 0 : 10, left.Length);
        }
    }

    [Fact]
    public async Task A_reader_waits_for_data_and_can_be_stopped()
    {
        using var pipe = new TransferPipe();
        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pipe.ReadAsync(new byte[4], stop.Token));

        var reading = pipe.ReadAsync(new byte[4]).AsTask();
        Assert.False(reading.IsCompleted);
        pipe.Write([1, 2, 3]);
        Assert.Equal(3, await reading.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary><see cref="SshHostCommand"/> hands SSH.NET its own stream through a setter that is not public: an update of the package must not take it away unseen.</summary>
    [Fact]
    public void SshNet_still_takes_a_stream_for_the_output()
    {
        var setter = typeof(SshCommand).GetProperty(nameof(SshCommand.OutputStream))!.GetSetMethod(nonPublic: true);
        Assert.NotNull(setter);
        Assert.Equal(typeof(Stream), setter.GetParameters()[0].ParameterType);
    }

    [Theory]
    [InlineData(-0.001, 86400)] // Timeout.InfiniteTimeSpan: a backup, as long as data moves
    [InlineData(0.2, 1)]
    [InlineData(600, 600)]
    [InlineData(1_000_000, 86400)]
    public void A_bridge_command_without_a_limit_does_not_get_one_second(double seconds, int sent)
        => Assert.Equal(sent, BridgeProtocol.TimeoutSeconds(TimeSpan.FromSeconds(seconds)));

    private static readonly TimeSpan[] AtOnce = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];

    [Theory]
    [InlineData(NTStatus.STATUS_IO_TIMEOUT)]
    [InlineData(NTStatus.STATUS_INVALID_SMB)]
    [InlineData(NTStatus.STATUS_USER_SESSION_DELETED)]
    public void A_share_that_breaks_gets_a_new_connection_and_the_file_goes_on_where_it_was(NTStatus status)
    {
        var share = new Share();
        var data = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        using (var file = new SmbWriteStream(new SmbFile(share.Open, AtOnce)))
        {
            file.Write(data, 0, 400);
            share.Trouble = new Queue<object>([status, status, new InvalidOperationException("not connected")]);
            file.Write(data, 400, 600);
        }

        Assert.Equal(data, share.Content.ToArray());
        Assert.Equal([false, true, true, true], share.Opened);
        Assert.Equal(3, share.Dropped);

        share.Trouble = new Queue<object>([status]);
        using var back = new SmbReadStream(new SmbFile(share.Open, AtOnce));
        using var copy = new MemoryStream();
        back.CopyTo(copy, 333);
        Assert.Equal(data, copy.ToArray());
    }

    [Fact]
    public void A_share_that_stays_away_is_given_up_with_a_word_that_helps()
    {
        var share = new Share { Trouble = new Queue<object>(Enumerable.Repeat<object>(NTStatus.STATUS_IO_TIMEOUT, 9)) };
        using var file = new SmbWriteStream(new SmbFile(share.Open, AtOnce));
        var error = Assert.Throws<IOException>(() => file.Write(new byte[10], 0, 10));
        Assert.Equal("The backup could not be written to the share: the share did not answer in time (tried 4 times).", error.Message);
    }

    [Fact]
    public void A_share_that_is_away_when_the_file_is_opened_gets_time_too_but_a_wrong_password_does_not()
    {
        var share = new Share { Away = new Queue<Exception>([new IOException("no answer"), new IOException("no answer")]) };
        using (var file = new SmbWriteStream(new SmbFile(share.Open, AtOnce)))
        {
            file.Write([1, 2], 0, 2);
        }

        Assert.Equal([1, 2], share.Content.ToArray());
        Assert.Equal([false, false, false], share.Opened); // it was never there: nothing to keep

        var refused = new Share { Away = new Queue<Exception>([SmbFile.Failure(NTStatus.STATUS_LOGON_FAILURE, "SMB login failed.")]) };
        Assert.Equal("SMB login failed.", Assert.ThrowsAny<IOException>(() => new SmbFile(refused.Open, AtOnce)).Message);
        Assert.Single(refused.Opened);
    }

    [Fact]
    public void A_share_that_lost_what_it_had_confirmed_is_not_written_on()
    {
        var share = new Share();
        using var file = new SmbWriteStream(new SmbFile(share.Open, AtOnce));
        file.Write(new byte[400], 0, 400);
        share.Content.SetLength(300); // it crashed: the rest was in its memory only
        share.Trouble = new Queue<object>([NTStatus.STATUS_IO_TIMEOUT]);

        Assert.Contains("300 of 400 bytes are left", Assert.ThrowsAny<IOException>(() => file.Write(new byte[10], 0, 10)).Message);
        Assert.Equal(300, share.Content.Length);
        Assert.Equal([false, true], share.Opened);
    }

    [Fact]
    public void A_file_that_opens_after_it_was_closed_is_not_left_open()
    {
        var share = new Share();
        var file = new SmbFile(share.Open, AtOnce);
        share.Trouble = new Queue<object>([NTStatus.STATUS_IO_TIMEOUT]);
        share.Opening = file.Dispose;

        Assert.ThrowsAny<IOException>(() => new SmbWriteStream(file).Write(new byte[10], 0, 10));

        Assert.Equal(2, share.Opened.Count);
        Assert.Equal(1, share.Closed);
        Assert.Equal(0, share.Content.Length);
    }

    [Fact]
    public void Opening_ends_when_nobody_wants_the_file_any_more_and_a_page_does_not_wait_for_minutes()
    {
        var away = new Share { Away = new Queue<Exception>(Enumerable.Repeat(new IOException("no answer"), 9)) };
        Assert.ThrowsAny<IOException>(() => new SmbFile(away.Open, SmbFile.Waits, first: [TimeSpan.Zero]));
        Assert.Equal(2, away.Opened.Count);

        using var end = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        Assert.Throws<OperationCanceledException>(() => new SmbFile(away.Open, [TimeSpan.FromMinutes(5)], ct: end.Token));

        using var late = new CancellationTokenSource();
        var share = new Share { Opening = late.Cancel };
        Assert.Throws<OperationCanceledException>(() => new SmbFile(share.Open, AtOnce, ct: late.Token));
        Assert.Equal(1, share.Closed);
    }

    [Fact]
    public void A_full_share_is_not_asked_again()
    {
        var share = new Share { Trouble = new Queue<object>([NTStatus.STATUS_DISK_FULL]) };
        using var file = new SmbWriteStream(new SmbFile(share.Open, AtOnce));
        Assert.Contains("the share is full", Assert.ThrowsAny<IOException>(() => file.Write(new byte[10], 0, 10)).Message);
        Assert.Single(share.Opened);
    }

    /// <summary>One file at a share that can be made to fail.</summary>
    private sealed class Share : ISMBFileStore, IDisposable
    {
        public MemoryStream Content { get; } = new();
        public List<bool> Opened { get; } = [];
        public int Dropped { get; private set; }
        public Queue<object> Trouble { get; set; } = new();
        public Queue<Exception> Away { get; set; } = new();
        public Action? Opening { get; set; }
        public int Closed { get; private set; }

        public SmbOpenFile Open(bool again)
        {
            Opened.Add(again);
            if (Away.TryDequeue(out var away))
            {
                throw away;
            }

            Opening?.Invoke();
            return new SmbOpenFile(this, this, 64, this, () => Dropped++, again ? Content.Length : null);
        }

        private NTStatus? Next() => !Trouble.TryDequeue(out var t) ? null : t is Exception ex ? throw ex : (NTStatus)t;

        public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
        {
            numberOfBytesWritten = 0;
            if (Next() is { } trouble)
            {
                return trouble;
            }

            Content.Position = offset;
            Content.Write(data);
            numberOfBytesWritten = data.Length;
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
        {
            data = [];
            if (Next() is { } trouble)
            {
                return trouble;
            }

            var all = Content.ToArray();
            data = all[(int)offset..(int)Math.Min(all.Length, offset + maxCount)];
            return data.Length == 0 ? NTStatus.STATUS_END_OF_FILE : NTStatus.STATUS_SUCCESS;
        }

        public void Dispose() => Closed++;

        public uint MaxReadSize => 64;
        public uint MaxWriteSize => 64;
        public NTStatus Disconnect() => NTStatus.STATUS_SUCCESS;
        public NTStatus CloseFile(object handle) => NTStatus.STATUS_SUCCESS;
        public NTStatus CreateFile(out object handle, out FileStatus fileStatus, string path, AccessMask desiredAccess, SMBLibrary.FileAttributes fileAttributes, ShareAccess shareAccess, CreateDisposition createDisposition, CreateOptions createOptions, SecurityContext securityContext) => throw new NotSupportedException();
        public NTStatus FlushFileBuffers(object handle) => throw new NotSupportedException();
        public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => throw new NotSupportedException();
        public NTStatus UnlockFile(object handle, long byteOffset, long length) => throw new NotSupportedException();
        public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass) => throw new NotSupportedException();
        public NTStatus GetFileInformation(out FileInformation result, object handle, FileInformationClass informationClass) => throw new NotSupportedException();
        public NTStatus SetFileInformation(object handle, FileInformation information) => throw new NotSupportedException();
        public NTStatus GetFileSystemInformation(out FileSystemInformation result, FileSystemInformationClass informationClass) => throw new NotSupportedException();
        public NTStatus SetFileSystemInformation(FileSystemInformation information) => throw new NotSupportedException();
        public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation) => throw new NotSupportedException();
        public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => throw new NotSupportedException();
        public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) => throw new NotSupportedException();
        public NTStatus Cancel(object ioRequest) => throw new NotSupportedException();
        public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength) => throw new NotSupportedException();
    }
}
