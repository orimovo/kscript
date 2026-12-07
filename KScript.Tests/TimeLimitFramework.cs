using System.Globalization;
using System.Reflection;

using Xunit.Abstractions;
using Xunit.Sdk;

namespace KScript.Tests;

/// <summary>
/// xUnit's own framework, with a time limit on each test when <see cref="Variable"/> is set to a number of
/// milliseconds: a test that passes but took longer fails, and says its time and the limit. With the variable unset
/// tests run exactly as they do without this class. A test that has to be slow says so with
/// <c>[Trait("Speed", "Slow")]</c> on it or on its class, and the limit leaves it alone.
/// <para>
/// With a limit, every <see cref="ITestWarmUp"/> in the test assembly runs first, untimed: the first test to reach code
/// the process hasn't run yet pays for compiling it (the JIT, the catalog), which is a second for whichever test
/// happens to come first, and isn't that test's time.
/// </para>
/// <para>
/// A test over the limit runs again, one such test at a time, and only the second time counts: a shared machine
/// running many tests at once can hold one up for a moment, which isn't the test's time either. A test that is slow
/// is slow both times.
/// </para>
/// <para>
/// With <see cref="TimesVariable"/> set to a folder, every test's result and time is also written there, one line per
/// test in <c>&lt;assembly&gt;.tsv</c>, limit or not, and each failure in full in <c>&lt;assembly&gt;.failures.jsonl</c>.
/// CI logs only the failures, reads the slow tests from these, and lists the failures in the job summary.
/// </para>
/// <para>
/// With or without a limit, a test class gives up its thread between test cases. Otherwise a class of synchronous tests
/// keeps its thread until its last test, and work queued for those threads (an async test's next step, a debug
/// adapter's answer) waits behind whole classes: 30 seconds and more on a busy CI runner, where the thread pool adds
/// no threads while the CPU is full.
/// </para>
/// </summary>
public sealed class TimeLimitFramework : XunitTestFramework
{
    public const string Variable = "KSCRIPT_TEST_TIME_LIMIT_MS";
    public const string SpeedTrait = "Speed";
    public const string Slow = "Slow";

    /// <summary>A folder to write each test's result and time to (see <see cref="TimesSink"/>).</summary>
    public const string TimesVariable = "KSCRIPT_TEST_TIMES_DIR";

    public TimeLimitFramework(IMessageSink messageSink) : base(messageSink)
    {
    }

    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    /// <summary>The limit in seconds that <paramref name="value"/> (the variable's text) asks for, or null for none.</summary>
    internal static decimal? Limit(string value) =>
        decimal.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal milliseconds) && milliseconds > 0 ? milliseconds / 1000m : null;

    /// <summary>Whether a test that took <paramref name="seconds"/> breaks the limit: it took longer, and isn't marked slow.</summary>
    internal static bool Breaks(decimal seconds, decimal limit, IReadOnlyDictionary<string, List<string>> traits) =>
        seconds > limit && !(traits != null && traits.TryGetValue(SpeedTrait, out List<string> speeds) && speeds.Contains(Slow, StringComparer.OrdinalIgnoreCase));

    private sealed class Executor : XunitTestFrameworkExecutor
    {
        public Executor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
            : base(assemblyName, sourceInformationProvider, diagnosticMessageSink)
        {
        }

        protected override void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            string times = Environment.GetEnvironmentVariable(TimesVariable);
            if (!string.IsNullOrEmpty(times)) executionMessageSink = new TimesSink(executionMessageSink, times, AssemblyInfo.Name);
            decimal? limit = Limit(Environment.GetEnvironmentVariable(Variable));
            if (limit is decimal set)
            {
                WarmUp(((IReflectionAssemblyInfo)AssemblyInfo).Assembly);
                executionMessageSink = new LimitSink(executionMessageSink, set);
            }
            RunTimed(testCases, executionMessageSink, executionOptions, limit);
        }

        // As XunitTestFrameworkExecutor.RunTestCases, with a runner that yields between tests and, with a limit, times
        // each test twice when it has to.
        private async void RunTimed(IEnumerable<IXunitTestCase> testCases, IMessageSink sink, ITestFrameworkExecutionOptions executionOptions, decimal? limit)
        {
            using var runner = new TimedAssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, sink, executionOptions, limit);
            await runner.RunAsync();
        }

        /// <summary>Runs every warm-up of the assembly side by side. One that fails leaves its tests to find out why.</summary>
        private void WarmUp(Assembly assembly)
        {
            Type[] warmUps = assembly.GetTypes().Where(t => typeof(ITestWarmUp).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null).ToArray();
            Parallel.ForEach(warmUps, type =>
            {
                try
                {
                    ((ITestWarmUp)Activator.CreateInstance(type)).Run();
                }
                catch (Exception e)
                {
                    DiagnosticMessageSink.OnMessage(new DiagnosticMessage($"Warm-up {type.Name} failed: {e.Message}"));
                }
            });
        }
    }

    private sealed class TimedAssemblyRunner : XunitTestAssemblyRunner
    {
        private readonly decimal? limit;

        public TimedAssemblyRunner(ITestAssembly assembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageSink sink, ITestFrameworkExecutionOptions options, decimal? limit)
            : base(assembly, testCases, diagnostics, sink, options) => this.limit = limit;

        protected override Task<RunSummary> RunTestCollectionAsync(IMessageBus messageBus, ITestCollection testCollection, IEnumerable<IXunitTestCase> testCases, CancellationTokenSource cancellationTokenSource) =>
            new TimedCollectionRunner(testCollection, testCases, DiagnosticMessageSink, messageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), cancellationTokenSource, limit).RunAsync();
    }

    private sealed class TimedCollectionRunner : XunitTestCollectionRunner
    {
        private readonly IMessageSink diagnostics;
        private readonly decimal? limit;

        public TimedCollectionRunner(ITestCollection collection, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer, ExceptionAggregator aggregator, CancellationTokenSource cancellation, decimal? limit)
            : base(collection, testCases, diagnostics, bus, orderer, aggregator, cancellation)
        {
            this.diagnostics = diagnostics;
            this.limit = limit;
        }

        protected override Task<RunSummary> RunTestClassAsync(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> testCases) =>
            new TimedClassRunner(testClass, @class, testCases, diagnostics, MessageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), CancellationTokenSource, CollectionFixtureMappings, limit).RunAsync();
    }

    private sealed class TimedClassRunner : XunitTestClassRunner
    {
        private readonly IMessageSink diagnostics;
        private readonly decimal? limit;

        public TimedClassRunner(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer, ExceptionAggregator aggregator, CancellationTokenSource cancellation, IDictionary<Type, object> collectionFixtures, decimal? limit)
            : base(testClass, @class, testCases, diagnostics, bus, orderer, aggregator, cancellation, collectionFixtures)
        {
            this.diagnostics = diagnostics;
            this.limit = limit;
        }

        protected override Task<RunSummary> RunTestMethodAsync(ITestMethod testMethod, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> testCases, object[] constructorArguments) =>
            new TimedMethodRunner(testMethod, Class, method, testCases, diagnostics, MessageBus, new ExceptionAggregator(Aggregator), CancellationTokenSource, constructorArguments, limit).RunAsync();
    }

    private sealed class TimedMethodRunner : XunitTestMethodRunner
    {
        /// <summary>One second timing at a time, so the tests timed again don't hold each other up.</summary>
        private static readonly SemaphoreSlim Again = new SemaphoreSlim(1);

        private readonly IMessageSink diagnostics;
        private readonly object[] constructorArguments;
        private readonly decimal? limit;

        public TimedMethodRunner(ITestMethod testMethod, IReflectionTypeInfo @class, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageBus bus, ExceptionAggregator aggregator, CancellationTokenSource cancellation, object[] constructorArguments, decimal? limit)
            : base(testMethod, @class, method, testCases, diagnostics, bus, aggregator, cancellation, constructorArguments)
        {
            this.diagnostics = diagnostics;
            this.constructorArguments = constructorArguments;
            this.limit = limit;
        }

        protected override async Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
        {
            // Lets the thread go before each test, so work queued behind this class gets a turn (see the class summary).
            await Task.Yield();
            if (limit is not decimal set) return await base.RunTestCaseAsync(testCase);
            var first = new HeldMessages();
            RunSummary summary = await testCase.RunAsync(diagnostics, first, constructorArguments, new ExceptionAggregator(Aggregator), CancellationTokenSource);
            HeldMessages kept = first;
            if (first.OverLimit(set) && !CancellationTokenSource.IsCancellationRequested)
            {
                await Again.WaitAsync();
                try
                {
                    var second = new HeldMessages();
                    summary = await testCase.RunAsync(diagnostics, second, constructorArguments, new ExceptionAggregator(Aggregator), CancellationTokenSource);
                    kept = second;
                }
                finally
                {
                    Again.Release();
                }
            }
            foreach (IMessageSinkMessage message in kept.Messages)
            {
                if (!MessageBus.QueueMessage(message)) CancellationTokenSource.Cancel();
            }
            return summary;
        }
    }

    /// <summary>A test case's messages, held until it is known which of its runs is the one to report.</summary>
    private sealed class HeldMessages : IMessageBus
    {
        public List<IMessageSinkMessage> Messages { get; } = new List<IMessageSinkMessage>();

        public bool QueueMessage(IMessageSinkMessage message)
        {
            lock (Messages) Messages.Add(message);
            return true;
        }

        public bool OverLimit(decimal limit) => Messages.OfType<ITestPassed>().Any(p => Breaks(p.ExecutionTime, limit, p.TestCase.Traits));

        public void Dispose()
        {
        }
    }

    /// <summary>Passes every message on, with a pass that broke the limit turned into a failure.</summary>
    private sealed class LimitSink : LongLivedMarshalByRefObject, IMessageSink
    {
        private readonly IMessageSink inner;
        private readonly decimal limit;

        public LimitSink(IMessageSink inner, decimal limit)
        {
            this.inner = inner;
            this.limit = limit;
        }

        public bool OnMessage(IMessageSinkMessage message)
        {
            if (message is ITestPassed passed && Breaks(passed.ExecutionTime, limit, passed.TestCase.Traits))
            {
                string why = $"The test passed but took {passed.ExecutionTime * 1000m:0} ms, over the limit of {limit * 1000m:0} ms ({Variable}). "
                    + $"Make it faster, or mark it [Trait(\"{SpeedTrait}\", \"{Slow}\")] with the reason it has to be slow.";
                message = new TestFailed(passed.Test, passed.ExecutionTime, passed.Output, new[] { typeof(TimeoutException).FullName }, new[] { why }, new[] { string.Empty }, new[] { -1 });
            }
            return inner.OnMessage(message);
        }
    }
}

/// <summary>
/// Writes each finished test as a line of <c>milliseconds, Passed or Failed, name</c> (tab-separated) to
/// <c>&lt;folder&gt;/&lt;assembly&gt;.tsv</c>, so CI can list the slow tests without logging every pass. It sits
/// under the time limit's sink, so a pass the limit failed is written as Failed.
/// </summary>
internal sealed class TimesSink : LongLivedMarshalByRefObject, IMessageSink
{
    private readonly IMessageSink inner;
    private readonly StreamWriter writer;
    private readonly StreamWriter failures;

    public TimesSink(IMessageSink inner, string folder, string assemblyName)
    {
        this.inner = inner;
        Directory.CreateDirectory(folder);
        string name = assemblyName.Split(',')[0].Trim();
        // Written as each test ends, so a run that hangs and is stopped still says how long the finished tests took.
        writer = new StreamWriter(Path.Combine(folder, name + ".tsv"), append: false) { AutoFlush = true };
        failures = new StreamWriter(Path.Combine(folder, name + ".failures.jsonl"), append: false) { AutoFlush = true };
    }

    public bool OnMessage(IMessageSinkMessage message)
    {
        string line = message switch
        {
            ITestPassed passed => Line(passed, "Passed"),
            ITestFailed failed => Line(failed, "Failed"),
            _ => null,
        };
        lock (writer)
        {
            if (line != null) writer.WriteLine(line);
            if (message is ITestFailed failure) failures.WriteLine(Failure(failure));
            if (message is ITestAssemblyFinished)
            {
                writer.Dispose();
                failures.Dispose();
            }
        }
        return inner.OnMessage(message);
    }

    /// <summary>
    /// A failed test as one line of JSON: its name, message and stack trace (inner exceptions included) and what it
    /// printed. .github/scripts/test-failures.py turns these into the job summary, annotations and the log's last block.
    /// </summary>
    internal static string Failure(ITestFailed failed) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["name"] = failed.Test.DisplayName,
            ["message"] = ExceptionUtility.CombineMessages(failed),
            ["stack"] = ExceptionUtility.CombineStackTraces(failed) ?? "",
            ["output"] = failed.Output ?? "",
        });

    internal static string Line(ITestResultMessage result, string outcome) =>
        string.Create(CultureInfo.InvariantCulture, $"{result.ExecutionTime * 1000m:0}\t{outcome}\t{result.Test.DisplayName.Replace('\t', ' ').Replace('\n', ' ')}");
}

/// <summary>
/// Code the tests of an assembly share, run once before them when <see cref="TimeLimitFramework"/> times them, so that
/// compiling it the first time is no one test's time.
/// </summary>
public interface ITestWarmUp
{
    void Run();
}
