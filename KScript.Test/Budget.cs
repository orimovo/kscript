using System.Diagnostics;
using System.Globalization;

using KScript.Metadata;
using KScript.Runtime;
using KScript.Runtime.Timing;
using KScript.Syntax;
using KScript.Syntax.Markup;

using A = KScript.Metadata.AttributeInfo;
using K = KScript.Metadata.AttributeKind;

namespace KScript.Testing
{
    /// <summary>
    /// <c>budget(runs: 2000, within: 20ms, allocates: 600) { ... }</c> inside a test: runs its body that many times,
    /// several rounds over, and fails the test when the quickest round took longer than <c>within</c> or a run
    /// allocated more than <c>allocates</c> bytes.
    /// <para>
    /// Time is judged against the machine (<see cref="MachineSpeed"/>): <c>within</c> is the time on the machine
    /// the budgets were written on, scaled by how much slower this one is right now. A round over budget is measured
    /// again, with the machine's speed measured again beside it, before the test fails, so a moment of a busy CI
    /// runner doesn't fail it. Memory needs none of that: the bytes a run allocates are the same on every machine.
    /// </para>
    /// </summary>
    internal static class Budget
    {
        /// <summary>Rounds that are timed, after one that warms up (the JIT, caches the body fills on its first run).</summary>
        internal const int Rounds = 3;

        /// <summary>Set to 1 to print what each budget measured, to choose its numbers.</summary>
        internal const string ShowVariable = KScript.Runtime.EnvironmentVariables.BudgetShow;

        internal static void Register(KScriptPackage.PackageBuilder p, string assertion)
        {
            p.Element(new ElementInfo("budget", "A performance budget inside a test: runs its body `runs` times, a few rounds over, and fails the test if the quickest round took longer than `within` or one run allocated more than `allocates` bytes. `within` is the time on the reference machine; it is scaled to how fast the machine running the test is, so a budget holds on a laptop and on a busy CI runner.", ContentKind.Statements,
                new A("runs", K.Expression, "How many times the body runs in a round (1 by default). Give enough that a round takes a millisecond or more, so the timer can see it.") { Type = "int" },
                new A("within", K.Expression, "The most time all the runs of one round may take on the reference machine, such as 20ms. Leave it out to check only memory.") { Type = Duration.TypeName },
                new A("allocates", K.Expression, "The most memory one run may allocate, in bytes. The same on every machine, so it is checked exactly.") { Type = "int" })
            {
                Context = ElementContext.Script,
                Example = "<test name=\"adding a road stays quick\">\n  <let name=\"roads\" value=\"[]\" />\n  <budget runs=\"1000\" within=\"5ms\" allocates=\"400\">\n    <do>$roads->push('A1')</do>\n  </budget>\n</test>",
            }, run => Check(run, assertion));
        }

        /// <summary>What one round of runs cost: its time and the bytes it allocated, both for the whole round.</summary>
        internal readonly record struct Cost(long Ticks, long Bytes)
        {
            public double Milliseconds => Ticks * 1000.0 / Stopwatch.Frequency;
        }

        private static bool? Check(ElementRun run, string assertion)
        {
            TestSession session = TestSession.Of(run.Host);
            if (session?.Running == null)
                throw run.Error("budget(...) goes inside a test(...), where kscript test runs it.", null, ErrorTypes.Syntax);
            int runs = run.Has("runs") ? (int)Values.ToNumber(run.Eval("runs"), "budget runs") : 1;
            if (runs < 1) throw run.Error($"runs should be 1 or more, not {runs}.", "runs", ErrorTypes.Argument);
            double? within = run.Seconds("within");
            double? allocates = run.Has("allocates") ? Values.ToNumber(run.Eval("allocates"), "budget allocates") : null;
            if (within == null && allocates == null)
                throw run.Error("budget(...) needs within: (a time, such as 20ms), allocates: (bytes per run), or both.", null, ErrorTypes.Syntax);

            // Under kscript --timings the recorder is paused while the rounds run: it would slow every call down and
            // add its own memory to each, so the budget would measure the recorder.
            TimingRecorder recorder = Timings.Recorder;
            Timings.Recorder = null;
            try
            {
                Judge(run, runs, within, allocates, assertion);
            }
            finally
            {
                Timings.Recorder = recorder;
            }
            return null;
        }

        private static void Judge(ElementRun run, int runs, double? within, double? allocates, string assertion)
        {
            // The first round warms up the JIT and whatever the body caches, and isn't counted.
            Round(run, runs);
            Cost best = Best(run, runs);
            if (Environment.GetEnvironmentVariable(ShowVariable) == "1")
                Console.Error.WriteLine($"budget at {run.Module.DisplayName}:{run.Module.PositionOf(run.Element.Span.Start).Line}: {Runs(runs)} took {Ms(best.Milliseconds)}, {Ms(best.Milliseconds / MachineSpeed.Slowdown)} on the reference machine (within: {(within is double w ? Ms(w * 1000) : "-")}); {Bytes(best.Bytes / runs)} a run (allocates: {(allocates is double a ? Values.FormatNumber(a) : "-")})");

            if (allocates is double most && best.Bytes / (double)runs > most)
                throw run.Error(Wording.Of($"Each run allocated {Bytes(best.Bytes / runs)}, over the budget of {Bytes((long)most)} (allocates: {Values.FormatNumber(most)}). {Advice("needs more memory")}"), "allocates", assertion);

            if (within is double seconds && MachineSpeed.TimeChecked)
            {
                double allowed = seconds * 1000 * MachineSpeed.Slowdown;
                if (best.Milliseconds > allowed)
                {
                    // A second look before failing: measure the machine again beside a fresh set of rounds.
                    MachineSpeed.Remeasure();
                    Cost again = Best(run, runs);
                    allowed = seconds * 1000 * MachineSpeed.Slowdown;
                    if (again.Milliseconds > allowed)
                        throw run.Error(Wording.Of(
                            $"{Runs(runs)} took {Ms(again.Milliseconds)} ({Each(again.Milliseconds, runs)}), over the budget of {Ms(allowed)} (within: {Ms(seconds * 1000)} on the reference machine, × {MachineSpeed.Slowdown.ToString("0.00", CultureInfo.InvariantCulture)} for this one). {Advice("is slower")}"),
                            "within", assertion);
                }
            }
        }

        /// <summary>The quickest of <see cref="Rounds"/> rounds, and the fewest bytes any of them allocated.</summary>
        private static Cost Best(ElementRun run, int runs)
        {
            long ticks = long.MaxValue, bytes = long.MaxValue;
            for (int i = 0; i < Rounds; i++)
            {
                Cost cost = Round(run, runs);
                ticks = Math.Min(ticks, cost.Ticks);
                bytes = Math.Min(bytes, cost.Bytes);
            }
            return new Cost(ticks, bytes);
        }

        private static Cost Round(ElementRun run, int runs)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < runs; i++) run.RunChildren();
            long ticks = Stopwatch.GetTimestamp() - start;
            return new Cost(ticks, GC.GetAllocatedBytesForCurrentThread() - bytes);
        }

        private static string Advice(string what) =>
            $"If it {what} for a good reason, raise the budget; otherwise kscript --timings on the test file shows which calls cost it.";

        private static string Runs(int runs) => runs == 1 ? "The run" : $"{runs.ToString("N0", CultureInfo.InvariantCulture)} runs";

        private static string Each(double ms, int runs) => runs == 1 ? "one run" : Ms(ms / runs) + " each";

        internal static string Ms(double ms) => ms < 1
            ? (ms * 1000).ToString("0.#", CultureInfo.InvariantCulture) + " µs"
            : ms.ToString(ms < 10 ? "0.##" : "0.#", CultureInfo.InvariantCulture) + " ms";

        internal static string Bytes(long bytes) => bytes == 1 ? "1 byte" : bytes < 10_000
            ? bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes"
            : (bytes / 1024.0).ToString("N1", CultureInfo.InvariantCulture) + " KB";
    }
}
