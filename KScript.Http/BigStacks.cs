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

        /// <summary>How long a spare thread waits for work before it ends.</summary>
        private static readonly TimeSpan Linger = TimeSpan.FromSeconds(30);

        private static readonly BlockingCollection<Action> Work = new(new ConcurrentQueue<Action>());
        private static int idle;

        /// <summary>Runs <paramref name="work"/> on a big-stack thread and waits for it, throwing what it threw.</summary>
        internal static void Run(Action work) => RunAsync(work).GetAwaiter().GetResult();

        /// <summary>Runs <paramref name="work"/> on a big-stack thread; the task ends when it has, with what it threw.</summary>
        internal static Task RunAsync(Action work)
        {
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
            // Every thread is busy (or there are none yet): add one, so a request never waits for another to finish.
            if (Interlocked.Decrement(ref idle) < 0)
            {
                Interlocked.Increment(ref idle);
                Start();
            }
            return done.Task;
        }

        private static void Start()
        {
            var thread = new Thread(Serve, StackSize) { IsBackground = true, Name = "kscript request" };
            thread.Start();
        }

        private static void Serve()
        {
            while (true)
            {
                if (!Work.TryTake(out Action next, Linger))
                {
                    // Nothing to do for a while: end, unless work arrived just now and is counting on this thread.
                    if (Interlocked.Decrement(ref idle) >= 0) return;
                    Interlocked.Increment(ref idle);
                    continue;
                }
                next();
                Interlocked.Increment(ref idle);
            }
        }
    }
}
