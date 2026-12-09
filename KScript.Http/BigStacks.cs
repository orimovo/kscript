using System.Collections.Concurrent;

namespace KScript.Http
{
    /// <summary>
    /// Threads with a large stack that run requests, so deep recursion in a controller reaches MaxCallDepth instead of
    /// crashing. They are kept and reused: starting a thread for every request cost more than most requests do. A
    /// thread is added whenever every one is busy (a request waiting on a database or a sleep holds its thread), and one
    /// that has had nothing to do for a while ends.
    /// </summary>
    internal static class BigStacks
    {
        internal const int StackSize = 64 * 1024 * 1024;

        /// <summary>
        /// Whether the thread pool's threads have stacks as big as these (System.Threading.DefaultStackSize in the
        /// program's runtime configuration, as KScriptApp sets it): then work runs where it is, with no hop to another
        /// thread and back.
        /// </summary>
        internal static readonly bool PoolStacksBig = Environment.GetEnvironmentVariable("KSCRIPT_BIG_STACK_THREADS") != "1"
            && AppContext.GetData("System.Threading.DefaultStackSize") is { } size && long.TryParse(size.ToString(), out long bytes) && bytes >= StackSize;

        /// <summary>How long a spare thread waits for work before it ends.</summary>
        private static readonly TimeSpan Linger = TimeSpan.FromSeconds(30);

        private static readonly BlockingCollection<Action> Work = new(new ConcurrentQueue<Action>());
        private static int idle;

        /// <summary>Runs <paramref name="work"/> on a big-stack thread and waits for it, throwing what it threw.</summary>
        internal static void Run(Action work) => RunAsync(work).GetAwaiter().GetResult();

        /// <summary>Runs <paramref name="work"/> on a big-stack thread; the task ends when it has, with what it threw.</summary>
        internal static Task RunAsync(Action work)
        {
            if (PoolStacksBig)
            {
                try
                {
                    work();
                    return Task.CompletedTask;
                }
                catch (Exception ex)
                {
                    return Task.FromException(ex);
                }
            }
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The caller's async-local values (the request's deadline, what a dependency trace is recording) go with
            // the work, as they did to a thread started for it.
            ExecutionContext context = ExecutionContext.Capture();
            Action run = () =>
            {
                try
                {
                    work();
                    done.SetResult();
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            };
            Work.Add(context == null ? run : () => ExecutionContext.Run(context, _ => run(), null));
            if (Interlocked.Decrement(ref idle) < 0)
            {
                // Every thread is busy. Up to two a core, add one at once. Past that the request waits its turn: more
                // threads than cores only share the cores, which makes every request slower and keeps a warm worker
                // (and its memory) for each. The watch below still adds threads when the busy ones are only waiting
                // (on a database or a sleep), so a request is never held up by those.
                if (Volatile.Read(ref threads) < Busy) StartOwed();
                else Watch(); // the count stays one short until a thread finishes and takes the work
            }
            return done.Task;
        }

        /// <summary>How many threads run requests before more wait for one: two a core.</summary>
        internal static int Busy = Math.Max(4, Environment.ProcessorCount * 2);

        private static int threads;
        private static long finished;
        private static Timer watch;
        private static long finishedAtLastLook = -1;

        /// <summary>Starts a thread for work that took an idle thread the count didn't have.</summary>
        private static void StartOwed()
        {
            Interlocked.Increment(ref idle);
            Start();
        }

        private static void Start()
        {
            Interlocked.Increment(ref threads);
            var thread = new Thread(Serve, StackSize) { IsBackground = true, Name = "kscript request" };
            thread.Start();
        }

        /// <summary>
        /// While requests wait, looks every few milliseconds: if none finished since the last look, every thread is
        /// stuck waiting on something, so one more starts.
        /// </summary>
        private static void Watch()
        {
            if (Volatile.Read(ref watch) != null) return;
            var timer = new Timer(_ => Look(), null, Timeout.Infinite, Timeout.Infinite);
            if (Interlocked.CompareExchange(ref watch, timer, null) != null)
            {
                timer.Dispose();
                return;
            }
            finishedAtLastLook = Interlocked.Read(ref finished);
            timer.Change(5, 5);
        }

        private static void Look()
        {
            long now = Interlocked.Read(ref finished);
            if (Work.Count == 0)
            {
                Interlocked.Exchange(ref watch, null)?.Dispose();
                // Work added just as the watch stopped starts it again.
                if (Work.Count > 0) Watch();
                return;
            }
            if (now == finishedAtLastLook) StartOwed();
            finishedAtLastLook = now;
        }

        private static void Serve()
        {
            while (true)
            {
                if (!Work.TryTake(out Action next, Linger))
                {
                    // Nothing to do for a while: end, unless work arrived just now and is counting on this thread.
                    if (Interlocked.Decrement(ref idle) >= 0)
                    {
                        Interlocked.Decrement(ref threads);
                        return;
                    }
                    Interlocked.Increment(ref idle);
                    continue;
                }
                next();
                Interlocked.Increment(ref finished);
                Interlocked.Increment(ref idle);
            }
        }
    }
}
