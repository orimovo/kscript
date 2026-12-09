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

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoShardUnlessTheVariableIsSet(string value) => Assert.Null(TestShards.Parse(value));

    [Fact]
    public void TheShardVariableIsShardOfCount() => Assert.Equal((2, 4), TestShards.Parse("2/4"));

    [Theory]
    [InlineData("0/4")]
    [InlineData("5/4")]
    [InlineData("2")]
    [InlineData("two/four")]
    public void AShardOutsideItsCountSaysHowToWriteIt(string value) =>
        Assert.Contains("i/n", Assert.Throws<ArgumentException>(() => TestShards.Parse(value)).Message, StringComparison.Ordinal);

    [Fact]
    public void ShardsSplitTheClassesByTimeWithTheHeaviestFirst()
    {
        // FastLoop alone is as long as the rest together, so it gets a shard to itself.
        var classes = new Dictionary<string, int> { ["FastLoop"] = 10, ["Docs"] = 10, ["Queue"] = 10, ["Dates"] = 10 };
        var weights = new Dictionary<string, double> { ["FastLoop"] = 120, ["Docs"] = 60, ["Queue"] = 40, ["Dates"] = 20 };
        Dictionary<string, int> shards = TestShards.Split(classes, 2, weights);
        Assert.Equal(1, shards["FastLoop"]);
        Assert.Equal(new[] { 2, 2, 2 }, new[] { shards["Docs"], shards["Queue"], shards["Dates"] });
    }

    [Fact]
    public void AHeadStartGivesShardOneLessOfTheTests()
    {
        // 120 s over 2 shards is 60 each; a head start of 0.5 counts 30 s on shard 1 before any class, so shard 1
        // ends with 50 s of tests (Dates, Maps) and shard 2 with 70 (Docs, Queue).
        var classes = new Dictionary<string, int> { ["Docs"] = 1, ["Queue"] = 1, ["Dates"] = 1, ["Maps"] = 1 };
        var weights = new Dictionary<string, double> { ["Docs"] = 40, ["Queue"] = 30, ["Dates"] = 30, ["Maps"] = 20 };
        Dictionary<string, int> shards = TestShards.Split(classes, 2, weights, headStart: 0.5);
        Assert.Equal(new[] { 2, 2, 1, 1 }, new[] { shards["Docs"], shards["Queue"], shards["Dates"], shards["Maps"] });
        Assert.Equal(0.5, TestShards.HeadStart("0.5"));
        Assert.Equal(0, TestShards.HeadStart(null));
        Assert.Throws<ArgumentException>(() => TestShards.HeadStart("2"));
    }

    [Fact]
    public void AClassTheWeightsDontHaveYetWeighsItsTestCount()
    {
        // New has 2,000 tests, so 100 s at 0.05 s a test: more than Old's 60, so it is placed first, on shard 1.
        var shards = TestShards.Split(new Dictionary<string, int> { ["Old"] = 5, ["New"] = 2000 }, 2, new Dictionary<string, double> { ["Old"] = 60 });
        Assert.Equal(1, shards["New"]);
        Assert.Equal(2, shards["Old"]);
    }

    [Fact]
    public void EveryClassIsInExactlyOneShardAndEveryMachineWorksOutTheSameSplit()
    {
        var classes = Enumerable.Range(0, 50).ToDictionary(i => "Class" + i, i => i % 7 + 1);
        Dictionary<string, int> first = TestShards.Split(classes, 4, null);
        Dictionary<string, int> again = TestShards.Split(classes.Reverse().ToDictionary(c => c.Key, c => c.Value), 4, null);
        Assert.Equal(classes.Keys.OrderBy(k => k), first.Keys.OrderBy(k => k));
        Assert.All(first.Values, shard => Assert.InRange(shard, 1, 4));
        Assert.Equal(first.OrderBy(c => c.Key), again.OrderBy(c => c.Key));
    }

    [Fact]
    public void TheWeightsFileIsEachAssemblysClassesAndSeconds()
    {
        var weights = TestShards.ReadWeights("""{ "made": "2026-12-09", "assemblies": { "KScript.Tests": { "KScript.Tests.FastLoopTests": 150.5 } } }""");
        Assert.Equal(150.5, weights["KScript.Tests"]["KScript.Tests.FastLoopTests"]);
    }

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
