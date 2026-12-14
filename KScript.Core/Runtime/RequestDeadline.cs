namespace KScript.Runtime
{
    /// <summary>
    /// How long the request being answered may run (http.timeout): kscript serve starts one per request, and the
    /// interpreters that answer it (routes, controllers, pages, live blocks) stop when it runs out, whatever they are
    /// waiting on, so slow requests can't pile up and hold the server's threads. It flows to the threads scripts run
    /// on, as the request does.
    /// </summary>
    public sealed partial class RequestDeadline : IDisposable
    {
        private static readonly AsyncLocal<RequestDeadline> current = new AsyncLocal<RequestDeadline>(SwitchRequest);

        // Linked to the visitor going away, or null when nothing can tell (then the shared timer's token is the token).
        private readonly CancellationTokenSource source;

        private readonly CancellationToken aborted;

        private readonly CancellationToken timeUp;

        private RequestDeadline(TimeSpan limit, CancellationToken aborted)
        {
            Limit = limit;
            this.aborted = aborted;
            if (limit <= TimeSpan.Zero) return;
            timeUp = Shared.For(limit);
            if (aborted.CanBeCanceled) source = CancellationTokenSource.CreateLinkedTokenSource(aborted, timeUp);
        }

        /// <summary>
        /// One timer for every request started within a short while of each other (a sixteenth of the limit, at most
        /// 100 ms), set to go off when the last of them may run no more: a timer each would cost a request more than
        /// a small page does. A request may run up to that while longer than its limit, never less.
        /// </summary>
        private sealed class Shared
        {
            internal const int MaxDelayMs = 100;
            // One a thread: every request's deadline links to its timer's token, and requests on all the threads linking
            // to one token wait on one another for its lock.
            [ThreadStatic] private static Shared latest;

            private readonly TimeSpan limit;
            private readonly long openUntil;
            private readonly CancellationTokenSource source;

            private Shared(TimeSpan limit, long now, long width)
            {
                this.limit = limit;
                openUntil = now + width;
                source = new CancellationTokenSource(limit + TimeSpan.FromMilliseconds(width));
            }

            public static CancellationToken For(TimeSpan limit)
            {
                long now = Environment.TickCount64;
                Shared shared = latest;
                if (shared == null || shared.limit != limit || now >= shared.openUntil)
                {
                    long width = Math.Clamp((long)limit.TotalMilliseconds / 16, 1, MaxDelayMs);
                    shared = new Shared(limit, now, width);
                    latest = shared;
                }
                return shared.source.Token;
            }
        }

        // Reuse a shorter request deadline only when its cancellation reaches this
        // exact operation. Include the full shared timer window in the comparison.
        internal bool Covers(CancellationToken token, TimeSpan timeout) =>
            !disposed && token == Token && timeout - Limit >= TimeSpan.FromMilliseconds(Shared.MaxDelayMs);

        /// <summary>How long the request may run.</summary>
        public TimeSpan Limit { get; }

        /// <summary>Cancelled when the time runs out or the visitor goes away.</summary>
        public CancellationToken Token => source?.Token ?? (timeUp.CanBeCanceled ? timeUp : aborted);

        /// <summary>
        /// True once the time has run out, unless the visitor has gone away: then nobody waits for the answer. Read
        /// rather than set by a callback, which every request would pay for.
        /// </summary>
        public bool Expired => timeUp.IsCancellationRequested && !aborted.IsCancellationRequested;

        /// <summary>The deadline of the request this code is answering, or null outside one (or with no limit).</summary>
        public static RequestDeadline Current => current.Value is { disposed: false } deadline ? deadline : null;

        /// <summary>Starts the deadline for a request; null <paramref name="limit"/> means none. Dispose it when the request ends.</summary>
        public static RequestDeadline Start(TimeSpan? limit, CancellationToken aborted)
        {
            if (limit is not TimeSpan time || time <= TimeSpan.Zero) return null;
            return StartRequest(time, aborted, MemoryGuard.DefaultBudget);
        }

        // Even a site that explicitly disables timeouts has a request memory budget.
        internal static RequestDeadline StartRequest(TimeSpan? limit, CancellationToken aborted, long budget)
        {
            var deadline = new RequestDeadline(limit ?? TimeSpan.Zero, aborted) { Budget = budget };
            current.Value = deadline;
            return deadline;
        }

        /// <summary>
        /// The token an interpreter answering this request stops on: the deadline's (which includes the visitor going
        /// away), else <paramref name="fallback"/>.
        /// </summary>
        public static CancellationToken TokenOr(CancellationToken fallback) => Current?.Token ?? fallback;

        /// <summary>The message for a request that ran out of time.</summary>
        public string Message => $"The request took longer than {Limit.TotalSeconds:0.#} seconds (http.timeout), so it was stopped.";

        // Set by Dispose: the deadline is then no one's (see Current). Clearing the flowing value instead cost as much
        // as the rest of a small request's bookkeeping, and a request's async method drops it when it returns anyway.
        private volatile bool disposed;

        public void Dispose()
        {
            disposed = true;
            source?.Dispose();
        }
    }
}
