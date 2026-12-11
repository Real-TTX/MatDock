using System.Net.WebSockets;
using System.Text;

namespace MatDock.Core.Execution;

/// <summary>
/// The Docker API of an environment over a WebSocket, for a signed-in app (ThixDock, <c>GET /api/v1/device/environments/{id}/docker</c>): on the host
/// runs <c>docker system dial-stdio</c>, whose stdin and stdout carry the bytes of the engine's socket – as <c>ssh host docker system dial-stdio</c>
/// does for the docker program. Every binary message of the client goes to the command's stdin as it comes; its stdout goes back as binary messages as
/// it comes; no framing of our own. A Close of the client ends only the stdin (a half close: the engine still answers what it got); the end of the
/// stdout closes the socket – <see cref="WebSocketCloseStatus.NormalClosure"/>, or <see cref="WebSocketCloseStatus.InternalServerError"/> with the
/// reason when the command failed or the connection to the host broke. The client going away ends the command.
/// </summary>
public static class DockerTunnel
{
    /// <summary>A close reason may have 123 bytes; a little less leaves room.</summary>
    public const int MaxReasonBytes = 120;

    private const int BufferSize = 64 * 1024;
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <summary>The command of the tunnel; <paramref name="dockerHead"/> carries sudo and DOCKER_HOST of the environment (<c>VolumeCommands.DockerHead</c>).</summary>
    public static string Command(string dockerHead) => dockerHead + " system dial-stdio";

    /// <summary>
    /// Runs <paramref name="command"/> (not started yet) and pumps until its output ends or the client goes away (<paramref name="ct"/>, or the socket
    /// breaks). The command is disposed at the end, which ends it on the host.
    /// </summary>
    public static async Task RunAsync(WebSocket socket, IHostCommand command, CancellationToken ct)
    {
        using (command)
        {
            IAsyncResult started;
            Stream input;
            Stream output;
            try
            {
                command.BufferOutput = false;
                command.CommandTimeout = Timeout.InfiniteTimeSpan;
                started = command.BeginExecute();
                input = command.CreateInputStream();
                output = command.OutputStream;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await CloseAsync(socket, WebSocketCloseStatus.InternalServerError, ex.Message);
                return;
            }

            using var gone = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var feed = FeedAsync(socket, input, () => Abandon(gone, command), gone.Token);
            var failure = await SendAsync(output, socket, gone.Token);
            if (gone.IsCancellationRequested)
            {
                await feed; // the client is gone: nobody to tell
                return;
            }

            CloseQuietly(input); // nothing more goes in: the command ends
            var (status, reason) = failure is null ? Outcome(command, started) : (WebSocketCloseStatus.InternalServerError, failure);
            await CloseAsync(socket, status, reason);

            // the client answers the close, which ends the feed; one that does not is cut off
            if (await Task.WhenAny(feed, Task.Delay(CloseWait, CancellationToken.None)) != feed)
            {
                socket.Abort();
            }

            await feed;
        }
    }

    /// <summary>Ends a tunnel that could not start (the host did not answer): <see cref="WebSocketCloseStatus.InternalServerError"/> with the reason.</summary>
    public static Task FailAsync(WebSocket socket, string reason) => CloseAsync(socket, WebSocketCloseStatus.InternalServerError, reason);

    /// <summary>The first line of <paramref name="text"/>, at most <see cref="MaxReasonBytes"/> bytes of UTF-8 (a WebSocket close reason).</summary>
    public static string Reason(string? text)
    {
        var line = (text ?? string.Empty).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "The connection to Docker failed.";
        if (Encoding.UTF8.GetByteCount(line) <= MaxReasonBytes)
        {
            return line;
        }

        const string Ellipsis = "…";
        var cut = line;
        while (cut.Length > 0 && (Encoding.UTF8.GetByteCount(cut) + Encoding.UTF8.GetByteCount(Ellipsis) > MaxReasonBytes || char.IsHighSurrogate(cut[^1])))
        {
            cut = cut[..^1];
        }

        return cut + Ellipsis;
    }

    /// <summary>The client's bytes into the stdin. A Close ends the stdin; the socket breaking (the client is gone) ends everything.</summary>
    private static async Task FeedAsync(WebSocket socket, Stream input, Action gone, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        var writing = true;
        try
        {
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    CloseQuietly(input); // half close: the engine still answers what it got
                    return;
                }

                if (!writing || received.MessageType != WebSocketMessageType.Binary || received.Count == 0)
                {
                    continue;
                }

                try
                {
                    await input.WriteAsync(buffer.AsMemory(0, received.Count), ct);
                    await input.FlushAsync(ct);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // the command stopped reading (it ends): what it still writes ends the tunnel
                    writing = false;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            gone();
        }
    }

    /// <summary>The command's output to the client; null when it ended, else why the pump broke off.</summary>
    private static async Task<string?> SendAsync(Stream output, WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        try
        {
            int read;
            while ((read = await output.ReadAsync(buffer, ct)) > 0)
            {
                await socket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Binary, endOfMessage: true, ct);
            }

            return null;
        }
        catch (Exception ex)
        {
            // the connection to the host broke (any exception of the SSH library), or the socket; when the client is gone nobody reads the reason
            return ct.IsCancellationRequested ? null : ex.Message;
        }
    }

    /// <summary>How the command ended once its output did.</summary>
    private static (WebSocketCloseStatus Status, string? Reason) Outcome(IHostCommand command, IAsyncResult started)
    {
        try
        {
            command.EndExecute(started);
        }
        catch (Exception ex)
        {
            return (WebSocketCloseStatus.InternalServerError, ex.Message);
        }

        if (command.ExitStatus is null or 0)
        {
            return (WebSocketCloseStatus.NormalClosure, null);
        }

        return (WebSocketCloseStatus.InternalServerError,
            string.IsNullOrWhiteSpace(command.Error) ? $"docker system dial-stdio ended with exit code {command.ExitStatus}." : command.Error);
    }

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string? reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(CloseWait);
            await socket.CloseOutputAsync(status, status == WebSocketCloseStatus.NormalClosure ? null : Reason(reason), timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            socket.Abort();
        }
    }

    /// <summary>The client is gone: stop the pump and end the command (disposing it ends a read that waits on its output).</summary>
    private static void Abandon(CancellationTokenSource gone, IHostCommand command)
    {
        try
        {
            gone.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            command.Dispose();
        }
        catch (Exception)
        {
            // best effort: the session goes with the request anyway
        }
    }

    private static void CloseQuietly(Stream input)
    {
        try
        {
            input.Close();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // the command is gone already
        }
    }
}
