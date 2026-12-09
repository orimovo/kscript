namespace KScript.Runtime
{
    /// <summary>
    /// Keeps one request from taking a server down by running it out of memory. Each request's interpreter looks at
    /// how much its thread has allocated every 1,024 steps, which costs a few nanoseconds. Each time the request has
    /// allocated another 64 MB, it looks at how full memory was at the last garbage collection: when the machine (or the
    /// container's memory limit) is above the collector's high-load mark, 90% by default, the request still asking for
    /// more is stopped with a Limit error, and what it held is freed, instead of the system ending the whole server.
    /// </summary>
    public static class MemoryGuard
    {
        /// <summary>How much a request allocates between looks at the machine's memory.</summary>
        public static long Every { get; set; } = 64L * 1024 * 1024;

        /// <summary>
        /// The memory in use at the last collection and the high-load mark, in bytes. Tests replace it, to make a server
        /// that is running out of memory without one.
        /// </summary>
        public static Func<(long Load, long High)> Memory { get; set; } = () =>
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            return (info.MemoryLoadBytes, info.HighMemoryLoadThresholdBytes);
        };

        /// <summary>The error for a request stopped because memory ran low, having allocated <paramref name="allocated"/> bytes.</summary>
        internal static KScriptException Stopped(long allocated) => new KScriptException(
            $"The server was nearly out of memory, so this request was stopped while it was still asking for more (it had allocated {allocated / (1024 * 1024):N0} MB).",
            ErrorTypes.Limit);

        /// <summary>True when memory was above the high-load mark at the last collection.</summary>
        internal static bool Low()
        {
            var (load, high) = Memory();
            return high > 0 && load >= high;
        }
    }
}
