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
/// </summary>
public sealed class TimeLimitFramework : XunitTestFramework
{
    public const string Variable = "KSCRIPT_TEST_TIME_LIMIT_MS";
    public const string SpeedTrait = "Speed";
    public const string Slow = "Slow";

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
            if (Limit(Environment.GetEnvironmentVariable(Variable)) is not decimal limit)
            {
                base.RunTestCases(testCases, executionMessageSink, executionOptions);
                return;
            }
            WarmUp(((IReflectionAssemblyInfo)AssemblyInfo).Assembly);
            base.RunTestCases(testCases, new LimitSink(executionMessageSink, limit), executionOptions);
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
