namespace KScript.Runtime
{
    /// <summary>Limits large requests using the managed heap ceiling, including container limits.</summary>
    public static class MemoryGuard
    {
        internal const long MiB = 1024 * 1024;
        internal static readonly long HeapLimit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        // Total bytes allocated include short-lived values already collected, even parsing
        // a site's routes on first use. Bound individual allocations more tightly.
        internal static readonly long DefaultBudget = Math.Clamp(HeapLimit, 64 * MiB, 256 * MiB);
        internal static readonly long MaxAllocation = Math.Min(HeapLimit / 4, DefaultBudget);

        // Small requests don't read GC statistics. Probe more frequently in small containers.
        public static long Every { get; set; } = Math.Clamp(HeapLimit / 128, 256 * 1024, 8 * MiB);

        public static Func<(long Load, long High)> Memory { get; set; } = () =>
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            return (info.MemoryLoadBytes, info.HighMemoryLoadThresholdBytes);
        };

        internal static KScriptException Stopped(long allocated) => new KScriptException(
            $"The server was nearly out of memory, so this request was stopped while it was still asking for more (it had allocated {allocated / MiB:N0} MB).",
            ErrorTypes.Limit);

        // A page or a script can wrap or catch this error. Preserve the signal for
        // the HTTP boundary so the worker is discarded and the reserve released.
        internal static KScriptException Exhausted(Exception ex)
        {
            if (RequestDeadline.Current is { } request)
            {
                request.OutOfMemory = true;
                request.MemoryExceeded = true;
            }
            return new KScriptException("kscript ran out of memory.", ErrorTypes.Limit, ex);
        }

        internal static bool Low()
        {
            var (load, high) = Memory();
            return high > 0 && load >= high;
        }

        // A known large allocation may not run a single interpreter step before it breaks the heap.
        internal static void Before(long bytes)
        {
            if (bytes >= 64 * 1024) RequestDeadline.Current?.CheckAllocation(bytes);
        }
    }

    public sealed partial class RequestDeadline
    {
        // AsyncLocal switches on await, thread hops and child tasks. Charge only the intervals
        // executing this request, never another request that used the thread while it waited.
        [ThreadStatic] private static long segmentStart;
        private long allocated;
        private long nextProbe = MemoryGuard.Every;
        internal long Budget { get; private init; }
        internal string MemoryReason { get; private set; }
        internal volatile bool MemoryExceeded;
        internal volatile bool OutOfMemory;
        internal long Allocated => Volatile.Read(ref allocated) +
            (current.Value == this ? GC.GetAllocatedBytesForCurrentThread() - segmentStart : 0);

        private static void SwitchRequest(AsyncLocalValueChangedArgs<RequestDeadline> change)
        {
            long now = GC.GetAllocatedBytesForCurrentThread();
            if (change.PreviousValue is { } previous)
                Interlocked.Add(ref previous.allocated, now - segmentStart);
            segmentStart = now;
        }

        internal void CheckAllocation(long pending)
        {
            long used = Allocated;
            if (pending > MemoryGuard.MaxAllocation)
            {
                MemoryReason ??= "allocation-limit";
                MemoryExceeded = true;
                throw new KScriptException($"This allocation exceeds the server's single allocation limit of {MemoryGuard.MaxAllocation:N0} bytes.", ErrorTypes.Limit);
            }
            if (MemoryExceeded || pending > Budget - used)
            {
                MemoryReason ??= "request-budget";
                MemoryExceeded = true;
                throw new KScriptException($"This request exceeded its allocation budget of {Budget:N0} bytes.", ErrorTypes.Limit);
            }
            if (used + pending < Volatile.Read(ref nextProbe)) return;
            Volatile.Write(ref nextProbe, used + MemoryGuard.Every);
            bool highLoad = MemoryGuard.Low();
            if (highLoad || pending > 0 && pending > MemoryGuard.HeapLimit - GC.GetTotalMemory(false))
            {
                MemoryReason ??= highLoad ? "system-pressure" : "heap-pressure";
                MemoryExceeded = true;
                throw MemoryGuard.Stopped(used);
            }
        }
    }
}
