using System;
using System.Globalization;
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
        private static readonly byte[] BusyHtml = """
            <!doctype html>
            <html lang="en"><head>
            <meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>503 · Service temporarily unavailable</title>
            <style>
            body{margin:0;min-height:100vh;display:grid;place-items:center;background:#f6f8fb;color:#182238;font:1rem/1.6 system-ui,sans-serif}
            main{padding:2rem;max-width:30rem}
            strong{display:flex;align-items:center;gap:.75rem;color:#3956ae;font:600 1rem monospace;letter-spacing:.1em}
            strong:before{content:"";width:2rem;height:.2rem;background:currentColor}
            h1{margin:1rem 0;font-size:clamp(2rem,7vw,3rem);line-height:1.1;letter-spacing:-.04em}
            p{color:#475570}
            @media(prefers-color-scheme:dark){body{background:#101829;color:#f6f8fb}strong{color:#a6beff}p{color:#c1cbdf}}
            </style></head>
            <body><main><strong>503</strong><h1>Service temporarily unavailable</h1>
            <p>The server is busy. Please try again in a moment.</p></main></body></html>
            """u8.ToArray();

        // Initialize both bodies when the monitor is constructed, before any memory pressure.
        static ServerMemory() { }

        private readonly TextWriter log;
        private readonly Action restart;
        private readonly Timer timer;
        private byte[] reserve;
        private int active, ceiling = int.MaxValue, sampling, failures;
        private long lastLog = -1000, criticalSince = -1, lastCollection = -5000;
        private long retryAt;
        private volatile bool disposed;
        private volatile string admissionReason = "heap-pressure";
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
                    admissionReason = "recycling";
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
            if (cap != int.MaxValue)
                admissionReason = cooling ? "cooling-down" : heap >= limit * .70 ? "heap-pressure" : "system-pressure";
            Volatile.Write(ref ceiling, cap);
        }

        private void Exhausted(long now)
        {
            Interlocked.Exchange(ref reserve, null);
            Interlocked.Increment(ref failures);
            admissionReason = "cooling-down";
            Volatile.Write(ref retryAt, now + 1000);
            Volatile.Write(ref ceiling, 0);
        }

        internal static bool OutOfMemory(Exception error)
        {
            for (; error != null; error = error.InnerException)
                if (error is OutOfMemoryException) return true;
            return false;
        }

        // Bound even a decoded path containing whitespace or control characters.
        private static ReadOnlySpan<char> LogToken(string value, Span<char> buffer)
        {
            int length = Math.Min(value?.Length ?? 0, buffer.Length);
            for (int i = 0; i < length; i++)
                buffer[i] = char.IsWhiteSpace(value[i]) || char.IsControl(value[i]) ? '_' : value[i];
            return buffer[..length];
        }

        // Read one token without splitting quoted parameters or allocating typed headers.
        private static ReadOnlySpan<char> Take(ref ReadOnlySpan<char> input, char separator)
        {
            bool quoted = false;
            int i = 0;
            for (; i < input.Length; i++)
            {
                if (quoted && input[i] == '\\' && i + 1 < input.Length) i++;
                else if (input[i] == '"') quoted = !quoted;
                else if (!quoted && input[i] == separator) break;
            }
            var token = input[..i].Trim();
            input = i == input.Length ? default : input[(i + 1)..];
            return token;
        }

        private static bool AcceptsHtml(HttpRequest request)
        {
            foreach (string header in request.Headers.Accept)
            {
                var line = header.AsSpan();
                while (!line.IsEmpty)
                {
                    var item = Take(ref line, ',');
                    if (!Take(ref item, ';').Equals("text/html", StringComparison.OrdinalIgnoreCase)) continue;
                    bool accepted = true;
                    while (!item.IsEmpty)
                    {
                        var parameter = Take(ref item, ';');
                        if (!Take(ref parameter, '=').Equals("q", StringComparison.OrdinalIgnoreCase)) continue;
                        accepted = double.TryParse(parameter.Trim(), NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out double quality) && quality is > 0 and <= 1;
                        break;
                    }
                    if (accepted) return true;
                }
            }
            return false;
        }

        internal Task Reject(HttpContext http, RequestDeadline request = null, bool exhausted = false)
        {
            long now = Environment.TickCount64;
            if (exhausted) Exhausted(now);
            long last = Volatile.Read(ref lastLog);
            if (log != null && now - last >= 1000 && Interlocked.CompareExchange(ref lastLog, now, last) == last)
            {
                try
                {
                    string reason = exhausted ? "out of memory" : request == null ? "busy" : "request memory limit";
                    string cause = exhausted ? "out-of-memory" : request == null ? admissionReason : request.MemoryReason ?? "request-budget";
                    var method = LogToken(http.Request.Method, stackalloc char[32]);
                    var path = LogToken(http.Request.Path.Value, stackalloc char[256]);
                    Write($"cause={cause} 503 {reason}: {method} {path} allocated={request?.Allocated ?? 0} budget={request?.Budget ?? 0} heap={GC.GetTotalMemory(false)} limit={MemoryGuard.HeapLimit} active={Active}");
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
            http.Response.Headers.Vary = "Accept";
            bool html = AcceptsHtml(http.Request);
            byte[] body = html ? BusyHtml : Busy;
            http.Response.ContentType = html ? "text/html; charset=utf-8" : "text/plain; charset=utf-8";
            http.Response.ContentLength = body.Length;
            return HttpMethods.IsHead(http.Request.Method) ? Task.CompletedTask : http.Response.Body.WriteAsync(body).AsTask();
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
