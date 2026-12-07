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
/// </summary>
public sealed class TimeLimitFramework : XunitTestFramework
{
    public const string Variable = "KSCRIPT_TEST_TIME_LIMIT_MS";
    public const string SpeedTrait = "Speed";
    public const string Slow = "Slow";

    public TimeLimitFramework(IMessageSink messageSink) : base(messageSink)
    {
        // Many tests wait on a server, a debugger or a language server running on the thread pool while xUnit runs
        // others beside them. The pool starts with one thread per core and adds about one a second when they are all
        // busy, so on a two-core runner a test could wait seconds for a thread: start with enough for that.
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 32), Math.Max(io, 32));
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
            if (Limit(Environment.GetEnvironmentVariable(Variable)) is not decimal limit)
            {
                base.RunTestCases(testCases, executionMessageSink, executionOptions);
                return;
            }
            WarmUp(((IReflectionAssemblyInfo)AssemblyInfo).Assembly);
            RunTimed(testCases, new LimitSink(executionMessageSink, limit), executionOptions, limit);
        }

        // As XunitTestFrameworkExecutor.RunTestCases, with a runner that times each test twice when it has to.
        private async void RunTimed(IEnumerable<IXunitTestCase> testCases, IMessageSink sink, ITestFrameworkExecutionOptions executionOptions, decimal limit)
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
        private readonly decimal limit;

        public TimedAssemblyRunner(ITestAssembly assembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageSink sink, ITestFrameworkExecutionOptions options, decimal limit)
            : base(assembly, testCases, diagnostics, sink, options) => this.limit = limit;

        protected override Task<RunSummary> RunTestCollectionAsync(IMessageBus messageBus, ITestCollection testCollection, IEnumerable<IXunitTestCase> testCases, CancellationTokenSource cancellationTokenSource) =>
            new TimedCollectionRunner(testCollection, testCases, DiagnosticMessageSink, messageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), cancellationTokenSource, limit).RunAsync();
    }

    private sealed class TimedCollectionRunner : XunitTestCollectionRunner
    {
        private readonly IMessageSink diagnostics;
        private readonly decimal limit;

        public TimedCollectionRunner(ITestCollection collection, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer, ExceptionAggregator aggregator, CancellationTokenSource cancellation, decimal limit)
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
        private readonly decimal limit;

        public TimedClassRunner(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer, ExceptionAggregator aggregator, CancellationTokenSource cancellation, IDictionary<Type, object> collectionFixtures, decimal limit)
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
        private readonly decimal limit;

        public TimedMethodRunner(ITestMethod testMethod, IReflectionTypeInfo @class, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnostics, IMessageBus bus, ExceptionAggregator aggregator, CancellationTokenSource cancellation, object[] constructorArguments, decimal limit)
            : base(testMethod, @class, method, testCases, diagnostics, bus, aggregator, cancellation, constructorArguments)
        {
            this.diagnostics = diagnostics;
            this.constructorArguments = constructorArguments;
            this.limit = limit;
        }

        protected override async Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
        {
            var first = new HeldMessages();
            RunSummary summary = await testCase.RunAsync(diagnostics, first, constructorArguments, new ExceptionAggregator(Aggregator), CancellationTokenSource);
            HeldMessages kept = first;
            if (first.OverLimit(limit) && !CancellationTokenSource.IsCancellationRequested)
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
/// Code the tests of an assembly share, run once before them when <see cref="TimeLimitFramework"/> times them, so that
/// compiling it the first time is no one test's time.
/// </summary>
public interface ITestWarmUp
{
    void Run();
}
