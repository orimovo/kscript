using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace KScript.Pages
{
    /// <summary>
    /// kscript serve's own HTTP/1.1 server, in place of Kestrel (Kyle chose a lean server over trimming around Kestrel,
    /// which alone was only level with a Node.js cluster). It reads requests straight off the socket into one set of
    /// features per connection, used again for each request on it, and writes each response in one send: the
    /// ASP.NET request pipeline above it is unchanged, so pages, routes, forms, uploads, files and live streams work
    /// as they did. HTTP/1.1 only. With serve.https a second set of listeners answers over TLS: each of those
    /// connections reads and writes through an <see cref="SslStream"/>, while plain connections keep calling the
    /// socket directly.
    /// </summary>
    internal sealed class LeanServer : IServer
    {
        /// <summary>The most bytes a request line and its headers may take (Kestrel's limit too).</summary>
        internal const int MaxHeaderBytes = 32 * 1024;

        /// <summary>How long a connection may take to send a request's headers once it has started one.</summary>
        internal static TimeSpan HeadersTimeout = TimeSpan.FromSeconds(30);

        /// <summary>How long a kept-alive connection may wait for its next request.</summary>
        internal static TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(130);

        /// <summary>The most bytes of a body nobody read that are read and dropped so the connection can be used again.</summary>
        private const long MaxDrainBytes = 1024 * 1024;

        private readonly List<(IPEndPoint endpoint, bool tls)> endpoints;
        private readonly HttpsCertificates certificates;
        private readonly List<Socket> listeners = new List<Socket>();
        private readonly ConcurrentDictionary<long, Connection> connections = new ConcurrentDictionary<long, Connection>();
        private readonly ServerAddressesFeature addresses = new ServerAddressesFeature();
        private Timer clock;
        private long nextId;
        private volatile bool stopping;

        // The event loops connections are shared out to (null where there are none: they're Linux only), and the next
        // one a connection goes to.
        private LeanLoop[] loops;
        private int nextLoop;

        /// <summary>
        /// Until when (Environment.TickCount64) requests are answered on the thread pool rather than on the loops. A
        /// request that waits (on a database server or another site) would hold up every other connection on its loop,
        /// so for a second after one has (see <see cref="KScript.Runtime.ServeLoad"/>), or after a loop has been held
        /// by one request for longer than <see cref="HeldTooLong"/> (a wait nothing said was one), each request moves
        /// to the pool first.
        /// </summary>
        internal long PoolUntil;

        // A suspended application already resumes on the pool. While that is common,
        // use .NET's async sockets for new connections to avoid a second scheduler.
        // Existing connections stay with their original loop for their whole lifetime.
        private long lastSuspension;
        private void Suspended()
        {
            long now = Environment.TickCount64;
            if (Volatile.Read(ref lastSuspension) != now) Volatile.Write(ref lastSuspension, now);
        }

        /// <summary>How long one request may keep a loop before requests move to the pool, in milliseconds.</summary>
        private const long HeldTooLong = 20;

        private Thread loopWatch;

        /// <summary>Whether a request read on a loop should be answered on the thread pool instead.</summary>
        internal bool AnswerOnPool()
        {
            long now = Environment.TickCount64;
            return now < Volatile.Read(ref PoolUntil) || now - KScript.Runtime.ServeLoad.LastWait < 1000;
        }

        private void WatchLoops()
        {
            long now = Environment.TickCount64;
            foreach (LeanLoop loop in loops)
            {
                long since = Volatile.Read(ref loop.BusySince);
                if (since == 0 || now - since <= HeldTooLong) continue;
                Volatile.Write(ref PoolUntil, now + 1000);
                // Its other connections are read and written by a helper until the request lets the loop go.
                loop.Help();
            }
        }


        /// <summary>
        /// The server for <paramref name="host"/> ("localhost", "*" or an address) and <paramref name="port"/>, and
        /// HTTPS on <paramref name="https"/>'s port too when it is given.
        /// </summary>
        public LeanServer(string host, int port, ServeHttps https = null)
        {
            endpoints = new List<(IPEndPoint, bool)>();
            void Add(int at, bool tls)
            {
                if (host == "localhost")
                {
                    endpoints.Add((new IPEndPoint(IPAddress.Loopback, at), tls));
                    endpoints.Add((new IPEndPoint(IPAddress.IPv6Loopback, at), tls));
                }
                else endpoints.Add((new IPEndPoint(IPAddress.Parse(host == "*" ? "0.0.0.0" : host), at), tls));
            }
            Add(port, false);
            if (https != null) Add(https.Port, true);
            certificates = https?.Certificates;
            Features.Set<IServerAddressesFeature>(addresses);
        }

        /// <summary>How long accepting waits after an error (out of file handles, say) before it tries again.</summary>
        internal static TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(50);

        /// <summary>How long a response may wait for the client to take any of it before the connection is closed.</summary>
        internal TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

        /// <summary>How long a client may take over the TLS handshake.</summary>
        internal static TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

        public IFeatureCollection Features { get; } = new FeatureCollection();

        /// <summary>
        /// Answers <paramref name="request"/> as the bytes one client sent on one plain connection before closing its
        /// side, with no socket, and returns what the server sent back. Each read takes at most
        /// <paramref name="readSize"/> bytes (0 for as many as fit), so a head or a chunk can arrive in pieces. For
        /// KScript.Fuzz and the tests: an exception the connection would have swallowed (closing the connection) is
        /// thrown instead, so a fuzzer sees it.
        /// </summary>
        internal static async Task<byte[]> AnswerInMemoryAsync<TContext>(IHttpApplication<TContext> application, ReadOnlyMemory<byte> request, int readSize = 0)
            where TContext : notnull
        {
            var server = new LeanServer("127.0.0.1", 0);
            var client = new MemoryClient(request, readSize);
            var connection = new Connection<TContext>(server, null, 1, application, null, client);
            await connection.RunAsync().ConfigureAwait(false);
            if (client.Failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(client.Failure);
            return client.Sent.WrittenSpan.ToArray();
        }

        /// <summary>The client of a connection answered in memory (<see cref="AnswerInMemoryAsync"/>): what it sends, and what it was sent.</summary>
        private sealed class MemoryClient(ReadOnlyMemory<byte> request, int readSize)
        {
            private ReadOnlyMemory<byte> left = request;
            public readonly ArrayBufferWriter<byte> Sent = new ArrayBufferWriter<byte>();
            public Exception Failure;

            public int Receive(Span<byte> into)
            {
                int count = Math.Min(left.Length, readSize > 0 ? Math.Min(readSize, into.Length) : into.Length);
                left.Span[..count].CopyTo(into);
                left = left[count..];
                return count;
            }

            public int Send(ReadOnlySpan<byte> bytes)
            {
                Sent.Write(bytes);
                return bytes.Length;
            }
        }

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
        {
            bool[] ipv4Bound = new bool[2];
            foreach ((IPEndPoint endpoint, bool tls) in endpoints)
            {
                Socket socket = null;
                try
                {
                    socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    if (endpoint.AddressFamily == AddressFamily.InterNetworkV6) socket.DualMode = false;
                    socket.Bind(endpoint);
                    socket.Listen(512);
                }
                catch (SocketException) when (endpoint.AddressFamily == AddressFamily.InterNetworkV6 && ipv4Bound[tls ? 1 : 0])
                {
                    // localhost on a machine without IPv6: 127.0.0.1 alone, as Kestrel does.
                    socket?.Dispose();
                    continue;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    socket?.Dispose();
                    foreach (Socket other in listeners) other.Dispose();
                    throw new IOException($"Failed to bind to address {(tls ? "https" : "http")}://{endpoint}: address already in use.", ex);
                }
                if (endpoint.AddressFamily == AddressFamily.InterNetwork) ipv4Bound[tls ? 1 : 0] = true;
                listeners.Add(socket);
                addresses.Addresses.Add($"{(tls ? "https" : "http")}://{endpoint}");
                _ = AcceptAsync(socket, application, tls);
            }
            clock = new Timer(_ => Tick(), null, 1000, 1000);
            loops = LeanLoop.Start();
            if (loops != null)
            {
                // A thread of its own that sleeps between looks: a thread-pool timer this often wakes pool threads
                // that then spin, looking for more work, 50 times a second.
                loopWatch = new Thread(() =>
                {
                    while (!stopping)
                    {
                        Thread.Sleep((int)HeldTooLong);
                        WatchLoops();
                    }
                }) { IsBackground = true, Name = "kscript serve loop watch" };
                loopWatch.Start();
            }
            return Task.CompletedTask;
        }

        private async Task AcceptAsync<TContext>(Socket listener, IHttpApplication<TContext> application, bool tls) where TContext : notnull
        {
            while (!stopping)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) when (stopping) { return; }
                catch (SocketException)
                {
                    // Out of file handles, say: trying again at once would spin, so wait a moment first.
                    await Task.Delay(AcceptRetryDelay).ConfigureAwait(false);
                    continue;
                }
                // Past MaxConnections open at once, a new one is closed straight away rather than queued: each holds
                // buffers and a file handle, and a flood of idle ones shouldn't take what the server needs to answer.
                if (Volatile.Read(ref open) >= MaxConnections)
                {
                    socket.Dispose();
                    continue;
                }
                socket.NoDelay = true;
                var connection = new Connection<TContext>(this, socket, Interlocked.Increment(ref nextId), application, tls ? certificates : null);
                // A TLS connection reads through SslStream, on .NET's own async sockets: only plain ones join a loop.
                if (loops != null && !tls && !AnswerOnPool() && Environment.TickCount64 - Volatile.Read(ref lastSuspension) >= 1000)
                {
                    try { connection.Waiter = loops[(int)((uint)Interlocked.Increment(ref nextLoop) % (uint)loops.Length)].Join(socket); }
                    catch (Exception) { socket.Dispose(); continue; }
                }
                Interlocked.Increment(ref open);
                connections[connection.Id] = connection;
                // On the thread pool: the first request may already be here, and answering it on this thread would
                // keep every new connection waiting behind it.
                ThreadPool.UnsafeQueueUserWorkItem(static c => _ = c.RunAsync(), connection, preferLocal: false);
            }
        }

        internal void Closed(Connection connection)
        {
            if (connections.TryRemove(connection.Id, out _)) Interlocked.Decrement(ref open);
        }

        // How many connections are open (counted here: ConcurrentDictionary.Count takes every lock).
        private int open;

        /// <summary>The most connections open at once; past it, new ones are closed as they come.</summary>
        internal int MaxConnections = 10_000;

        /// <summary>Once a second: the Date header's text, and connections that have waited too long are closed.</summary>
        private void Tick()
        {
            Dates.Refresh();
            long now = Environment.TickCount64;
            foreach (Connection connection in connections.Values)
            {
                long deadline = Volatile.Read(ref connection.Deadline);
                if (deadline != 0 && now > deadline) connection.Abort();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            stopping = true;
            foreach (Socket listener in listeners) listener.Dispose();
            // Idle connections close now; one answering a request closes once its response is sent.
            foreach (Connection connection in connections.Values) connection.Stop();
            while (!connections.IsEmpty && !cancellationToken.IsCancellationRequested)
            {
                try { await Task.Delay(20, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            foreach (Connection connection in connections.Values) connection.Abort();
            clock?.Dispose();
            StopLoops();
        }

        private void StopLoops()
        {
            if (loops == null) return;
            foreach (LeanLoop loop in loops) loop.Stop();
        }

        public void Dispose()
        {
            stopping = true;
            foreach (Socket listener in listeners) listener.Dispose();
            foreach (Connection connection in connections.Values) connection.Abort();
            clock?.Dispose();
            StopLoops();
        }

        /// <summary>The Date header, as bytes, made once a second rather than for every response.</summary>
        internal static class Dates
        {
            private static byte[] line = Make();

            public static byte[] Line => Volatile.Read(ref line);

            public static void Refresh() => Volatile.Write(ref line, Make());

            private static byte[] Make() => Encoding.ASCII.GetBytes("Date: " + DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture) + "\r\n");
        }

        /// <summary>The non-generic part of a connection the server keeps track of.</summary>
        internal abstract class Connection
        {
            public long Id;

            /// <summary>When the connection is closed for waiting too long (Environment.TickCount64), or 0 for never.</summary>
            public long Deadline;

            public abstract void Abort();

            public abstract void Stop();
        }

        /// <summary>
        /// One client connection: its requests one after another, each answered through the same feature objects (this
        /// one), as Kestrel does, so a request costs no new features.
        /// </summary>
        private sealed class Connection<TContext> : Connection, IFeatureCollection, IHostContextContainer<TContext>,
            IHttpRequestFeature, IHttpResponseFeature, IHttpResponseBodyFeature, IHttpConnectionFeature,
            IHttpRequestLifetimeFeature, IHttpRequestBodyDetectionFeature, IHttpMaxRequestBodySizeFeature, IHttpBodyControlFeature,
            IHttpUpgradeFeature
            where TContext : notnull
        {
            private readonly LeanServer server;
            private readonly Socket socket;

            /// <summary>The connection's place on an event loop, or null when it uses .NET's sockets alone.</summary>
            internal LeanLoop.Waiter Waiter;
            private readonly IHttpApplication<TContext> application;

            // The client when the connection is answered in memory (AnswerInMemoryAsync), with no socket; otherwise null.
            private readonly MemoryClient memory;

            // HTTPS: the certificate to answer with, then the TLS stream every read and write goes through. Null on a
            // plain connection, which calls the socket directly (the fast path).
            private readonly HttpsCertificates certificates;
            private SslStream tls;

            // Bytes read from the socket: [consumed, filled) is not yet used.
            private byte[] input = ArrayPool<byte>.Shared.Rent(8192);
            private int consumed, filled;

            // Response bytes waiting to be sent (the head, and the body unless it is large).
            private byte[] output = ArrayPool<byte>.Shared.Rent(8192);
            private int pending;

            // A buffered response body.
            private byte[] body = ArrayPool<byte>.Shared.Rent(4096);
            private int bodyLength;

            private readonly LeanHeaders requestHeaders = new LeanHeaders();
            private readonly LeanHeaders responseHeaders = new LeanHeaders();
            private readonly ResponseWriter writer;
            private readonly ResponseStream responseStream;
            private readonly RequestBody requestBody;
            // Features set on the collection (the host's, middleware's), dropped after each request. A request has a
            // handful, so they are looked through rather than hashed.
            private Type[] extraTypes = new Type[8];
            private object[] extraValues = new object[8];
            private int extras;

            // Whether a feature this connection is itself has been replaced, so a set one has to be looked for first.
            private bool ownReplaced;
            private int revision;

            private CancellationTokenSource aborted;
            private volatile bool closed, stopRequested;
            // A request was refused before it was read to its end, so closing reads what is left first (LingerAsync).
            private bool refused;
            private bool keepAlive;

            // A GET that asked to switch protocols (Connection: Upgrade with an Upgrade header, such as a WebSocket), and
            // whether it was switched: the connection then belongs to the new protocol until it closes.
            private bool upgradable, upgradeWord, upgradeHeader;
            private volatile bool upgraded;

            // The request being answered.
            private bool http10, expectContinue, sentContinue, isHead;
            private long? contentLength;
            private bool chunkedRequest;
            private long bodyRead;
            private long chunkLeft;
            private bool chunkCrlf, chunksDone, bodyDone;
            private long? maxBodySize;
            private bool maxBodySizeFixed;

            // The response being written.
            private bool started, chunkedResponse, buffering, completed;
            private long bodySent;
            private Stack<KeyValuePair<Func<object, Task>, object>> onStarting, onCompleted;

            // A read started while a request with no body is answered: it notices the client leaving, and is the read
            // for the next request.
            private ValueTask<int>? watch;
            private SocketWatch socketWatch;

            public Connection(LeanServer server, Socket socket, long id, IHttpApplication<TContext> application, HttpsCertificates certificates,
                MemoryClient memory = null)
            {
                this.memory = memory;
                this.server = server;
                this.socket = socket;
                this.application = application;
                this.certificates = certificates;
                if (certificates != null) scheme = "https";
                Id = id;
                writer = new ResponseWriter(this);
                responseStream = new ResponseStream(this);
                requestBody = new RequestBody(this);
                RemoteIpAddress = (socket?.RemoteEndPoint as IPEndPoint)?.Address;
                RemotePort = (socket?.RemoteEndPoint as IPEndPoint)?.Port ?? 0;
                LocalIpAddress = (socket?.LocalEndPoint as IPEndPoint)?.Address;
                LocalPort = (socket?.LocalEndPoint as IPEndPoint)?.Port ?? 0;
            }

            public TContext HostContext { get; set; }

            public override void Abort()
            {
                if (closed) return;
                closed = true;
                try { aborted?.Cancel(); } catch (ObjectDisposedException) { }
                // Off the loop before the socket closes, so its number is never armed again once another socket has it.
                Waiter?.Close();
                try { socket?.Dispose(); } catch { }
                try { tls?.Dispose(); } catch { }
            }

            /// <summary>
            /// Closes the connection gracefully: the client is told nothing more is coming, and the socket is closed once
            /// a read still waiting on it has ended (closing under a pending read would reset the connection, and the
            /// client could lose the last response).
            /// </summary>
            private async Task CloseAsync()
            {
                if (closed) return;
                if (tls != null)
                {
                    // TLS says goodbye first (close_notify), so the client knows the last response was whole.
                    try { await tls.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                }
                try { socket?.Shutdown(SocketShutdown.Send); } catch { }
                if (watch != null)
                {
                    // Shutdown can time out before the read completes. Keep the same
                    // task for the final drain so the pooled read is consumed once.
                    Task<int> pendingRead = watch.Value.AsTask();
                    watch = new ValueTask<int>(pendingRead);
                    await Task.WhenAny(pendingRead, Task.Delay(2000)).ConfigureAwait(false);
                }
                else if (refused && !stopRequested)
                {
                    await LingerAsync().ConfigureAwait(false);
                }
                Abort();
            }

            /// <summary>
            /// After a refused request the client may still be sending it (headers past the limit, a body too large):
            /// closing with its bytes unread would reset the connection, and the client could lose the answer before
            /// reading it (Windows always does). So what still comes is read and dropped, until the client closes its
            /// side, for at most a second and <see cref="MaxDrainBytes"/>.
            /// </summary>
            private async Task LingerAsync()
            {
                // Its own buffer: a read still waiting when time is up ends only once the socket closes, after the
                // connection's buffers have gone back to the pool.
                byte[] scratch = new byte[4096];
                long until = Environment.TickCount64 + 1000;
                long dropped = 0;
                try
                {
                    while (dropped < MaxDrainBytes)
                    {
                        long left = until - Environment.TickCount64;
                        if (left <= 0) return;
                        Task<int> read = SocketReceiveAsync(scratch, default).AsTask();
                        if (await Task.WhenAny(read, Task.Delay((int)left)).ConfigureAwait(false) != read) return;
                        int count = await read.ConfigureAwait(false);
                        if (count <= 0) return;
                        dropped += count;
                    }
                }
                catch
                {
                    // The client has gone: nothing left to protect.
                }
            }

            public override void Stop()
            {
                stopRequested = true;
                // Between requests nothing is lost by closing now, and a switched connection (a WebSocket) has no end of its own.
                if (Volatile.Read(ref Deadline) != 0 || upgraded) Abort();
            }

            public async Task RunAsync()
            {
                try
                {
                    if (certificates == null || await HandshakeAsync().ConfigureAwait(false))
                        await LoopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A connection that failed is closed; the request that was being answered has had its answer. In
                    // memory there is no client to fail, so the exception is a fault the caller should see.
                    if (memory != null) memory.Failure = ex;
                }
                finally
                {
                    await CloseAsync().ConfigureAwait(false);
                    server.Closed(this);
                    if (watch != null) { try { await watch.Value.ConfigureAwait(false); } catch { } }
                    ArrayPool<byte>.Shared.Return(input);
                    socketWatch?.Dispose();
                    ArrayPool<byte>.Shared.Return(output);
                    ArrayPool<byte>.Shared.Return(body);
                    aborted?.Dispose();
                }
            }

            /// <summary>The TLS handshake, with the certificate in use now; false when the client gave up or failed it.</summary>
            private async Task<bool> HandshakeAsync()
            {
                Volatile.Write(ref Deadline, Environment.TickCount64 + (long)HandshakeTimeout.TotalMilliseconds);
                tls = new SslStream(new NetworkStream(socket, ownsSocket: false), leaveInnerStreamOpen: false);
                try
                {
                    await tls.AuthenticateAsServerAsync(certificates.Options).ConfigureAwait(false);
                    return !closed;
                }
                catch (Exception)
                {
                    // A client that doesn't trust the certificate, speaks plain HTTP to the HTTPS port, or went away.
                    return false;
                }
                finally
                {
                    Volatile.Write(ref Deadline, 0);
                }
            }

            /// <summary>Reads from the connection: the socket itself, or through TLS.</summary>
            private ValueTask<int> Read(Memory<byte> into, CancellationToken cancel = default) =>
                tls == null ? SocketReceiveAsync(into, cancel) : tls.ReadAsync(into, cancel);

            private async Task LoopAsync()
            {
                while (!closed)
                {
                    // Wait for a whole request head.
                    int end;
                    Volatile.Write(ref Deadline, Environment.TickCount64 + (long)KeepAliveTimeout.TotalMilliseconds);
                    while ((end = HeadEnd()) < 0)
                    {
                        if (pending > 0) await SendPendingAsync().ConfigureAwait(false);
                        if (filled - consumed >= MaxHeaderBytes)
                        {
                            await RejectAsync(431).ConfigureAwait(false);
                            return;
                        }
                        if (stopRequested && filled == consumed) return;
                        int read = await ReceiveAsync().ConfigureAwait(false);
                        if (read == 0) return;
                        if (filled - consumed > 0)
                            Volatile.Write(ref Deadline, Math.Min(Volatile.Read(ref Deadline), Environment.TickCount64 + (long)HeadersTimeout.TotalMilliseconds));
                    }
                    Volatile.Write(ref Deadline, 0);
                    int status = BeginRequest(end);
                    if (status != 0)
                    {
                        await RejectAsync(status).ConfigureAwait(false);
                        return;
                    }

                    await AnswerOnAsync().ConfigureAwait(false);
                    if (!keepAlive || stopRequested || closed)
                    {
                        await SendPendingAsync().ConfigureAwait(false);
                        return;
                    }
                    if (HasBody && !await DrainAsync().ConfigureAwait(false))
                    {
                        await SendPendingAsync().ConfigureAwait(false);
                        return;
                    }
                    if (watch != null)
                    {
                        // Whatever the read brought is the start of the next request.
                        ValueTask<int> read = watch.Value;
                        await SendPendingAsync().ConfigureAwait(false);
                        if (!read.IsCompleted)
                        {
                            // Idle until the next request: the keep-alive timeout runs, and stopping closes it now.
                            Volatile.Write(ref Deadline, Environment.TickCount64 + (long)KeepAliveTimeout.TotalMilliseconds);
                            if (stopRequested) return;
                        }
                        // Keep the read attached through send failures and early shutdown.
                        watch = null;
                        if (await read.ConfigureAwait(false) == 0) return;
                    }
                    // Pipelined requests already here are answered before anything is sent: one send for them all.
                    else if (HeadEnd() < 0 || pending > 64 * 1024)
                    {
                        await SendPendingAsync().ConfigureAwait(false);
                    }
                }
            }

            private int BeginRequest(int end)
            {
                // A complete head is held to the same limit as one still arriving.
                if (end - consumed >= MaxHeaderBytes) return 431;
                int status = ParseHead(input.AsSpan(consumed, end - consumed));
                consumed = end + 4;
                if (status != 0) return status;

                // With nothing after this request, a read waits for the next one, and notices the client leaving.
                if (!HasBody && consumed == filled && keepAlive)
                {
                    consumed = filled = 0;
                        watch = Waiter == null && tls == null && socket != null
                            ? (socketWatch ??= new SocketWatch(this)).Start()
                            : WatchAsync();
                }
                return 0;
            }

            private ValueTask<int> SocketReceiveAsync(Memory<byte> into, CancellationToken cancel) =>
                memory != null ? new ValueTask<int>(memory.Receive(into.Span))
                : Waiter != null ? Waiter.ReceiveAsync(into, cancel) : socket.ReceiveAsync(into, SocketFlags.None, cancel);

            private ValueTask<int> SocketSendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel) =>
                memory != null ? new ValueTask<int>(memory.Send(bytes.Span))
                : Waiter != null ? Waiter.SendAsync(bytes, cancel) : socket.SendAsync(bytes, SocketFlags.None, cancel);

            /// <summary>
            /// Answers the request: on this thread when it is a loop's and requests haven't been waiting lately,
            /// otherwise on the thread pool (see <see cref="PoolUntil"/>).
            /// </summary>
            private ValueTask AnswerOnAsync()
            {
                LeanLoop loop = Waiter != null && !Thread.CurrentThread.IsThreadPoolThread ? Waiter.Loop : null;
                if (loop == null) return AnswerAsync();
                if (server.AnswerOnPool()) return AnswerOnPoolAsync();
                // On the loop: the watch notices one request keeping it too long.
                Volatile.Write(ref loop.BusySince, Environment.TickCount64 | 1);
                try { return AnswerAsync(); }
                finally { Volatile.Write(ref loop.BusySince, 0); }
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
            private async ValueTask AnswerOnPoolAsync()
            {
                await Task.Yield();
                await AnswerAsync().ConfigureAwait(false);
            }

            // For plain .NET sockets, fold the read-ahead into the receive completion. The socket still
            // dispatches as usual, but no separate WatchAsync state machine resumes to wake LoopAsync.
            // Only one read-ahead is outstanding and its consumer finishes before the next Start.
            private sealed class SocketWatch(Connection<TContext> owner) : SocketAsyncEventArgs(unsafeSuppressExecutionContextFlow: true), IValueTaskSource<int>
            {
                private ManualResetValueTaskSourceCore<int> result;

                internal ValueTask<int> Start()
                {
                    result.Reset();
                    SetBuffer(owner.input.AsMemory());
                    try
                    {
                        if (owner.socket.ReceiveAsync(this)) return new ValueTask<int>(this, result.Version);
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                    {
                        if (!owner.closed) owner.Gone();
                        return new ValueTask<int>(0);
                    }
                    return new ValueTask<int>(Received());
                }

                private int Received()
                {
                    int count = SocketError == SocketError.Success ? BytesTransferred : 0;
                    if (count == 0 && !owner.closed) owner.Gone();
                    owner.filled = count;
                    return count;
                }

                protected override void OnCompleted(SocketAsyncEventArgs e)
                {
                    int count;
                    try { count = Received(); }
                    catch (Exception ex) { result.SetException(ex); return; }
                    result.SetResult(count);
                }

                public int GetResult(short token) => result.GetResult(token);
                public ValueTaskSourceStatus GetStatus(short token) => result.GetStatus(token);
                public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
                    result.OnCompleted(continuation, state, token, flags);
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            private async ValueTask<int> WatchAsync()
            {
                try
                {
                    int read = await Read(input.AsMemory(filled)).ConfigureAwait(false);
                    if (read == 0) Gone();
                    filled += read;
                    return read;
                }
                catch (Exception) when (!closed)
                {
                    Gone();
                    return 0;
                }
                catch (Exception)
                {
                    return 0;
                }
            }

            /// <summary>The client went away: whatever answers its request stops.</summary>
            private void Gone()
            {
                keepAlive = false;
                try { aborted?.Cancel(); } catch (ObjectDisposedException) { }
            }

            /// <summary>Reads more of the connection into <see cref="input"/>; 0 when the client has closed it.</summary>
            private async ValueTask<int> ReceiveAsync()
            {
                if (consumed > 0 && consumed == filled) consumed = filled = 0;
                if (input.Length - filled < 1024)
                {
                    if (consumed > 0)
                    {
                        Buffer.BlockCopy(input, consumed, input, 0, filled - consumed);
                        filled -= consumed;
                        consumed = 0;
                    }
                    if (input.Length - filled < 1024)
                    {
                        byte[] bigger = ArrayPool<byte>.Shared.Rent(input.Length * 2);
                        Buffer.BlockCopy(input, 0, bigger, 0, filled);
                        ArrayPool<byte>.Shared.Return(input);
                        input = bigger;
                    }
                }
                int read;
                try
                {
                    read = await Read(input.AsMemory(filled)).ConfigureAwait(false);
                }
                catch (Exception) when (closed)
                {
                    return 0;
                }
                filled += read;
                return read;
            }

            private int HeadEnd()
            {
                int at = input.AsSpan(consumed, filled - consumed).IndexOf("\r\n\r\n"u8);
                return at < 0 ? -1 : consumed + at;
            }

            private bool HasBody => chunkedRequest || contentLength > 0;

            #region Reading a request

            private string method, path, query, rawTarget, protocol;

            // An absolute-form target's host and port (http://host:port/path), which stands for the Host header; else null.
            private string authority;

            // Field values allow horizontal tabs and bytes above ASCII. Scan long values
            // (including bearer tokens) in blocks before decoding them.
            private static readonly SearchValues<byte> InvalidHeaderValues = InvalidFieldBytes();

            private static SearchValues<byte> InvalidFieldBytes()
            {
                Span<byte> invalid = stackalloc byte[32];
                for (byte i = 0; i < invalid.Length; i++) invalid[i] = i;
                invalid['\t'] = 0x7F;
                return SearchValues.Create(invalid);
            }

            /// <summary>Reads a request line and its headers; 0, or the status to refuse it with.</summary>
            private int ParseHead(ReadOnlySpan<byte> head)
            {
                ResetRequest();
                int status = ParseRequestLine(head, out int lineEnd);
                if (status != 0) return status;
                bool host = false;
                bool? connectionClose = null;
                string transferEncoding = null;
                int at = lineEnd < 0 ? head.Length : lineEnd + 2;
                while (at < head.Length)
                {
                    ReadOnlySpan<byte> rest = head[at..];
                    int end = rest.IndexOf("\r\n"u8);
                    ReadOnlySpan<byte> header = end < 0 ? rest : rest[..end];
                    at += (end < 0 ? rest.Length : end) + 2;
                    if (header.IsEmpty) continue;
                    if (!ParseHeader(header, out var valueBytes, out string name, out string value)) return 400;
                    status = ApplyHeader(ref host, ref connectionClose, ref transferEncoding, valueBytes, name, value);
                    if (status != 0) return status;
                }

                return ValidateRequestHead(host, connectionClose, transferEncoding);
            }

            private int ParseRequestLine(ReadOnlySpan<byte> head, out int lineEnd)
            {
                lineEnd = head.IndexOf("\r\n"u8);
                ReadOnlySpan<byte> line = lineEnd < 0 ? head : head[..lineEnd];
                if (line.Length > 8 * 1024) return 414;

                int space = line.IndexOf((byte)' ');
                if (space <= 0) return 400;
                method = Method(line[..space]);
                if (method == null) return 400;
                line = line[(space + 1)..];
                space = line.IndexOf((byte)' ');
                if (space <= 0) return 400;
                ReadOnlySpan<byte> target = line[..space];
                ReadOnlySpan<byte> version = line[(space + 1)..];
                if (version.SequenceEqual("HTTP/1.1"u8)) { protocol = "HTTP/1.1"; http10 = false; }
                else if (version.SequenceEqual("HTTP/1.0"u8)) { protocol = "HTTP/1.0"; http10 = true; }
                // 505 only for a well-formed version this server doesn't speak (HTTP/DIGIT.DIGIT, RFC 9112 2.3); anything
                // else, such as a request line ended by a bare LF that runs on into the next line, is malformed.
                else return version.Length == 8 && version.StartsWith("HTTP/"u8) && char.IsAsciiDigit((char)version[5])
                            && version[6] == '.' && char.IsAsciiDigit((char)version[7]) ? 505 : 400;
                if (!Target(target)) return 400;
                isHead = ReferenceEquals(method, HttpMethods.Head);
                return 0;
            }

            private bool ParseHeader(ReadOnlySpan<byte> header, out ReadOnlySpan<byte> valueBytes, out string name, out string value)
            {
                valueBytes = default;
                name = value = null;
                // A folded line (one starting with a space) is refused, as RFC 9112 lets a server do.
                if (header[0] is (byte)' ' or (byte)'\t') return false;
                int colon = header.IndexOf((byte)':');
                if (colon <= 0) return false;
                ReadOnlySpan<byte> nameBytes = header[..colon];
                foreach (byte b in nameBytes)
                    if (b <= ' ' || b >= 0x7F || b is (byte)'(' or (byte)')' or (byte)',' or (byte)'/' or (byte)';' or (byte)'<' or (byte)'=' or (byte)'>' or (byte)'?' or (byte)'@' or (byte)'[' or (byte)'\\' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'"')
                        return false;
                valueBytes = header[(colon + 1)..].Trim(" \t"u8);
                if (valueBytes.ContainsAny(InvalidHeaderValues)) return false;
                name = HeaderName(nameBytes);
                value = valueBytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(valueBytes);
                requestHeaders.Append(name, value);
                return true;
            }

            private int ApplyHeader(ref bool host, ref bool? connectionClose, ref string transferEncoding, ReadOnlySpan<byte> valueBytes, string name, string value)
            {
                switch (name)
                {
                    case "Host":
                        if (host || !ValidHost(valueBytes)) return 400;
                        host = true;
                        break;
                    case "Content-Length":
                        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long length) || contentLength != null && contentLength != length)
                            return 400;
                        contentLength = length;
                        break;
                    case "Transfer-Encoding":
                        transferEncoding = transferEncoding == null ? value : transferEncoding + ", " + value;
                        break;
                    case "Connection":
                        foreach (string option in value.Split(','))
                        {
                            string word = option.Trim();
                            if (word.Equals("close", StringComparison.OrdinalIgnoreCase)) connectionClose = true;
                            else if (word.Equals("keep-alive", StringComparison.OrdinalIgnoreCase)) connectionClose ??= false;
                            else if (word.Equals("upgrade", StringComparison.OrdinalIgnoreCase)) upgradeWord = true;
                        }
                        break;
                    case "Upgrade":
                        upgradeHeader = value.Length > 0;
                        break;
                    case "Expect":
                        if (value.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) expectContinue = true;
                        break;
                }

                return 0;
            }

            private int ValidateRequestHead(bool host, bool? connectionClose, string transferEncoding)
            {
                if (!http10 && !host) return 400;
                // RFC 9112 3.2.2: with an absolute-form target, its host is the request's host and the Host header is
                // ignored, so the site never sees a host other than the one the request was sent to.
                if (authority != null) requestHeaders["Host"] = authority;
                if (transferEncoding != null)
                {
                    // Chunked must come last, and a request can't give both a length and chunks (request smuggling).
                    // Empty list elements are skipped (RFC 9110 5.6.1.2), so "chunked," ends in chunked.
                    string[] codings = transferEncoding.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (codings.Length == 0 || !codings[^1].Equals("chunked", StringComparison.OrdinalIgnoreCase) || contentLength != null) return 400;
                    chunkedRequest = true;
                }
                keepAlive = http10 ? connectionClose == false : connectionClose != true;
                // RFC 9112 6.1: Transfer-Encoding on HTTP/1.0 means the framing is faulty, so the connection closes
                // after this request even if asked to stay open (an HTTP/1.0 proxy in front would not read chunks).
                if (http10 && chunkedRequest) keepAlive = false;
                upgradable = upgradeWord && upgradeHeader && !http10 && !HasBody && ReferenceEquals(method, HttpMethods.Get);
                return 0;
            }

            private static string Method(ReadOnlySpan<byte> bytes)
            {
                if (bytes.SequenceEqual("GET"u8)) return HttpMethods.Get;
                if (bytes.SequenceEqual("POST"u8)) return HttpMethods.Post;
                if (bytes.SequenceEqual("HEAD"u8)) return HttpMethods.Head;
                if (bytes.SequenceEqual("PUT"u8)) return HttpMethods.Put;
                if (bytes.SequenceEqual("DELETE"u8)) return HttpMethods.Delete;
                if (bytes.SequenceEqual("PATCH"u8)) return HttpMethods.Patch;
                if (bytes.SequenceEqual("OPTIONS"u8)) return HttpMethods.Options;
                foreach (byte b in bytes)
                    if (b <= ' ' || b >= 0x7F || "()<>@,;:\\\"/[]?={}".IndexOf((char)b) >= 0) return null;
                return Encoding.ASCII.GetString(bytes);
            }

            // The usual header names, spelled as clients usually send them, so each request doesn't make them again.
            private static readonly string[] KnownNames =
            {
                "Host", "Connection", "Accept", "Accept-Encoding", "Accept-Language", "User-Agent", "Cookie", "Referer",
                "Content-Type", "Content-Length", "Transfer-Encoding", "Origin", "Cache-Control", "Pragma", "Upgrade-Insecure-Requests",
                "If-None-Match", "If-Modified-Since", "Authorization", "Expect", "Sec-Fetch-Site", "Sec-Fetch-Mode",
                "Sec-Fetch-Dest", "Sec-Fetch-User", "Sec-Ch-Ua", "Sec-Ch-Ua-Mobile", "Sec-Ch-Ua-Platform", "Priority",
                "X-Forwarded-For", "X-Forwarded-Proto", "X-Forwarded-Host", "X-Real-IP", "X-Requested-With", "DNT", "Range",
                "X-KScript-Live", "X-KScript-Stream", "Accept-Charset", "If-Match", "Forwarded", "TE",
                "Upgrade", "Sec-WebSocket-Key", "Sec-WebSocket-Version", "Sec-WebSocket-Protocol", "Sec-WebSocket-Extensions",
            };

            private static string HeaderName(ReadOnlySpan<byte> bytes)
            {
                foreach (string known in KnownNames)
                {
                    if (known.Length != bytes.Length) continue;
                    bool same = true;
                    for (int i = 0; i < bytes.Length && same; i++)
                        same = (char)(bytes[i] | 0x20) == (char)(known[i] | 0x20);
                    // Case doesn't matter in a header name, so the usual spelling stands for any.
                    if (same) return known;
                }
                return Encoding.ASCII.GetString(bytes);
            }

            /// <summary>
            /// The request target: its path decoded and with . and .. segments resolved as Kestrel does (an encoded
            /// slash, %2F, stays encoded), and the query string as sent.
            /// </summary>
            private bool Target(ReadOnlySpan<byte> target)
            {
                // No fragment either (RFC 9112 3.2): a client never sends one, and /public#/../admin would otherwise
                // be read as /admin by this server but as /public by a proxy in front that drops the fragment.
                foreach (byte b in target)
                    if (b <= ' ' || b >= 0x7F || b == '#') return false;
                rawTarget = Encoding.ASCII.GetString(target);
                if (target.Length == 1 && target[0] == '*')
                {
                    if (!ReferenceEquals(method, HttpMethods.Options)) return false;
                    path = string.Empty;
                    query = string.Empty;
                    return true;
                }
                if (target[0] != '/')
                {
                    // absolute-form (http://host/path), which a client sends to a proxy.
                    int scheme = target.IndexOf("://"u8);
                    if (scheme <= 0) return false;
                    ReadOnlySpan<byte> afterHost = target[(scheme + 3)..];
                    int slash = afterHost.IndexOfAny((byte)'/', (byte)'?');
                    ReadOnlySpan<byte> targetHost = slash < 0 ? afterHost : afterHost[..slash];
                    // An http URI's authority can't be empty (RFC 9110 4.2.1): http:///a names no host to stand for Host.
                    if (targetHost.IsEmpty || !ValidHost(targetHost)) return false;
                    authority = Encoding.ASCII.GetString(targetHost);
                    target = slash < 0 ? "/"u8 : afterHost[slash..];
                    if (target[0] == '?') return false;
                }
                int question = target.IndexOf((byte)'?');
                ReadOnlySpan<byte> pathBytes = question < 0 ? target : target[..question];
                query = question < 0 ? string.Empty : Encoding.ASCII.GetString(target[question..]);
                if (query == "?") query = string.Empty;
                path = DecodePath(pathBytes, pathBytes.Length == rawTarget.Length ? rawTarget : null);
                return path != null;
            }

            /// <summary>
            /// A Host header as RFC 3986 lets one be written (a name, an IPv4 or bracketed IPv6 address, then perhaps a
            /// port): only the characters those use. A host with a slash, an @ or a space could make a link the site
            /// builds from it (a redirect, a password-reset address) point somewhere else.
            /// </summary>
            internal static bool ValidHost(ReadOnlySpan<byte> host)
            {
                // uri-host [ ":" port ] (RFC 9112 3.2): a colon only inside a bracketed address or before the port,
                // and the port digits alone.
                ReadOnlySpan<byte> name = host, port = default;
                bool bracketed = host.Length > 0 && host[0] == '[';
                if (bracketed)
                {
                    int close = host.IndexOf((byte)']');
                    if (close < 0) return false;
                    name = host[1..close];
                    ReadOnlySpan<byte> rest = host[(close + 1)..];
                    if (rest.Length > 0)
                    {
                        if (rest[0] != ':') return false;
                        port = rest[1..];
                    }
                }
                else
                {
                    int colon = host.IndexOf((byte)':');
                    if (colon >= 0)
                    {
                        name = host[..colon];
                        port = host[(colon + 1)..];
                    }
                }
                foreach (byte b in name)
                {
                    bool ok = (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9')
                              || b is (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~' or (byte)'!' or (byte)'$' or (byte)'&'
                                  or (byte)'\'' or (byte)'(' or (byte)')' or (byte)'*' or (byte)'+' or (byte)',' or (byte)';'
                                  or (byte)'=' or (byte)'%'
                              || bracketed && b == ':';
                    if (!ok) return false;
                }
                foreach (byte b in port)
                    if (b < '0' || b > '9') return false;
                return true;
            }

            private static string DecodePath(ReadOnlySpan<byte> raw, string original)
            {
                bool plain = raw.IndexOf((byte)'%') < 0 && raw.IndexOf("/."u8) < 0;
                if (plain) return original ?? Encoding.ASCII.GetString(raw);

                byte[] decoded = new byte[raw.Length];
                int length = 0;
                for (int i = 0; i < raw.Length; i++)
                {
                    byte b = raw[i];
                    if (b == '%' && i + 2 < raw.Length && Hex(raw[i + 1]) is int high && Hex(raw[i + 2]) is int low)
                    {
                        int value = high * 16 + low;
                        // A NUL in a path is never a name a site means, and some file APIs stop reading at one.
                        if (value == 0) return null;
                        // An encoded slash stays encoded: it is part of a segment, not between two.
                        if (value == '/') { decoded[length++] = b; continue; }
                        decoded[length++] = (byte)value;
                        i += 2;
                    }
                    else decoded[length++] = b;
                }
                length = RemoveDotSegments(decoded.AsSpan(0, length));
                try
                {
                    return new UTF8Encoding(false, true).GetString(decoded, 0, length);
                }
                catch (DecoderFallbackException)
                {
                    // Not UTF-8 once decoded: refused (400). The path as sent would still have its dot segments.
                    return null;
                }
            }

            private static int? Hex(byte b) => b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => null,
            };

            /// <summary>RFC 3986 section 5.2.4 in place: /a/./b/../c is /a/c. Returns the new length.</summary>
            internal static int RemoveDotSegments(Span<byte> path)
            {
                int write = 0, read = 0;
                while (read < path.Length)
                {
                    // At a slash: look at the segment after it.
                    int next = path[(read + 1)..].IndexOf((byte)'/');
                    int segmentEnd = next < 0 ? path.Length : read + 1 + next;
                    ReadOnlySpan<byte> segment = path[(read + 1)..segmentEnd];
                    if (segment.SequenceEqual("."u8))
                    {
                        if (segmentEnd == path.Length) path[write++] = (byte)'/';
                    }
                    else if (segment.SequenceEqual(".."u8))
                    {
                        // Back to the previous slash, never above the root.
                        while (write > 0 && path[--write] != '/') { }
                        if (segmentEnd == path.Length) path[write++] = (byte)'/';
                    }
                    else
                    {
                        path[read..segmentEnd].CopyTo(path[write..]);
                        write += segmentEnd - read;
                    }
                    read = segmentEnd;
                }
                return write == 0 ? WriteRoot(path) : write;

                static int WriteRoot(Span<byte> path)
                {
                    if (path.Length > 0) path[0] = (byte)'/';
                    return Math.Min(1, path.Length);
                }
            }

            private void ResetRequest()
            {
                requestHeaders.Clear();
                http10 = expectContinue = sentContinue = chunkedRequest = false;
                contentLength = null;
                authority = null;
                bodyRead = chunkLeft = 0;
                chunkCrlf = chunksDone = bodyDone = false;
                maxBodySize = 30_000_000;
                maxBodySizeFixed = false;
                keepAlive = true;
                scheme = certificates != null ? "https" : "http";
                upgradable = upgradeWord = upgradeHeader = false;
            }

            /// <summary>Reads the request body into <paramref name="destination"/>; 0 at its end.</summary>
            internal async ValueTask<int> ReadBodyAsync(Memory<byte> destination, CancellationToken cancel)
            {
                maxBodySizeFixed = true;
                // No Content-Length and not chunked: the request has no body (RFC 9112 6.3), and whatever follows
                // the head is the next request. Reading it as chunked would let a request hide another one.
                if (!HasBody) bodyDone = true;
                if (bodyDone || destination.Length == 0) return 0;
                if (contentLength is long declared && declared > maxBodySize)
                    throw TooLarge();
                if (expectContinue && !sentContinue)
                {
                    sentContinue = true;
                    if (consumed == filled && !started) await SendRawAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), cancel).ConfigureAwait(false);
                }

                int read;
                if (contentLength is long total)
                {
                    long left = total - bodyRead;
                    if (left <= 0) { bodyDone = true; return 0; }
                    int want = (int)Math.Min(left, destination.Length);
                    if (consumed < filled)
                    {
                        read = Math.Min(want, filled - consumed);
                        input.AsSpan(consumed, read).CopyTo(destination.Span);
                        consumed += read;
                    }
                    else
                    {
                        Volatile.Write(ref Deadline, Environment.TickCount64 + (long)HeadersTimeout.TotalMilliseconds);
                        try { read = await Read(destination[..want], cancel).ConfigureAwait(false); }
                        finally { Volatile.Write(ref Deadline, 0); }
                        if (read == 0) throw new BadHttpRequestException("Unexpected end of request content.", 400);
                    }
                }
                else
                {
                    read = await ReadChunkAsync(destination, cancel).ConfigureAwait(false);
                    if (read == 0) { bodyDone = true; return 0; }
                }
                bodyRead += read;
                if (bodyRead > maxBodySize) throw TooLarge();
                if (contentLength is long all && bodyRead >= all) bodyDone = true;
                return read;
            }

            private BadHttpRequestException TooLarge()
            {
                keepAlive = false;
                refused = true;
                return new BadHttpRequestException("Request body too large.", 413);
            }

            /// <summary>
            /// A chunked body that can't be read: refused, and the connection closed after, as RFC 9112 says. Where the
            /// body ends is unknown, so reading on (to skip the rest of it) could take what follows as another request.
            /// </summary>
            private BadHttpRequestException BadChunk()
            {
                keepAlive = false;
                refused = true;
                return new BadHttpRequestException("Bad chunked request body.", 400);
            }

            private async ValueTask<int> ReadChunkAsync(Memory<byte> destination, CancellationToken cancel)
            {
                while (true)
                {
                    if (chunkLeft > 0)
                    {
                        if (consumed == filled && await MoreAsync(cancel).ConfigureAwait(false) == 0)
                            throw new BadHttpRequestException("Unexpected end of request content.", 400);
                        int read = (int)Math.Min(Math.Min(chunkLeft, destination.Length), filled - consumed);
                        input.AsSpan(consumed, read).CopyTo(destination.Span);
                        consumed += read;
                        chunkLeft -= read;
                        if (chunkLeft == 0) chunkCrlf = true;
                        return read;
                    }
                    if (chunksDone) return 0;
                    if (chunkCrlf)
                    {
                        while (filled - consumed < 2)
                            if (await MoreAsync(cancel).ConfigureAwait(false) == 0) throw new BadHttpRequestException("Unexpected end of request content.", 400);
                        if (input[consumed] != '\r' || input[consumed + 1] != '\n') throw BadChunk();
                        consumed += 2;
                        chunkCrlf = false;
                    }
                    // The chunk's size line: hex digits, perhaps ;extensions.
                    int lineEnd;
                    while ((lineEnd = input.AsSpan(consumed, filled - consumed).IndexOf("\r\n"u8)) < 0)
                    {
                        if (filled - consumed > 4096 || await MoreAsync(cancel).ConfigureAwait(false) == 0)
                            throw BadChunk();
                    }
                    long size = ParseChunkSize(lineEnd);
                    if (size > 0)
                    {
                        chunkLeft = size;
                        continue;
                    }
                    // The last chunk: trailer lines until an empty one, 8 KB of them at most, each without control characters.
                    int trailers = 0;
                    while (true)
                    {
                        int end;
                        while ((end = input.AsSpan(consumed, filled - consumed).IndexOf("\r\n"u8)) < 0)
                        {
                            if (filled - consumed > MaxTrailerBytes || await MoreAsync(cancel).ConfigureAwait(false) == 0)
                                throw BadChunk();
                        }
                        trailers += end + 2;
                        if (trailers > MaxTrailerBytes || HasControl(input.AsSpan(consumed, end), allowTab: true))
                            throw BadChunk();
                        consumed += end + 2;
                        if (end == 0) break;
                    }
                    chunksDone = true;
                    return 0;
                }
            }

            private long ParseChunkSize(int lineEnd)
            {
                ReadOnlySpan<byte> sizeLine = input.AsSpan(consumed, lineEnd);
                // A bare CR or LF (or any control character) in the line could end it for one reader and not
                // for another: refused, as a proxy in front might frame the body differently.
                if (HasControl(sizeLine, allowTab: true)) throw BadChunk();
                int semicolon = sizeLine.IndexOf((byte)';');
                // chunk-size is 1*HEXDIG with whitespace (BWS) only before an extension's semicolon (RFC 9112 7.1).
                ReadOnlySpan<byte> digits = semicolon < 0 ? sizeLine : sizeLine[..semicolon].TrimEnd(" \t"u8);
                if (digits.Length == 0 || digits.Length > 15) throw BadChunk();
                long size = 0;
                foreach (byte b in digits)
                {
                    if (Hex(b) is not int digit) throw BadChunk();
                    size = size * 16 + digit;
                }
                consumed += lineEnd + 2;
                return size;
            }

            private async ValueTask<int> MoreAsync(CancellationToken cancel)
            {
                cancel.ThrowIfCancellationRequested();
                Volatile.Write(ref Deadline, Environment.TickCount64 + (long)HeadersTimeout.TotalMilliseconds);
                try { return await ReceiveAsync().ConfigureAwait(false); }
                finally { Volatile.Write(ref Deadline, 0); }
            }

            /// <summary>The most bytes of trailer lines a chunked body may end with.</summary>
            internal const int MaxTrailerBytes = 8192;

            // Control characters (CR and LF included), and DEL; a tab too unless allowed (a trailer's value may hold one).
            private static bool HasControl(ReadOnlySpan<byte> line, bool allowTab = false)
            {
                foreach (byte b in line)
                    if ((b < 0x20 && !(allowTab && b == (byte)'\t')) || b == 0x7F) return true;
                return false;
            }

            /// <summary>Reads what is left of a body nobody read, so the next request can follow; false to close instead.</summary>
            private async Task<bool> DrainAsync()
            {
                if (bodyDone || chunksDone) return true;
                if (contentLength is long total && total - bodyRead > MaxDrainBytes) return false;
                byte[] scratch = ArrayPool<byte>.Shared.Rent(8192);
                try
                {
                    long drained = 0;
                    maxBodySize = null;
                    int read;
                    while ((read = await ReadBodyAsync(scratch, default).ConfigureAwait(false)) > 0)
                    {
                        drained += read;
                        if (drained > MaxDrainBytes) return false;
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(scratch);
                }
            }

            #endregion

            #region Answering a request

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
            private async ValueTask AnswerAsync()
            {
                ResetResponse();
                unchecked { revision++; }
                if (extras > 0)
                {
                    Array.Clear(extraTypes, 0, extras);
                    Array.Clear(extraValues, 0, extras);
                    extras = 0;
                    ownReplaced = false;
                }
                // A new token for each request: one reset keeps what the last request registered on it, which would then
                // run when this request's client leaves.
                if (aborted != null)
                {
                    aborted.Dispose();
                    aborted = null;
                }

                TContext context = application.CreateContext(this);
                Exception failed = null;
                try
                {
                    Task processing = application.ProcessRequestAsync(context);
                    if (!processing.IsCompleted && server.loops != null && tls == null) server.Suspended();
                    await processing.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failed = ex;
                }

                try
                {
                    if (failed != null && !started)
                    {
                        // As Kestrel: an empty 500, or the status of a request that couldn't be read.
                        ResetResponse();
                        StatusCode = failed is BadHttpRequestException bad ? bad.StatusCode : 500;
                        responseHeaders.ContentLength = 0;
                    }
                    if (failed != null && started)
                    {
                        // Part of a response was sent: the client can only tell from the connection closing.
                        keepAlive = false;
                    }
                    else await FinishAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failed ??= ex;
                    keepAlive = false;
                }
                finally
                {
                    if (onCompleted is { Count: > 0 }) await RunCompletedAsync().ConfigureAwait(false);
                    application.DisposeContext(context, failed);
                }
            }

            private void ResetResponse()
            {
                StatusCode = 200;
                ReasonPhrase = null;
                responseHeaders.Clear();
                bodyLength = 0;
                bodySent = 0;
                started = chunkedResponse = completed = false;
                buffering = true;
                onStarting?.Clear();
                onCompleted?.Clear();
            }

            private async Task RunCompletedAsync()
            {
                while (onCompleted.TryPop(out var callback))
                {
                    try { await callback.Key(callback.Value).ConfigureAwait(false); }
                    catch { }
                }
            }

            private static bool NoBody(int status) => status is (>= 100 and < 200) or 204 or 304;

            /// <summary>Runs the OnStarting callbacks and writes the response head; the body follows it.</summary>
            private async Task StartResponseAsync(bool final)
            {
                if (started) return;
                if (onStarting != null)
                    while (onStarting.TryPop(out var callback)) await callback.Key(callback.Value).ConfigureAwait(false);
                started = true;

                long? length = responseHeaders.ContentLength;
                bool noBody = NoBody(StatusCode);
                if (noBody)
                {
                    bodyLength = 0;
                    responseHeaders.Remove("Content-Length");
                    responseHeaders.Remove("Transfer-Encoding");
                }
                else if (length == null)
                {
                    if (final) responseHeaders.ContentLength = isHead ? null : bodyLength;
                    else if (http10) keepAlive = false;
                    else
                    {
                        chunkedResponse = true;
                        responseHeaders["Transfer-Encoding"] = "chunked";
                    }
                }
                if (stopRequested) keepAlive = false;
                if (upgraded) responseHeaders["Connection"] = "Upgrade";
                else if (!keepAlive) responseHeaders["Connection"] = "close";
                else if (http10) responseHeaders["Connection"] = "keep-alive";
                WriteHead();
            }

            private void WriteHead()
            {
                Reserve(256);
                pending += StatusLine(StatusCode, ReasonPhrase, output.AsSpan(pending));
                byte[] date = Dates.Line;
                Reserve(date.Length);
                date.CopyTo(output, pending);
                pending += date.Length;
                for (int i = 0; i < responseHeaders.Stored; i++)
                    foreach (string value in responseHeaders.ValueAt(i)) WriteHeader(responseHeaders.NameAt(i), value);
                if (responseHeaders.LengthIsNumber)
                {
                    Reserve(40);
                    "Content-Length: "u8.CopyTo(output.AsSpan(pending));
                    pending += 16;
                    ((long)responseHeaders.ContentLength).TryFormat(output.AsSpan(pending), out int digits, default, CultureInfo.InvariantCulture);
                    pending += digits;
                    output[pending++] = (byte)'\r';
                    output[pending++] = (byte)'\n';
                }
                else if (responseHeaders.TryGetValue("Content-Length", out StringValues lengths))
                    foreach (string value in lengths) WriteHeader("Content-Length", value);
                Reserve(2);
                output[pending++] = (byte)'\r';
                output[pending++] = (byte)'\n';
            }

            private void WriteHeader(string name, string value)
            {
                if (value == null) return;
                Reserve(name.Length + value.Length + 4);
                pending += Ascii(name, output.AsSpan(pending));
                output[pending++] = (byte)':';
                output[pending++] = (byte)' ';
                pending += Ascii(value, output.AsSpan(pending));
                output[pending++] = (byte)'\r';
                output[pending++] = (byte)'\n';
            }

            private static int Ascii(string text, Span<byte> destination)
            {
                if (text.Length < 24 && text.Length <= destination.Length)
                {
                    // Most names and values are short: a plain loop beats setting up the vectors below.
                    for (int i = 0; i < text.Length; i++)
                    {
                        char c = text[i];
                        if ((uint)(c - ' ') > '~' - ' ' && c != '\t')
                            throw new InvalidOperationException($"Invalid non-ASCII or control character in header: 0x{(int)c:X4}");
                        destination[i] = (byte)c;
                    }
                    return text.Length;
                }
                // Printable ASCII is checked and copied a vector at a time; a tab is the one other character allowed.
                int bad = text.AsSpan().IndexOfAnyExceptInRange(' ', '~');
                while (bad >= 0)
                {
                    if (text[bad] != '\t')
                        throw new InvalidOperationException($"Invalid non-ASCII or control character in header: 0x{(int)text[bad]:X4}");
                    int next = text.AsSpan(bad + 1).IndexOfAnyExceptInRange(' ', '~');
                    bad = next < 0 ? -1 : bad + 1 + next;
                }
                System.Text.Ascii.FromUtf16(text, destination, out int written);
                return written;
            }

            private static readonly byte[][] StatusLines = new byte[600][];

            private static int StatusLine(int status, string reason, Span<byte> destination)
            {
                byte[] line = reason == null && status is >= 100 and < 600 ? StatusLines[status] : null;
                if (line == null)
                {
                    string phrase = reason ?? Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status);
                    line = Encoding.ASCII.GetBytes($"HTTP/1.1 {status.ToString(CultureInfo.InvariantCulture)} {phrase}\r\n");
                    if (reason == null && status is >= 100 and < 600) StatusLines[status] = line;
                }
                line.CopyTo(destination);
                return line.Length;
            }

            private void Reserve(int bytes)
            {
                if (output.Length - pending >= bytes) return;
                byte[] bigger = ArrayPool<byte>.Shared.Rent(Math.Max(output.Length * 2, pending + bytes));
                Buffer.BlockCopy(output, 0, bigger, 0, pending);
                ArrayPool<byte>.Shared.Return(output);
                output = bigger;
            }

            /// <summary>The handler is done: the head (if not yet sent) and what is left of the body.</summary>
            private async Task FinishAsync()
            {
                if (completed) return;
                completed = true;
                if (!started) await StartResponseAsync(final: true).ConfigureAwait(false);
                await WriteBodyAsync(force: true).ConfigureAwait(false);
                if (chunkedResponse)
                {
                    Reserve(5);
                    "0\r\n\r\n"u8.CopyTo(output.AsSpan(pending));
                    pending += 5;
                }
                else if (!isHead && !NoBody(StatusCode) && responseHeaders.ContentLength is long length && length != bodySent)
                {
                    // Fewer bytes than the Content-Length said: the client would wait for the rest.
                    keepAlive = false;
                }
            }

            /// <summary>Moves the buffered body to the bytes to send (framed as a chunk if the response is chunked).</summary>
            private async Task WriteBodyAsync(bool force)
            {
                if (bodyLength == 0) return;
                if (isHead || NoBody(StatusCode))
                {
                    bodySent += bodyLength;
                    bodyLength = 0;
                    return;
                }
                if (responseHeaders.ContentLength is long length && bodySent + bodyLength > length)
                    throw new InvalidOperationException($"Response Content-Length mismatch: too many bytes written ({bodySent + bodyLength} of {length}).");
                if (chunkedResponse)
                {
                    string size = bodyLength.ToString("X", CultureInfo.InvariantCulture);
                    Reserve(size.Length + 2);
                    pending += Encoding.ASCII.GetBytes(size, output.AsSpan(pending));
                    output[pending++] = (byte)'\r';
                    output[pending++] = (byte)'\n';
                }
                if (bodyLength <= 16 * 1024)
                {
                    Reserve(bodyLength + 2);
                    Buffer.BlockCopy(body, 0, output, pending, bodyLength);
                    pending += bodyLength;
                }
                else
                {
                    await SendPendingAsync().ConfigureAwait(false);
                    await SendRawAsync(body.AsMemory(0, bodyLength), default).ConfigureAwait(false);
                }
                if (chunkedResponse)
                {
                    Reserve(2);
                    output[pending++] = (byte)'\r';
                    output[pending++] = (byte)'\n';
                }
                bodySent += bodyLength;
                bodyLength = 0;
                if (force && pending > 64 * 1024) await SendPendingAsync().ConfigureAwait(false);
            }

            private Task SendPendingAsync()
            {
                if (pending == 0) return Task.CompletedTask;
                int count = pending;
                pending = 0;
                return SendRawAsync(output.AsMemory(0, count), default);
            }

            private async Task SendRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel)
            {
                // A client that takes none of the response for SendTimeout is closed (see Tick), so one that stops
                // reading can't hold the connection, its buffers and whatever thread is sending, for ever.
                if (tls != null)
                {
                    Volatile.Write(ref Deadline, Environment.TickCount64 + (long)server.SendTimeout.TotalMilliseconds);
                    try
                    {
                        await tls.WriteAsync(bytes, cancel).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                    {
                        Gone();
                        throw new OperationCanceledException("The client closed the connection.", ex, RequestAborted);
                    }
                    finally { Volatile.Write(ref Deadline, 0); }
                    return;
                }
                while (bytes.Length > 0)
                {
                    int sent;
                    try
                    {
                        ValueTask<int> sending = SocketSendAsync(bytes, cancel);
                        if (sending.IsCompleted) sent = sending.GetAwaiter().GetResult();
                        else
                        {
                            // The socket's buffer is full: the client has until SendTimeout to take more.
                            Volatile.Write(ref Deadline, Environment.TickCount64 + (long)server.SendTimeout.TotalMilliseconds);
                            try { sent = await sending.ConfigureAwait(false); }
                            finally { Volatile.Write(ref Deadline, 0); }
                        }
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                    {
                        Gone();
                        throw new OperationCanceledException("The client closed the connection.", ex, RequestAborted);
                    }
                    bytes = bytes[sent..];
                }
            }

            /// <summary>Room for <paramref name="hint"/> more bytes of body; past 64 KB what is buffered is sent first.</summary>
            internal Memory<byte> BodyMemory(int hint)
            {
                if (completed) throw new InvalidOperationException("The response has completed.");
                hint = Math.Max(hint, 256);
                if (body.Length - bodyLength < hint)
                {
                    byte[] bigger = ArrayPool<byte>.Shared.Rent(Math.Max(body.Length * 2, bodyLength + hint));
                    Buffer.BlockCopy(body, 0, bigger, 0, bodyLength);
                    ArrayPool<byte>.Shared.Return(body);
                    body = bigger;
                }
                return body.AsMemory(bodyLength);
            }

            internal void BodyAdvance(int bytes) => bodyLength += bytes;

            /// <summary>
            /// A flush: the buffered body goes out now, unless the whole of a Content-Length body is already written
            /// (then it goes with the response's end, in the same send as the next response).
            /// </summary>
            internal ValueTask<FlushResult> FlushBodyAsync(CancellationToken cancel)
            {
                if (completed) return ValueTask.FromResult(new FlushResult(false, true));
                long? length = responseHeaders.ContentLength;
                bool whole = length != null && bodySent + bodyLength == length;
                if (buffering && (whole || bodyLength < 64 * 1024 && length != null && !started && bodyLength < length))
                    return ValueTask.FromResult(new FlushResult(false, false));
                return FlushNowAsync();
            }

            private async ValueTask<FlushResult> FlushNowAsync()
            {
                await StartResponseAsync(final: false).ConfigureAwait(false);
                await WriteBodyAsync(force: false).ConfigureAwait(false);
                await SendPendingAsync().ConfigureAwait(false);
                return new FlushResult(false, false);
            }

            internal async ValueTask WriteBodyAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel)
            {
                while (bytes.Length > 0)
                {
                    Memory<byte> room = BodyMemory(Math.Min(bytes.Length, 64 * 1024));
                    int take = Math.Min(room.Length, bytes.Length);
                    bytes[..take].CopyTo(room);
                    BodyAdvance(take);
                    bytes = bytes[take..];
                    if (bodyLength >= 64 * 1024) await FlushBodyAsync(cancel).ConfigureAwait(false);
                }
            }

            #endregion

            #region IFeatureCollection

            public bool IsReadOnly => false;

            public int Revision => revision;

            public object this[Type key]
            {
                get
                {
                    if (!ownReplaced && Own(key) is object own) return own;
                    int at = Extra(key);
                    return at >= 0 ? extraValues[at] : ownReplaced ? Own(key) : null;
                }
                set
                {
                    int at = Extra(key);
                    if (value == null)
                    {
                        if (at >= 0)
                        {
                            extras--;
                            Array.Copy(extraTypes, at + 1, extraTypes, at, extras - at);
                            Array.Copy(extraValues, at + 1, extraValues, at, extras - at);
                            extraTypes[extras] = null;
                            extraValues[extras] = null;
                        }
                    }
                    else if (at >= 0) extraValues[at] = value;
                    else
                    {
                        if (extras == extraTypes.Length)
                        {
                            Array.Resize(ref extraTypes, extras * 2);
                            Array.Resize(ref extraValues, extras * 2);
                        }
                        extraTypes[extras] = key;
                        extraValues[extras++] = value;
                        if (Own(key) != null) ownReplaced = true;
                    }
                    unchecked { revision++; }
                }
            }

            private object Own(Type key)
            {
                if (key == typeof(IHttpRequestFeature) || key == typeof(IHttpResponseFeature) || key == typeof(IHttpResponseBodyFeature)
                    || key == typeof(IHttpConnectionFeature) || key == typeof(IHttpRequestLifetimeFeature) || key == typeof(IHttpRequestBodyDetectionFeature)
                    || key == typeof(IHttpMaxRequestBodySizeFeature) || key == typeof(IHttpBodyControlFeature) || key == typeof(IHttpUpgradeFeature))
                    return this;
                return null;
            }

            private int Extra(Type key)
            {
                Type[] types = extraTypes;
                for (int i = 0; i < extras; i++)
                    if (types[i] == key) return i;
                return -1;
            }

            public TFeature Get<TFeature>() => (TFeature)this[typeof(TFeature)];

            public void Set<TFeature>(TFeature instance) => this[typeof(TFeature)] = instance;

            private static readonly Type[] OwnTypes =
            {
                typeof(IHttpRequestFeature), typeof(IHttpResponseFeature), typeof(IHttpResponseBodyFeature), typeof(IHttpConnectionFeature),
                typeof(IHttpRequestLifetimeFeature), typeof(IHttpRequestBodyDetectionFeature), typeof(IHttpMaxRequestBodySizeFeature), typeof(IHttpBodyControlFeature),
                typeof(IHttpUpgradeFeature),
            };

            public IEnumerator<KeyValuePair<Type, object>> GetEnumerator()
            {
                foreach (Type type in OwnTypes)
                    if (Extra(type) < 0) yield return new KeyValuePair<Type, object>(type, this);
                for (int i = 0; i < extras; i++) yield return new KeyValuePair<Type, object>(extraTypes[i], extraValues[i]);
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            #endregion

            #region Request features

            string IHttpRequestFeature.Protocol { get => protocol; set => protocol = value; }
            string IHttpRequestFeature.Scheme { get => scheme; set => scheme = value; }
            private string scheme = "http";
            string IHttpRequestFeature.Method { get => method; set => method = value; }
            string IHttpRequestFeature.PathBase { get; set; } = string.Empty;
            string IHttpRequestFeature.Path { get => path; set => path = value; }
            string IHttpRequestFeature.QueryString { get => query; set => query = value; }
            string IHttpRequestFeature.RawTarget { get => rawTarget; set => rawTarget = value; }
            IHeaderDictionary IHttpRequestFeature.Headers { get => requestHeaders; set => throw new NotSupportedException(); }
            Stream IHttpRequestFeature.Body { get => requestBody; set => throw new NotSupportedException(); }

            bool IHttpRequestBodyDetectionFeature.CanHaveBody => HasBody;

            bool IHttpMaxRequestBodySizeFeature.IsReadOnly => maxBodySizeFixed;

            long? IHttpMaxRequestBodySizeFeature.MaxRequestBodySize
            {
                get => maxBodySize;
                set
                {
                    if (maxBodySizeFixed) throw new InvalidOperationException("The maximum request body size can't be changed once the body is being read.");
                    maxBodySize = value;
                }
            }

            bool IHttpBodyControlFeature.AllowSynchronousIO { get; set; }

            public string ConnectionId { get => connectionId ??= Id.ToString(CultureInfo.InvariantCulture); set => connectionId = value; }
            private string connectionId;
            public IPAddress RemoteIpAddress { get; set; }
            public IPAddress LocalIpAddress { get; set; }
            public int RemotePort { get; set; }
            public int LocalPort { get; set; }

            public CancellationToken RequestAborted
            {
                get
                {
                    aborted ??= new CancellationTokenSource();
                    if (closed) aborted.Cancel();
                    return aborted.Token;
                }
                set => throw new NotSupportedException();
            }

            void IHttpRequestLifetimeFeature.Abort()
            {
                keepAlive = false;
                Abort();
            }

            #endregion

            #region Upgrade

            bool IHttpUpgradeFeature.IsUpgradableRequest => upgradable;

            /// <summary>
            /// Switches the connection to another protocol (ASP.NET's WebSocket support calls this once it has set the
            /// handshake's headers): the 101 head is sent, and the stream returned reads and writes the socket itself.
            /// The connection is closed once the request's handler returns.
            /// </summary>
            async Task<Stream> IHttpUpgradeFeature.UpgradeAsync()
            {
                if (!upgradable) throw new InvalidOperationException("This request can't be upgraded: it isn't a GET with Connection: Upgrade and an Upgrade header.");
                if (started) throw new InvalidOperationException("The response has already started, so the connection can't be upgraded.");
                upgraded = true;
                keepAlive = false;
                StatusCode = StatusCodes.Status101SwitchingProtocols;
                ReasonPhrase = null;
                await StartResponseAsync(final: false).ConfigureAwait(false);
                await SendPendingAsync().ConfigureAwait(false);
                return new UpgradedStream(this);
            }

            /// <summary>Reads what the client sends after the switch: bytes already read first, then the connection (through TLS on HTTPS).</summary>
            private async ValueTask<int> UpgradedReadAsync(Memory<byte> destination, CancellationToken cancel)
            {
                if (watch != null)
                {
                    // The read started while the handshake was answered may already hold the first frames.
                    ValueTask<int> read = watch.Value;
                    watch = null;
                    if (await read.ConfigureAwait(false) == 0 && consumed == filled) return 0;
                }
                if (consumed < filled)
                {
                    int count = Math.Min(destination.Length, filled - consumed);
                    input.AsMemory(consumed, count).CopyTo(destination);
                    consumed += count;
                    return count;
                }
                if (closed) return 0;
                try
                {
                    return await Read(destination, cancel).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
                {
                    return 0;
                }
            }

            /// <summary>The connection after a switch of protocol, as <see cref="IHttpUpgradeFeature.UpgradeAsync"/> gives it.</summary>
            private sealed class UpgradedStream : Stream
            {
                private readonly Connection<TContext> connection;

                public UpgradedStream(Connection<TContext> connection) => this.connection = connection;

                public override bool CanRead => true;
                public override bool CanWrite => true;
                public override bool CanSeek => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

                public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                    connection.UpgradedReadAsync(buffer, cancellationToken);

                public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                    ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

                public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                    new ValueTask(connection.SendRawAsync(buffer, cancellationToken));

                public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                    connection.SendRawAsync(buffer.AsMemory(offset, count), cancellationToken);

                public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

                public override void Flush() { }

                public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

                public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count).GetAwaiter().GetResult();

                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

                public override void SetLength(long value) => throw new NotSupportedException();
            }

            #endregion

            #region Response features

            public int StatusCode { get; set; } = 200;
            public string ReasonPhrase { get; set; }
            IHeaderDictionary IHttpResponseFeature.Headers { get => responseHeaders; set => throw new NotSupportedException(); }
            [Obsolete] Stream IHttpResponseFeature.Body { get => responseStream; set => throw new NotSupportedException(); }
            public bool HasStarted => started;

            public void OnStarting(Func<object, Task> callback, object state)
            {
                if (started) throw new InvalidOperationException("The response has already started.");
                (onStarting ??= new Stack<KeyValuePair<Func<object, Task>, object>>()).Push(new(callback, state));
            }

            public void OnCompleted(Func<object, Task> callback, object state) =>
                (onCompleted ??= new Stack<KeyValuePair<Func<object, Task>, object>>()).Push(new(callback, state));

            Stream IHttpResponseBodyFeature.Stream => responseStream;
            PipeWriter IHttpResponseBodyFeature.Writer => writer;

            void IHttpResponseBodyFeature.DisableBuffering() => buffering = false;

            async Task IHttpResponseBodyFeature.StartAsync(CancellationToken cancellationToken)
            {
                await StartResponseAsync(final: false).ConfigureAwait(false);
                await SendPendingAsync().ConfigureAwait(false);
            }

            async Task IHttpResponseBodyFeature.SendFileAsync(string file, long offset, long? count, CancellationToken cancellationToken)
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long length = count ?? stream.Length - offset;
                if (!started && responseHeaders.ContentLength == null && bodyLength == 0) responseHeaders.ContentLength = length;
                stream.Seek(offset, SeekOrigin.Begin);
                byte[] chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (length > 0)
                    {
                        int read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, length)), cancellationToken).ConfigureAwait(false);
                        if (read == 0) break;
                        await WriteBodyAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        length -= read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }
            }

            Task IHttpResponseBodyFeature.CompleteAsync() => FinishAsync();

            #endregion

            /// <summary>Refuses a request that can't be read, then closes the connection.</summary>
            private async Task RejectAsync(int status)
            {
                ResetResponse();
                keepAlive = false;
                refused = true;
                StatusCode = status;
                responseHeaders.ContentLength = 0;
                await StartResponseAsync(final: true).ConfigureAwait(false);
                await SendPendingAsync().ConfigureAwait(false);
            }

            /// <summary>The response body as a PipeWriter, writing into the connection's buffer.</summary>
            private sealed class ResponseWriter : PipeWriter
            {
                private readonly Connection<TContext> connection;

                public ResponseWriter(Connection<TContext> connection) => this.connection = connection;

                public override void Advance(int bytes) => connection.BodyAdvance(bytes);

                public override Memory<byte> GetMemory(int sizeHint = 0) => connection.BodyMemory(sizeHint);

                public override Span<byte> GetSpan(int sizeHint = 0) => connection.BodyMemory(sizeHint).Span;

                public override void CancelPendingFlush() { }

                public override void Complete(Exception exception = null) { }

                public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => connection.FlushBodyAsync(cancellationToken);

                public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
                {
                    ValueTask written = connection.WriteBodyAsync(source, cancellationToken);
                    return written.IsCompletedSuccessfully ? connection.FlushBodyAsync(cancellationToken) : Then(written, cancellationToken);
                }

                private async ValueTask<FlushResult> Then(ValueTask written, CancellationToken cancellationToken)
                {
                    await written.ConfigureAwait(false);
                    return await connection.FlushBodyAsync(cancellationToken).ConfigureAwait(false);
                }

                public override bool CanGetUnflushedBytes => true;

                public override long UnflushedBytes => connection.bodyLength;
            }

            /// <summary>The response body as a Stream.</summary>
            private sealed class ResponseStream : Stream
            {
                private readonly Connection<TContext> connection;

                public ResponseStream(Connection<TContext> connection) => this.connection = connection;

                public override bool CanRead => false;
                public override bool CanSeek => false;
                public override bool CanWrite => true;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

                public override void Flush() => FlushAsync(default).GetAwaiter().GetResult();

                public override Task FlushAsync(CancellationToken cancellationToken) => connection.FlushBodyAsync(cancellationToken).AsTask();

                public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();

                public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

                public override void Write(ReadOnlySpan<byte> buffer)
                {
                    // Only buffered here, so a synchronous write never waits on the network.
                    Memory<byte> room = connection.BodyMemory(buffer.Length);
                    buffer.CopyTo(room.Span);
                    connection.BodyAdvance(buffer.Length);
                }

                public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                    connection.WriteBodyAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

                public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                    connection.WriteBodyAsync(buffer, cancellationToken);
            }

            /// <summary>The request body as a Stream.</summary>
            private sealed class RequestBody : Stream
            {
                private readonly Connection<TContext> connection;

                public RequestBody(Connection<TContext> connection) => this.connection = connection;

                public override bool CanRead => true;
                public override bool CanSeek => false;
                public override bool CanWrite => false;
                public override long Length => throw new NotSupportedException();
                public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

                public override void Flush() { }

                public override int Read(byte[] buffer, int offset, int count) =>
                    connection.ReadBodyAsync(buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();

                public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                    connection.ReadBodyAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

                public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                    connection.ReadBodyAsync(buffer, cancellationToken);

                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            }
        }
    }
}
