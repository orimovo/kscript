using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace KScript.Runtime.Timing
{
    /// <summary>
    /// How fast this machine is right now, against the machine the performance budgets were written on, so one budget
    /// holds on a laptop and on a busy CI runner. It times a fixed piece of C# work that does what the interpreter spends
    /// its time on (boxing numbers, map lookups, building text, lists, calls through an interface), and divides by how
    /// long that took on the reference machine. A budget of 10 ms on a machine that comes out 2.5 times slower allows
    /// 25 ms.
    /// <para>
    /// The work is plain C# on purpose: if it were KScript, a slower interpreter would make the machine look slower
    /// too, and the budgets would stretch to hide exactly the slowdowns they are there to catch.
    /// </para>
    /// </summary>
    public static class MachineSpeed
    {
        /// <summary>
        /// The quickest time of <see cref="Work"/> on the reference machine (a 4-core Linux cloud container, .NET 10,
        /// Release build), in microseconds. Change it only together with every budget, since they were measured with it.
        /// </summary>
        public const double ReferenceMicroseconds = 11500;

        /// <summary>Set to a number (such as 1.5) to use it as the slowdown instead of measuring; "off" turns time budgets off.</summary>
        public const string Variable = "KSCRIPT_PERF_SCALE";

        private static readonly object Gate = new object();
        private static double? measured;

        /// <summary>True unless <see cref="Variable"/> is "off": time budgets are checked.</summary>
        public static bool TimeChecked => !string.Equals(Environment.GetEnvironmentVariable(Variable), "off", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// How many times slower than the reference machine this one is (below 1 when faster). Measured once per
        /// process; <see cref="Remeasure"/> measures again, for a second look before a budget fails.
        /// </summary>
        public static double Slowdown
        {
            get
            {
                if (double.TryParse(Environment.GetEnvironmentVariable(Variable), NumberStyles.Float, CultureInfo.InvariantCulture, out double given) && given > 0) return given;
                lock (Gate) return measured ??= Measure();
            }
        }

        /// <summary>Measures the slowdown again (the machine may have been busier a moment ago) and keeps the new value.</summary>
        public static double Remeasure()
        {
            double again = Measure();
            lock (Gate) measured = again;
            return Slowdown;
        }

        /// <summary>The slowdown, measured now: the quickest of several runs of <see cref="Work"/>, after three to warm up.</summary>
        public static double Measure(int runs = 7)
        {
            for (int i = 0; i < 3; i++) Work();
            long best = long.MaxValue;
            for (int i = 0; i < runs; i++)
            {
                long start = Stopwatch.GetTimestamp();
                Work();
                best = Math.Min(best, Stopwatch.GetTimestamp() - start);
            }
            double micros = best * 1_000_000.0 / Stopwatch.Frequency;
            // A machine can't be infinitely fast or slow; a value outside this says the timer was off.
            return Math.Clamp(micros / ReferenceMicroseconds, 0.1, 50);
        }

        private interface IStep
        {
            object Next(object value);
        }

        private sealed class Add : IStep
        {
            public object Next(object value) => (double)value + 1;
        }

        private sealed class Half : IStep
        {
            public object Next(object value) => (double)value / 2;
        }

        /// <summary>
        /// The fixed work that is timed. Its result is returned so it can't be optimised away. It is compiled fully
        /// optimised from its first run, so its time doesn't depend on how far .NET's tiered JIT has got.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static double Work()
        {
            var map = new Dictionary<string, object>(StringComparer.Ordinal);
            var list = new List<object>();
            var text = new StringBuilder();
            IStep[] steps = { new Add(), new Half() };
            double total = 0;
            for (int i = 0; i < 60_000; i++)
            {
                string key = "key" + (i % 499).ToString(CultureInfo.InvariantCulture);
                object value = map.TryGetValue(key, out object found) ? steps[i & 1].Next(found) : (object)(double)i;
                map[key] = value;
                list.Add(value);
                if (i % 50 == 0) text.Clear();
                text.Append(key).Append(',');
                total += (double)list[i / 2] + text.Length;
            }
            list.Sort((a, b) => ((double)a).CompareTo((double)b));
            return total + (double)list[list.Count / 2];
        }
    }
}
