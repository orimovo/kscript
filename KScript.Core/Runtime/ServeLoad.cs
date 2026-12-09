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
            if (Volatile.Read(ref waited) != now) Volatile.Write(ref waited, now);
        }
    }
}
