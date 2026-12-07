using Xunit.Abstractions;
using Xunit.Sdk;

namespace KScript.Tests;

public class TimeLimitFrameworkTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void NoLimitUnlessTheVariableIsAPositiveNumber(string value) => Assert.Null(TimeLimitFramework.Limit(value));

    [Fact]
    public void TheVariableIsMilliseconds() => Assert.Equal(1.5m, TimeLimitFramework.Limit("1500"));

    [Fact]
    public void OnlyAnUnmarkedTestOverTheLimitBreaksIt()
    {
        var unmarked = new Dictionary<string, List<string>>();
        var slow = new Dictionary<string, List<string>> { [TimeLimitFramework.SpeedTrait] = new List<string> { TimeLimitFramework.Slow } };
        var other = new Dictionary<string, List<string>> { [TimeLimitFramework.SpeedTrait] = new List<string> { "Quick" } };
        Assert.True(TimeLimitFramework.Breaks(1.001m, 1m, unmarked));
        Assert.True(TimeLimitFramework.Breaks(1.001m, 1m, null));
        Assert.True(TimeLimitFramework.Breaks(1.001m, 1m, other));
        Assert.False(TimeLimitFramework.Breaks(1m, 1m, unmarked));
        Assert.False(TimeLimitFramework.Breaks(30m, 1m, slow));
    }

    [Fact]
    public void TheTimesFileHasEachTestsTimeResultAndNameAndEveryMessageStillGoesOn()
    {
        string folder = Path.Combine(Path.GetTempPath(), "kscript-test-times-" + Guid.NewGuid().ToString("N"));
        try
        {
            var inner = new Collected();
            var sink = new TimesSink(inner, folder, "KScript.Example, Version=1.0.0.0");
            var assembly = new TestAssembly(Reflector.Wrap(typeof(TimeLimitFrameworkTests).Assembly));
            var testClass = new TestClass(new TestCollection(assembly, null, "times"), Reflector.Wrap(typeof(TimeLimitFrameworkTests)));
            var method = new TestMethod(testClass, Reflector.Wrap(typeof(TimeLimitFrameworkTests).GetMethod(nameof(TheVariableIsMilliseconds))));
            var testCase = new XunitTestCase(inner, TestMethodDisplay.ClassAndMethod, TestMethodDisplayOptions.None, method);
            // A tab in a test's name (from its arguments) would split the line, so it becomes a space.
            var slow = new XunitTest(testCase, "Examples.Slow(name: \"a\tb\")");
            var quick = new XunitTest(testCase, "Examples.Quick");

            sink.OnMessage(new TestPassed(slow, 0.6126m, ""));
            sink.OnMessage(new TestFailed(quick, 0.004m, "", new[] { "Boom" }, new[] { "it broke" }, new[] { "" }, new[] { -1 }));
            sink.OnMessage(new TestSkipped(quick, "not today"));
            sink.OnMessage(new TestAssemblyFinished(new[] { testCase }, assembly, 1m, 3, 1, 1));

            Assert.Equal(new[] { "613\tPassed\tExamples.Slow(name: \"a b\")", "4\tFailed\tExamples.Quick" },
                File.ReadAllLines(Path.Combine(folder, "KScript.Example.tsv")));
            Assert.Equal(4, inner.Messages.Count);
            string failure = Assert.Single(File.ReadAllLines(Path.Combine(folder, "KScript.Example.failures.jsonl")));
            using var json = System.Text.Json.JsonDocument.Parse(failure);
            Assert.Equal("Examples.Quick", json.RootElement.GetProperty("name").GetString());
            // The message names the exception's type, as the test log does.
            Assert.Equal("Boom : it broke", json.RootElement.GetProperty("message").GetString());
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Collected : LongLivedMarshalByRefObject, IMessageSink
    {
        public List<IMessageSinkMessage> Messages { get; } = new List<IMessageSinkMessage>();

        public bool OnMessage(IMessageSinkMessage message)
        {
            Messages.Add(message);
            return true;
        }
    }
}
