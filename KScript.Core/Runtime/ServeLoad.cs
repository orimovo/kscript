using System.Threading;

namespace KScript.Runtime
{
    /// <summary>
    /// Tells kscript serve that a request is waiting on something outside the process (a database server, another
    /// site, a model). Its event loops answer quick requests on the thread that read them, and a request that waits
    /// would hold up the others on that loop, so for a second after a wait, requests are answered on the thread pool.
    /// </summary>
    public static class ServeLoad
    {
        private static long waited;

        /// <summary>When (Environment.TickCount64) a request last waited on something outside the process.</summary>
        public static long LastWait => Volatile.Read(ref waited);

        /// <summary>A request is about to wait on something outside the process.</summary>
        public static void Waiting()
        {
            long now = System.Environment.TickCount64;
            // Written at most once a millisecond: many threads waiting at once don't fight over the one value.
            if (Volatile.Read(ref waited) == now) return;
            Volatile.Write(ref waited, now);
            Blocking?.Invoke();
        }

        private static event Action Blocking;

        /// <summary>For a production server using the runtime defaults, allow more workers during synchronous I/O.</summary>
        public static IDisposable AllowBlockingWorkers(int minimum)
        {
            ThreadPool.GetMinThreads(out int workers, out _);
            ThreadPool.GetMaxThreads(out int maximum, out _);
            int target = Math.Min(minimum, maximum);
            if (workers != Environment.ProcessorCount || workers >= target
                || AppContext.GetData("System.Threading.ThreadPool.MinThreads") != null) return null;
            return new BlockingWorkers(workers, target);
        }

        // The worker about to block must be able to ask for help itself. A
        // periodic pool callback could be queued behind all the blocked work.
        private sealed class BlockingWorkers : IDisposable
        {
            private readonly int original, target;
            private readonly object gate = new();
            private readonly Timer timer;
            private bool raised, disposed;

            internal BlockingWorkers(int original, int target)
            {
                this.original = original;
                this.target = target;
                timer = new Timer(Release, null, Timeout.Infinite, Timeout.Infinite);
                Blocking += Raise;
            }

            private void Raise()
            {
                lock (gate)
                {
                    if (disposed || raised) return;
                    ThreadPool.GetMinThreads(out int current, out int io);
                    if (current != original || !ThreadPool.SetMinThreads(target, io)) return;
                    raised = true;
                    timer.Change(1000, Timeout.Infinite);
                }
            }

            private void Release(object state)
            {
                lock (gate)
                {
                    if (disposed || !raised) return;
                    long remaining = 1000 - (Environment.TickCount64 - LastWait);
                    if (remaining > 0) timer.Change(remaining, Timeout.Infinite);
                    else Restore();
                }
            }

            private void Restore()
            {
                ThreadPool.GetMinThreads(out int current, out int io);
                if (current == target) ThreadPool.SetMinThreads(original, io);
                raised = false;
            }

            public void Dispose()
            {
                Blocking -= Raise;
                lock (gate)
                {
                    disposed = true;
                    timer.Dispose();
                    if (raised) Restore();
                }
            }
        }
    }
}
