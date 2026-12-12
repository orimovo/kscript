using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using KScript.Runtime;
using Microsoft.AspNetCore.Http;

namespace KScript.Pages
{
    // One monitor per server. Keep GC queries, collection and recovery off the normal request path.
    internal sealed class ServerMemory : IDisposable
    {
        private static readonly byte[] Busy = "Service temporarily unavailable. Please retry shortly.\n"u8.ToArray();
        private readonly TextWriter log;
        private readonly Action restart;
        private readonly Timer timer;
        private byte[] reserve;
        private int active, ceiling = int.MaxValue, sampling, failures;
        private long lastLog = -1000, criticalSince = -1, lastCollection = -5000;
        private long retryAt;
        private volatile bool disposed;
        internal bool Recycling { get; private set; }
        internal int Active => Volatile.Read(ref active);

        internal ServerMemory(TextWriter log, Action restart, bool monitor = true)
        {
            this.log = log;
            this.restart = restart;
            reserve = Reserve();
            if (monitor) timer = new Timer(Sample, null, 200, 200);
        }

        // Touch the pages now, before we need space to finish a response.
        private static byte[] Reserve()
        {
            var bytes = new byte[512 * 1024];
            Array.Fill(bytes, (byte)1);
            return bytes;
        }

        internal bool Enter()
        {
            if (Interlocked.Increment(ref active) <= Volatile.Read(ref ceiling)) return true;
            Leave();
            return false;
        }

        internal void Leave() => Interlocked.Decrement(ref active);

        private void Sample(object state)
        {
            if (Interlocked.Exchange(ref sampling, 1) != 0) return;
            try
            {
                long now = Environment.TickCount64;
                long heap = GC.GetTotalMemory(false);
                long limit = MemoryGuard.HeapLimit;
                // A burst can leave unreachable objects filling the heap. At zero admission
                // nothing else would allocate enough to trigger a collection and reopen it.
                if ((heap >= limit * .90 || Volatile.Read(ref failures) != 0) && now - lastCollection >= 5000)
                {
                    lastCollection = now;
                    Interlocked.Exchange(ref reserve, null);
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                    heap = GC.GetTotalMemory(false);
                }
                Update(now, heap, limit, MemoryGuard.Low());
            }
            catch (OutOfMemoryException) { Exhausted(Environment.TickCount64); }
            finally { Volatile.Write(ref sampling, 0); }
        }

        internal void Update(long now, long heap, long limit, bool highLoad)
        {
            if (disposed || Recycling) return;
            bool critical = heap >= limit * .92 || Volatile.Read(ref failures) >= 3;
            if (critical)
            {
                if (criticalSince < 0) criticalSince = now;
                if (restart != null && now - criticalSince >= 30_000)
                {
                    Recycling = true;
                    Volatile.Write(ref ceiling, 0);
                    try { Write("Persistent memory pressure. Recycling the supervised server."); }
                    finally { restart(); }
                    return;
                }
            }
            else criticalSince = -1;

            bool cooling = now < Volatile.Read(ref retryAt);
            if (!cooling && heap < limit * .80)
            {
                Interlocked.Exchange(ref failures, 0);
                reserve ??= Reserve();
            }
            // Leave room for in-flight work. At high system load still allow a small
            // request through when our own heap is healthy (GC load can be stale).
            int cap = cooling || heap >= limit * .92 ? 0
                : heap >= limit * .85 ? 1
                : highLoad || heap >= limit * .70 ? (int)Math.Clamp((limit - heap) / (8 * MemoryGuard.MiB), 1, 16)
                : int.MaxValue;
            Volatile.Write(ref ceiling, cap);
        }

        private void Exhausted(long now)
        {
            Interlocked.Exchange(ref reserve, null);
            Interlocked.Increment(ref failures);
            Volatile.Write(ref retryAt, now + 1000);
            Volatile.Write(ref ceiling, 0);
        }

        internal static bool OutOfMemory(Exception error)
        {
            for (; error != null; error = error.InnerException)
                if (error is OutOfMemoryException) return true;
            return false;
        }

        internal Task Reject(HttpContext http, RequestDeadline request = null, bool exhausted = false)
        {
            long now = Environment.TickCount64;
            if (exhausted) Exhausted(now);
            long last = Volatile.Read(ref lastLog);
            if (now - last >= 1000 && Interlocked.CompareExchange(ref lastLog, now, last) == last)
            {
                try
                {
                    string reason = exhausted ? "out of memory" : request == null ? "busy" : "request memory limit";
                    Write($"503 {reason}: {http.Request.Method} {http.Request.Path} allocated={request?.Allocated ?? 0} budget={request?.Budget ?? 0} heap={GC.GetTotalMemory(false)} limit={MemoryGuard.HeapLimit} active={Active}");
                }
                catch (OutOfMemoryException) { Exhausted(now); }
            }

            if (http.Response.HasStarted)
            {
                http.Abort();
                return Task.CompletedTask;
            }
            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = "1";
            http.Response.Headers.CacheControl = "no-store";
            http.Response.ContentType = "text/plain; charset=utf-8";
            http.Response.ContentLength = Busy.Length;
            return HttpMethods.IsHead(http.Request.Method) ? Task.CompletedTask : http.Response.Body.WriteAsync(Busy).AsTask();
        }

        private void Write(string message)
        {
            try { log?.WriteLine(message); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            disposed = true;
            timer?.Dispose();
        }
    }
}
