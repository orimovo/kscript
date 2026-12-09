using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace KScript.Http
{
    /// <summary>
    /// A socket's messages on a real WebSocket. Sends are queued and written one at a time by one loop, so a function
    /// sending (or a broadcast from another socket) never waits for a slow client, and a WebSocket never sees two sends
    /// at once. A client that falls <see cref="MaxQueued"/> messages behind is closed.
    /// </summary>
    internal sealed class WebSocketTransport : SocketTransport
    {
        /// <summary>How many messages may wait for a slow client before its socket is closed.</summary>
        internal static int MaxQueued = 4096;

        private readonly WebSocket socket;
        private readonly Channel<(string Text, int Code)> queue =
            Channel.CreateUnbounded<(string, int)>(new UnboundedChannelOptions { SingleReader = true });
        private int queued;
        private int closing;

        public WebSocketTransport(WebSocket socket)
        {
            this.socket = socket;
            Writing = WriteAsync();
        }

        /// <summary>The loop writing the queue: it ends once the socket is closed.</summary>
        public Task Writing { get; }

        /// <summary>How long a client has to answer the server's close before the connection is dropped.</summary>
        internal static TimeSpan CloseWait = TimeSpan.FromSeconds(2);

        private readonly CancellationTokenSource given = new CancellationTokenSource();

        /// <summary>
        /// Cancelled once the server's close has been sent and the client has had <see cref="CloseWait"/> to answer it,
        /// so a client that never answers can't keep the socket's close function from running.
        /// </summary>
        public CancellationToken GivenUp => given.Token;

        public override void Send(string text)
        {
            if (Volatile.Read(ref closing) != 0) return;
            if (Interlocked.Increment(ref queued) > MaxQueued)
            {
                Close(1008, "Too many messages waiting: the client isn't reading them.");
                return;
            }
            queue.Writer.TryWrite((text, 0));
        }

        public override void Close(int code, string reason)
        {
            if (Interlocked.Exchange(ref closing, 1) != 0) return;
            queue.Writer.TryWrite((reason, code));
            queue.Writer.TryComplete();
        }

        /// <summary>The client has gone: nothing more is written.</summary>
        public void Stop()
        {
            Interlocked.Exchange(ref closing, 1);
            queue.Writer.TryComplete();
        }

        private async Task WriteAsync()
        {
            byte[] buffer = new byte[4096];
            try
            {
                await foreach (var (text, code) in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (code != 0)
                    {
                        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                            await socket.CloseOutputAsync((WebSocketCloseStatus)code, text, CancellationToken.None).ConfigureAwait(false);
                        given.CancelAfter(CloseWait);
                        return;
                    }
                    Interlocked.Decrement(ref queued);
                    if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
                    int length = Encoding.UTF8.GetMaxByteCount(text.Length);
                    if (length > buffer.Length) buffer = new byte[Math.Max(length, buffer.Length * 2)];
                    int bytes = Encoding.UTF8.GetBytes(text, buffer);
                    await socket.SendAsync(buffer.AsMemory(0, bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
            {
                // The client went away while a message was being written: the receive loop ends the socket.
            }
        }
    }

    /// <summary>A test's socket: what the server sends goes straight into the <see cref="SocketClient"/>'s received list.</summary>
    internal sealed class TestTransport : SocketTransport
    {
        private readonly SocketClient client;

        public TestTransport(SocketClient client) => this.client = client;

        public override void Send(string text) => client.Receive(text);

        public override void Close(int code, string reason) => client.ClosedByServer(code, reason);
    }
}
