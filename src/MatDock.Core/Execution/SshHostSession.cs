using System.Runtime.CompilerServices;
using Renci.SshNet;

namespace MatDock.Core.Execution;

/// <summary>SSH-backed <see cref="IHostSession"/>: a thin wrapper over an SSH.NET <see cref="SshClient"/>, a connection of its own.</summary>
/// <param name="client">The connection; it is closed with the session.</param>
/// <param name="transfer">For large data (<see cref="IHostSessionFactory.CreateForTransfer"/>): the host waits when the reader is slower.</param>
internal sealed class SshHostSession(SshClient client, bool transfer = false) : IHostSession
{
    public Task ConnectAsync(CancellationToken ct) => client.ConnectAsync(ct);

    public IHostCommand CreateCommand(string command) => new SshHostCommand(client.CreateCommand(command), transfer);

    public void Dispose() => client.Dispose();
}

internal sealed class SshHostCommand(SshCommand cmd, bool transfer = false) : IHostCommand
{
    private TransferPipe? _pipe;

    public TimeSpan CommandTimeout { get => cmd.CommandTimeout; set => cmd.CommandTimeout = value; }

    public int? ExitStatus => cmd.ExitStatus;

    public string Error => cmd.Error ?? string.Empty;

    public string Result => cmd.Result ?? string.Empty;

    public Stream OutputStream => cmd.OutputStream;

    // SSH.NET buffers channel data via the session message pump, so Result works regardless. False on a transfer connection: a pipe with a limit.
    public bool BufferOutput { get; set; } = true;

    public string Execute() => cmd.Execute() ?? string.Empty;

    public Task ExecuteAsync(CancellationToken ct) => cmd.ExecuteAsync(ct);

    public IAsyncResult BeginExecute()
    {
        // Only on a connection of its own: a full pipe holds its receiving thread, and with it every other command there.
        if (transfer && !BufferOutput && _pipe is null)
        {
            _pipe = new TransferPipe();
            SetOutputStream(cmd, _pipe);
        }

        return cmd.BeginExecute();
    }

    public Stream CreateInputStream() => cmd.CreateInputStream();

    public void EndExecute(IAsyncResult asyncResult)
    {
        // What was not read until here never is: the command must not wait for it.
        _pipe?.Abandon();
        cmd.EndExecute(asyncResult);
    }

    public void Dispose()
    {
        // Before the command: closing its channel waits for the thread that a full pipe holds.
        _pipe?.Abandon();
        cmd.Dispose();
    }

    /// <summary>SSH.NET writes into <see cref="SshCommand.OutputStream"/> as the data arrives, but lets nobody choose the stream (a test watches that this fits).</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_OutputStream")]
    private static extern void SetOutputStream(SshCommand command, Stream value);
}
