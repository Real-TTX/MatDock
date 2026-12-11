using System.Buffers;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;
using MatDock.Core.Execution;
using MatDock.Core.Volumes;
using Xunit;

namespace MatDock.Tests;

/// <summary>
/// The pump of the Docker API tunnel (<see cref="DockerTunnel"/>) between a WebSocket and the command on the host, with both ends in memory: a pair of
/// WebSockets over pipes and a command that answers like an engine behind <c>docker system dial-stdio</c>.
/// </summary>
public class DockerTunnelTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public void The_command_carries_sudo_and_the_docker_host_of_the_environment()
    {
        Assert.Equal("docker system dial-stdio", DockerTunnel.Command(VolumeCommands.DockerHead(false, null)));
        Assert.Equal("sudo -n DOCKER_HOST=unix:///run/user/1000/docker.sock docker system dial-stdio",
            DockerTunnel.Command(VolumeCommands.DockerHead(true, "unix:///run/user/1000/docker.sock")));
    }

    [Fact]
    public async Task Bytes_go_both_ways_and_a_half_close_still_gets_the_rest_of_the_answer()
    {
        var (client, server) = Sockets();
        var engine = new EchoCommand();
        var tunnel = DockerTunnel.RunAsync(server, engine, CancellationToken.None);

        await SendAsync(client, "GET /_ping");
        Assert.Equal("echo:GET /_ping", await ReceiveTextAsync(client));

        // the client says it sends no more (ClientWebSocket.CloseOutputAsync): the engine gets the end of its input and still answers
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        Assert.Equal("bye", await ReceiveTextAsync(client));

        var end = await ReceiveAsync(client);
        Assert.Equal(WebSocketMessageType.Close, end.Type);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, client.CloseStatus);
        await tunnel.WaitAsync(Wait);
        Assert.True(engine.InputEnded);
        Assert.True(engine.Disposed);
    }

    [Fact]
    public async Task Large_answers_come_through_whole()
    {
        var (client, server) = Sockets();
        var engine = new EchoCommand();
        var tunnel = DockerTunnel.RunAsync(server, engine, CancellationToken.None);

        var big = new string('x', 300_000);
        var sending = SendAsync(client, big); // read while it sends: the pipes push back
        var received = new StringBuilder();
        while (received.Length < big.Length + "echo:".Length)
        {
            received.Append(await ReceiveTextAsync(client));
        }

        await sending;
        Assert.Equal("echo:" + big, received.ToString());
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        Assert.Equal("bye", await ReceiveTextAsync(client));
        await tunnel.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_command_that_fails_closes_with_InternalServerError_and_its_reason()
    {
        var (client, server) = Sockets();
        var engine = new EchoCommand
        {
            FailWith = "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?\nmore lines",
        };
        var tunnel = DockerTunnel.RunAsync(server, engine, CancellationToken.None);

        var end = await ReceiveAsync(client);
        Assert.Equal(WebSocketMessageType.Close, end.Type);
        Assert.Equal(WebSocketCloseStatus.InternalServerError, client.CloseStatus);
        Assert.StartsWith("Cannot connect to the Docker daemon", client.CloseStatusDescription);
        Assert.True(Encoding.UTF8.GetByteCount(client.CloseStatusDescription!) <= DockerTunnel.MaxReasonBytes);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await tunnel.WaitAsync(Wait);
        Assert.True(engine.Disposed);
    }

    [Fact]
    public async Task A_command_that_cannot_start_closes_with_InternalServerError()
    {
        var (client, server) = Sockets();
        var tunnel = DockerTunnel.RunAsync(server, new EchoCommand { CannotStart = true }, CancellationToken.None);

        await ReceiveAsync(client);
        Assert.Equal(WebSocketCloseStatus.InternalServerError, client.CloseStatus);
        Assert.Equal("ssh: the channel could not be opened", client.CloseStatusDescription);
        await tunnel.WaitAsync(Wait);
    }

    [Fact]
    public async Task The_client_going_away_ends_the_command()
    {
        var (client, server) = Sockets();
        var engine = new EchoCommand { Streams = true }; // like docker events: it never ends by itself
        var tunnel = DockerTunnel.RunAsync(server, engine, CancellationToken.None);

        await SendAsync(client, "GET /events");
        Assert.Equal("echo:GET /events", await ReceiveTextAsync(client));
        client.Abort(); // the connection drops, no close handshake

        await tunnel.WaitAsync(Wait);
        Assert.True(engine.Disposed);
    }

    [Fact]
    public async Task The_request_ending_ends_the_command()
    {
        var (client, server) = Sockets();
        var engine = new EchoCommand { Streams = true };
        using var aborted = new CancellationTokenSource();
        var tunnel = DockerTunnel.RunAsync(server, engine, aborted.Token);

        await SendAsync(client, "GET /events");
        Assert.Equal("echo:GET /events", await ReceiveTextAsync(client));
        aborted.Cancel();

        await tunnel.WaitAsync(Wait);
        Assert.True(engine.Disposed);
    }

    [Theory]
    [InlineData(null, "The connection to Docker failed.")]
    [InlineData("\n  first line  \nsecond", "first line")]
    public void A_reason_is_the_first_line(string? text, string expected) => Assert.Equal(expected, DockerTunnel.Reason(text));

    [Fact]
    public void A_long_reason_is_cut_on_a_character_within_120_bytes()
    {
        var reason = DockerTunnel.Reason(new string('ä', 200));
        Assert.True(Encoding.UTF8.GetByteCount(reason) <= DockerTunnel.MaxReasonBytes);
        Assert.EndsWith("…", reason);
        Assert.DoesNotContain('�', Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(reason)));

        var emoji = DockerTunnel.Reason(string.Concat(Enumerable.Repeat("😀", 60)));
        Assert.True(Encoding.UTF8.GetByteCount(emoji) <= DockerTunnel.MaxReasonBytes);
        Assert.False(char.IsHighSurrogate(emoji[^2]));
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A connected pair of WebSockets over two pipes: the client (an app) and the server (MatDock).</summary>
    private static (WebSocket Client, WebSocket Server) Sockets()
    {
        var up = new Pipe();
        var down = new Pipe();
        var client = WebSocket.CreateFromStream(new Duplex(down.Reader.AsStream(), up.Writer.AsStream()),
            new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero });
        var server = WebSocket.CreateFromStream(new Duplex(up.Reader.AsStream(), down.Writer.AsStream()),
            new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
        return (client, server);
    }

    private static Task SendAsync(WebSocket socket, string text)
        => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var (type, data) = await ReceiveAsync(socket);
        Assert.Equal(WebSocketMessageType.Binary, type);
        return Encoding.UTF8.GetString(data);
    }

    /// <summary>One message (a binary one may come in frames of the pump's buffer size).</summary>
    private static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var buffer = new byte[16 * 1024];
        using var data = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
            data.Write(buffer, 0, result.Count);
            if (result.EndOfMessage || result.MessageType == WebSocketMessageType.Close)
            {
                return (result.MessageType, data.ToArray());
            }
        }
    }

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                read.Dispose();
                write.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// What <c>docker system dial-stdio</c> does with an engine behind it, in memory: the input comes back after <c>echo:</c>, and the end of the input is
    /// answered with <c>bye</c> and the end of the output (unless it <see cref="Streams"/>, as an engine with events open does).
    /// </summary>
    private sealed class EchoCommand : IHostCommand
    {
        private readonly Pipe _stdin = new();
        private readonly Pipe _stdout = new();
        private Task? _engine;

        public string? FailWith { get; init; }
        public bool CannotStart { get; init; }
        public bool Streams { get; init; }
        public bool InputEnded { get; private set; }
        public bool Disposed { get; private set; }

        public TimeSpan CommandTimeout { get; set; }
        public int? ExitStatus { get; private set; }
        public string Error { get; private set; } = string.Empty;
        public string Result => string.Empty;
        public Stream OutputStream { get; private set; } = Stream.Null;
        public bool BufferOutput { get; set; } = true;

        public string Execute() => throw new NotSupportedException();
        public Task ExecuteAsync(CancellationToken ct) => throw new NotSupportedException();

        public IAsyncResult BeginExecute()
        {
            if (CannotStart)
            {
                throw new InvalidOperationException("ssh: the channel could not be opened");
            }

            Assert.False(BufferOutput); // a tunnel pipes its output live
            OutputStream = _stdout.Reader.AsStream();
            _engine = FailWith is not null ? FailAsync() : EchoAsync();
            return _engine;
        }

        public Stream CreateInputStream() => _stdin.Writer.AsStream();

        public void EndExecute(IAsyncResult asyncResult) => _engine!.Wait(Wait);

        public void Dispose()
        {
            Disposed = true;
            _stdin.Reader.Complete();
            _stdout.Writer.Complete();
        }

        private async Task FailAsync()
        {
            Error = FailWith!;
            ExitStatus = 1;
            await _stdout.Writer.CompleteAsync();
        }

        private async Task EchoAsync()
        {
            try
            {
                var first = true;
                while (true)
                {
                    var read = await _stdin.Reader.ReadAsync();
                    if (!read.Buffer.IsEmpty)
                    {
                        // one write per piece, so a short answer reaches the client as one message
                        var answer = (first ? "echo:"u8.ToArray() : []).Concat(read.Buffer.ToArray()).ToArray();
                        first = false;
                        await _stdout.Writer.WriteAsync(answer);
                    }

                    _stdin.Reader.AdvanceTo(read.Buffer.End);
                    if (read.IsCompleted)
                    {
                        break;
                    }
                }

                InputEnded = true;
                if (Streams)
                {
                    return;
                }

                await _stdout.Writer.WriteAsync(Encoding.UTF8.GetBytes("bye"));
                ExitStatus = 0;
                await _stdout.Writer.CompleteAsync();
            }
            catch (InvalidOperationException)
            {
                // disposed while it ran
            }
        }
    }
}
