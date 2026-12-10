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
        private const uint EPOLLONESHOT = 1u << 30;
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

        private void Arm(Waiter waiter, uint events, bool added)
        {
            int size = EventSize;
            byte[] ev = eventBuffer ??= new byte[16];
            Array.Clear(ev);
            MemoryMarshal.Write(ev, events | EPOLLONESHOT);
            MemoryMarshal.Write(ev.AsSpan(size == 12 ? 4 : 8), ((long)waiter.Generation << 32) | (uint)waiter.Slot);
            int fd = (int)waiter.Socket.SafeHandle.DangerousGetHandle();
            if (epoll_ctl(epoll, added ? EPOLL_CTL_MOD : EPOLL_CTL_ADD, fd, ev) == 0) return;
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
            private uint armed;

            internal Waiter(LeanLoop loop, Socket socket)
            {
                this.loop = loop;
                Socket = socket;
            }

            internal LeanLoop Loop => loop;

            /// <summary>Reads what is there; waits on the loop when nothing is yet. 0 when the client has closed.</summary>
            internal ValueTask<int> ReceiveAsync(Memory<byte> into, CancellationToken cancel)
            {
                int got = Socket.Receive(into.Span, SocketFlags.None, out SocketError error);
                if (error == SocketError.Success) return new ValueTask<int>(got);
                if (error != SocketError.WouldBlock) return ValueTask.FromException<int>(new SocketException((int)error));
                return WaitAndReceiveAsync(into, cancel);
            }

            private async ValueTask<int> WaitAndReceiveAsync(Memory<byte> into, CancellationToken cancel)
            {
                while (true)
                {
                    await Wait(read, EPOLLIN, cancel).ConfigureAwait(false);
                    int got = Socket.Receive(into.Span, SocketFlags.None, out SocketError error);
                    if (error == SocketError.Success) return got;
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
                    waiting = signal.Begin();
                    armed |= (uint)events;
                    loop.Arm(this, armed | EPOLLRDHUP, added);
                    added = true;
                }
                if (cancel.CanBeCanceled)
                    signal.Watch(cancel);
                return waiting;
            }

            /// <summary>On the loop's thread: the socket is ready for what was waited for.</summary>
            internal void Ready(uint flags)
            {
                bool wakeRead, wakeWrite;
                lock (gate)
                {
                    bool failed = (flags & (EPOLLERR | EPOLLHUP | EPOLLRDHUP)) != 0;
                    wakeRead = (armed & EPOLLIN) != 0 && ((flags & EPOLLIN) != 0 || failed);
                    wakeWrite = (armed & EPOLLOUT) != 0 && ((flags & EPOLLOUT) != 0 || failed);
                    if (wakeRead) armed &= ~(uint)EPOLLIN;
                    if (wakeWrite) armed &= ~(uint)EPOLLOUT;
                    // One-shot: whatever is still waited for is armed again.
                    if (armed != 0 && !closed)
                    {
                        try { loop.Arm(this, armed | EPOLLRDHUP, true); }
                        catch (Exception) { wakeRead |= (armed & EPOLLIN) != 0; wakeWrite |= (armed & EPOLLOUT) != 0; armed = 0; }
                    }
                }
                if (wakeRead) read.Set(null);
                if (wakeWrite) write.Set(null);
            }

            /// <summary>The connection is closing: whatever waits on it ends with an error.</summary>
            internal void Close()
            {
                lock (gate)
                {
                    if (closed) return;
                    closed = true;
                    armed = 0;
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

            internal void Set(Exception error)
            {
                if (Interlocked.Exchange(ref waiting, 0) == 0) return;
                cancelled.Dispose();
                cancelled = default;
                if (error != null) core.SetException(error);
                else core.SetResult(true);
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
