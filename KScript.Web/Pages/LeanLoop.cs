using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace KScript.Pages
{
    /// <summary>
    /// One of the lean server's event loops (Linux only, one per core): a thread waiting in epoll for its connections'
    /// sockets to be ready, which then carries on the waiting connection right there, parsing and answering its
    /// request on the same thread, as Node.js does. .NET's own sockets hand every finished read to the thread pool,
    /// and that hand-over costs more than a small request does. Only the server's own connections are here: sockets a
    /// script opens stay with .NET, so a script waiting on one doesn't stop the loop that would finish it.
    /// </summary>
    internal sealed class LeanLoop
    {
        private const int EPOLLIN = 0x001, EPOLLOUT = 0x004, EPOLLERR = 0x008, EPOLLHUP = 0x010, EPOLLRDHUP = 0x2000;
        private const uint EPOLLET = 1u << 31;
        private const int EPOLL_CTL_ADD = 1, EPOLL_CTL_DEL = 2, EPOLL_CTL_MOD = 3;
        private const int EINTR = 4;

        private readonly int epoll;
        private readonly object gate = new object();
        private Waiter[] waiters = new Waiter[64];
        private int[] free = new int[64];
        private int freeCount, used;
        private volatile bool stopping;

        /// <summary>When a request answered on this loop started, while one is; 0 between requests.</summary>
        internal long BusySince;

        private LeanLoop(int epoll, int index)
        {
            this.epoll = epoll;
            var thread = new Thread(Run) { IsBackground = true, Name = "kscript serve loop " + index };
            thread.Start();
        }

        /// <summary>Whether the loops can be used here: Linux on x64 or Arm64, and not turned off by KSCRIPT_SERVE_LOOPS=0.</summary>
        internal static bool Supported =>
            OperatingSystem.IsLinux()
            && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
            && Environment.GetEnvironmentVariable(KScript.Runtime.EnvironmentVariables.ServeLoops) != "0";

        /// <summary>One loop per core, or null when they can't be made (the server then uses .NET's sockets alone).</summary>
        internal static LeanLoop[] Start()
        {
            if (!Supported) return null;
            var loops = new LeanLoop[Environment.ProcessorCount];
            for (int i = 0; i < loops.Length; i++)
            {
                int fd;
                try { fd = epoll_create1(0x80000); }
                catch (Exception) when (i == 0) { return null; }
                if (fd < 0)
                {
                    if (i == 0) return null;
                    Array.Resize(ref loops, i);
                    break;
                }
                loops[i] = new LeanLoop(fd, i);
            }
            return loops;
        }

        internal void Stop() => stopping = true;

        /// <summary>A connection's place on this loop, which it waits on to read or write.</summary>
        internal Waiter Join(Socket socket)
        {
            socket.Blocking = false;
            var waiter = new Waiter(this, socket);
            lock (gate)
            {
                int slot;
                if (freeCount > 0) slot = free[--freeCount];
                else
                {
                    if (used == waiters.Length)
                    {
                        Array.Resize(ref waiters, used * 2);
                        Array.Resize(ref free, used * 2);
                    }
                    slot = used++;
                }
                waiter.Slot = slot;
                Volatile.Write(ref waiters[slot], waiter);
            }
            return waiter;
        }

        private void Leave(Waiter waiter)
        {
            lock (gate)
            {
                if (waiter.Slot < 0 || !ReferenceEquals(waiters[waiter.Slot], waiter)) return;
                Volatile.Write(ref waiters[waiter.Slot], null);
                free[freeCount++] = waiter.Slot;
                waiter.Slot = -1;
            }
        }

        private void Run() => Pump(helper: false);

        // 1 while a helper thread is pumping this loop's events (see Help).
        private int helping;

        /// <summary>
        /// The loop's thread is held by one request (it waits on something only this loop could say is ready, or just
        /// runs long): a second thread takes this loop's events until the first is back, so its other connections
        /// keep being read and written. Requests it reads go to the thread pool meanwhile (see LeanServer.PoolUntil),
        /// so the helper is never held itself.
        /// </summary>
        internal void Help()
        {
            if (stopping || Interlocked.CompareExchange(ref helping, 1, 0) != 0) return;
            var thread = new Thread(() =>
            {
                try { Pump(helper: true); }
                finally { Volatile.Write(ref helping, 0); }
            }) { IsBackground = true, Name = "kscript serve loop helper" };
            thread.Start();
        }

        private void Pump(bool helper)
        {
            const int Max = 256;
            int size = EventSize;
            IntPtr events = Marshal.AllocHGlobal(Max * size);
            try
            {
                // A helper stops once the loop's own thread is free again.
                while (!stopping && (!helper || Volatile.Read(ref BusySince) != 0))
                {
                    int n = epoll_wait(epoll, events, Max, helper ? 20 : 1000);
                    if (n < 0)
                    {
                        if (Marshal.GetLastPInvokeError() == EINTR) continue;
                        return;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr at = events + i * size;
                        uint flags = (uint)Marshal.ReadInt32(at);
                        long data = Marshal.ReadInt64(at + (size == 12 ? 4 : 8));
                        int slot = (int)(data & 0xFFFFFFFF);
                        Waiter[] list = Volatile.Read(ref waiters);
                        Waiter waiter = slot < list.Length ? Volatile.Read(ref list[slot]) : null;
                        // A stale event for a slot used again since is harmless: a woken read or write just tries again.
                        if (waiter == null || waiter.Generation != (int)(data >> 32)) continue;
                        try { waiter.Ready(flags); }
                        catch (Exception ex) { Trace.WriteLine(ex); }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(events);
                if (!helper) close(epoll);
            }
        }

        // epoll_event is packed (12 bytes) on x64 and padded (16 bytes) elsewhere.
        private static int EventSize => RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 12 : 16;

        /// <summary>
        /// Adds a connection's socket to this loop, once: edge-triggered, for reading and writing both, so a wait needs
        /// no system call of its own (see <see cref="Waiter.Ready"/> for how no edge is missed).
        /// </summary>
        private void Add(Waiter waiter)
        {
            int size = EventSize;
            byte[] ev = eventBuffer ??= new byte[16];
            Array.Clear(ev);
            MemoryMarshal.Write(ev, (uint)(EPOLLIN | EPOLLOUT | EPOLLRDHUP) | EPOLLET);
            MemoryMarshal.Write(ev.AsSpan(size == 12 ? 4 : 8), ((long)waiter.Generation << 32) | (uint)waiter.Slot);
            int fd = (int)waiter.Socket.SafeHandle.DangerousGetHandle();
            if (epoll_ctl(epoll, EPOLL_CTL_ADD, fd, ev) == 0) return;
            throw new SocketException(Marshal.GetLastPInvokeError());
        }

        [ThreadStatic]
        private static byte[] eventBuffer;

        private void Remove(Waiter waiter)
        {
            try
            {
                int fd = (int)waiter.Socket.SafeHandle.DangerousGetHandle();
                epoll_ctl(epoll, EPOLL_CTL_DEL, fd, eventBuffer ??= new byte[16]);
            }
            catch (ObjectDisposedException) { }
        }

        private static int generations;

        /// <summary>
        /// A connection's socket on a loop: reads and writes are tried at once, and when the socket isn't ready the
        /// caller waits for the loop to say it is, carrying on on the loop's thread.
        /// </summary>
        internal sealed class Waiter
        {
            private readonly LeanLoop loop;
            internal readonly Socket Socket;
            internal int Slot;
            internal readonly int Generation = Interlocked.Increment(ref generations);

            private readonly Signal read = new Signal(), write = new Signal();
            private readonly object gate = new object();
            private bool added, closed;
            // Whether a read or a write is waiting for the loop; and, when none was, that the loop saw the socket become
            // ready since (edge-triggered, it won't say so again), so the next wait ends at once and tries again.
            private bool readWaiting, writeWaiting, readReady, writeReady;
            // The client has stopped sending (reads end) or the socket failed (everything ends): stays true.
            private bool readEnded, failed;
            // The last read took all the socket had (less than asked for, or nothing yet): the next one can wait
            // for the loop first, without a read that would only say there is nothing yet.
            private bool drained;

            internal Waiter(LeanLoop loop, Socket socket)
            {
                this.loop = loop;
                Socket = socket;
            }

            internal LeanLoop Loop => loop;

            /// <summary>Reads what is there; waits on the loop when nothing is yet. 0 when the client has closed.</summary>
            internal ValueTask<int> ReceiveAsync(Memory<byte> into, CancellationToken cancel)
            {
                if (Volatile.Read(ref drained) && !Volatile.Read(ref readReady) && into.Length > 0) return WaitAndReceiveAsync(into, cancel);
                int got = Socket.Receive(into.Span, SocketFlags.None, out SocketError error);
                if (error == SocketError.Success)
                {
                    Volatile.Write(ref drained, got < into.Length);
                    return new ValueTask<int>(got);
                }
                if (error != SocketError.WouldBlock) return ValueTask.FromException<int>(new SocketException((int)error));
                return WaitAndReceiveAsync(into, cancel);
            }

            private async ValueTask<int> WaitAndReceiveAsync(Memory<byte> into, CancellationToken cancel)
            {
                while (true)
                {
                    await Wait(read, EPOLLIN, cancel).ConfigureAwait(false);
                    int got = Socket.Receive(into.Span, SocketFlags.None, out SocketError error);
                    if (error == SocketError.Success)
                    {
                        Volatile.Write(ref drained, got < into.Length);
                        return got;
                    }
                    if (error != SocketError.WouldBlock) throw new SocketException((int)error);
                }
            }

            /// <summary>Sends some of <paramref name="bytes"/>, waiting on the loop while the socket's buffer is full.</summary>
            internal ValueTask<int> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel)
            {
                int sent = Socket.Send(bytes.Span, SocketFlags.None, out SocketError error);
                if (error == SocketError.Success) return new ValueTask<int>(sent);
                if (error != SocketError.WouldBlock) return ValueTask.FromException<int>(new SocketException((int)error));
                return WaitAndSendAsync(bytes, cancel);
            }

            private async ValueTask<int> WaitAndSendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancel)
            {
                while (true)
                {
                    await Wait(write, EPOLLOUT, cancel).ConfigureAwait(false);
                    int sent = Socket.Send(bytes.Span, SocketFlags.None, out SocketError error);
                    if (error == SocketError.Success) return sent;
                    if (error != SocketError.WouldBlock) throw new SocketException((int)error);
                }
            }

            private ValueTask Wait(Signal signal, int events, CancellationToken cancel)
            {
                ValueTask waiting;
                lock (gate)
                {
                    if (closed) throw new ObjectDisposedException(nameof(Socket));
                    bool reading = events == EPOLLIN;
                    // Ready since the last wait (or ended): the caller tries again at once.
                    if (failed || (reading ? readReady || readEnded : writeReady))
                    {
                        if (reading) readReady = false;
                        else writeReady = false;
                        return ValueTask.CompletedTask;
                    }
                    waiting = signal.Begin();
                    if (reading) readWaiting = true;
                    else writeWaiting = true;
                    if (!added)
                    {
                        try { loop.Add(this); }
                        catch (Exception)
                        {
                            if (reading) readWaiting = false;
                            else writeWaiting = false;
                            signal.Set(null);
                            throw;
                        }
                        added = true;
                    }
                }
                if (cancel.CanBeCanceled)
                    signal.Watch(cancel);
                return waiting;
            }

            /// <summary>
            /// On the loop's thread: the socket became ready. A read or write waiting for that is woken; otherwise it
            /// is noted, so the next wait doesn't wait for an edge that has already passed.
            /// </summary>
            internal void Ready(uint flags)
            {
                bool wakeRead = false, wakeWrite = false;
                lock (gate)
                {
                    if ((flags & (EPOLLERR | EPOLLHUP)) != 0) failed = true;
                    if ((flags & EPOLLRDHUP) != 0) readEnded = true;
                    if ((flags & EPOLLIN) != 0 || readEnded || failed)
                    {
                        if (readWaiting) { readWaiting = false; wakeRead = true; }
                        else readReady = true;
                    }
                    if ((flags & EPOLLOUT) != 0 || failed)
                    {
                        if (writeWaiting) { writeWaiting = false; wakeWrite = true; }
                        else writeReady = true;
                    }
                }
                // A wait that was cancelled meanwhile isn't woken: the readiness is kept for the next one instead.
                if (wakeRead && !read.Set(null)) lock (gate) readReady = true;
                if (wakeWrite && !write.Set(null)) lock (gate) writeReady = true;
            }

            /// <summary>The connection is closing: whatever waits on it ends with an error.</summary>
            internal void Close()
            {
                lock (gate)
                {
                    if (closed) return;
                    closed = true;
                    readWaiting = writeWaiting = false;
                    if (added) loop.Remove(this);
                }
                loop.Leave(this);
                var gone = new ObjectDisposedException(nameof(Socket));
                read.Set(gone);
                write.Set(gone);
            }
        }

        /// <summary>
        /// One wait at a time, reused: its continuation runs on whichever thread ends the wait (the loop's, usually),
        /// not queued to the thread pool.
        /// </summary>
        private sealed class Signal : IValueTaskSource
        {
            private ManualResetValueTaskSourceCore<bool> core = new ManualResetValueTaskSourceCore<bool> { RunContinuationsAsynchronously = false };
            private int waiting;
            private CancellationTokenRegistration cancelled;

            internal ValueTask Begin()
            {
                core.Reset();
                Volatile.Write(ref waiting, 1);
                return new ValueTask(this, core.Version);
            }

            internal void Watch(CancellationToken cancel)
            {
                var registration = cancel.UnsafeRegister(static (s, token) => ((Signal)s).Set(new OperationCanceledException(token)), this);
                cancelled = registration;
                // Ended already: the registration mustn't outlive this wait and cancel the next one.
                if (Volatile.Read(ref waiting) == 0) registration.Dispose();
            }

            /// <summary>Ends the wait; false when there was none (it was cancelled, say).</summary>
            internal bool Set(Exception error)
            {
                if (Interlocked.Exchange(ref waiting, 0) == 0) return false;
                cancelled.Dispose();
                cancelled = default;
                if (error != null) core.SetException(error);
                else core.SetResult(true);
                return true;
            }

            public void GetResult(short token) => core.GetResult(token);

            public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);

            public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags) =>
                core.OnCompleted(continuation, state, token, flags & ~ValueTaskSourceOnCompletedFlags.FlowExecutionContext);
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int epoll_create1(int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int epoll_ctl(int epfd, int op, int fd, byte[] ev);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        private static extern int epoll_wait(int epfd, IntPtr events, int maxevents, int timeout);
    }
}
