using KScript.Runtime;

namespace KScript.Tests;

public class LazySequenceTests
{
    [Theory]
    [InlineData((int)Compilation.Off)]
    [InlineData((int)Compilation.Scopes)]
    [InlineData((int)Compilation.Regions)]
    [InlineData((int)Compilation.Full)]
    public void CallbacksRunOnDemandAndReplayUntilSaved(int compile)
    {
        var output = new StringWriter { NewLine = "\n" };
        var interpreter = new Interpreter(KScriptHost.ForText(output, ""), options: new InterpreterOptions { Compile = (Compilation)compile });
        interpreter.RunText("""
            fn trace(n) {
              echo $n
              return $n
            }
            $list = [1, 2, 3]
            $list[0] = 4
            $pending = $list->lazy()->map(@trace)
            $list[0] = 5
            echo 'ready'
            echo $pending->take(0)->count()
            echo $pending->first()
            echo $pending->find(fn(n) => $n == 2)
            $saved = $pending->take(2)->eager()
            echo $saved->lazy()->first()
            echo $saved->first()
            echo 'eager'
            echo $list->map(@trace)->first()
            """, Path.Combine(Path.GetTempPath(), "lazy.kscript"));
        Assert.Equal("ready\n0\n4\n4\n4\n2\n2\n4\n2\n4\n4\neager\n5\n2\n3\n5\n", output.ToString());
    }

    [Fact]
    public void StreamingSearchCanPassAMillionPairsWithoutBuildingTheList()
    {
        string output = ScriptRunner.Run("""
            $items = 1..1501
            echo $items->combinations(2)->find(fn(a, b) => $a == 1499)->join(',')
            echo $items->lazy()->combinations(2)->count()
            echo $items->combinations(2)->count()
            echo (1..21)->permutations()->count()
            echo $items->combinations(2)->take(1)->first()->join(',')
            """, path: Path.Combine(Path.GetTempPath(), "large.kscript"));
        Assert.Equal("1499,1500\n1124250\n1124250\n2432902008176640000\n1,2\n", output);
    }

    [Theory]
    [InlineData("(1..1501)->eager()->combinations(2)")]
    [InlineData("(1..1501)->combinations(2)->eager()")]
    public void AFullListStillHasABudget(string expression)
    {
        var ex = Assert.Throws<KScriptException>(() => ScriptRunner.Run("echo " + expression, path: Path.Combine(Path.GetTempPath(), "budget.kscript")));
        Assert.Equal(ErrorTypes.Limit, ex.Type);
    }

    [Fact]
    public void StreamingRespectsTheStepBudget()
    {
        var interpreter = new Interpreter(options: new InterpreterOptions { MaxSteps = 2000 });
        var error = Assert.Throws<KScriptException>(() => interpreter.RunText(
            "echo (1..100)->lazy()->permutations(3)->find(fn(p) => false)", "steps.kscript"));
        Assert.Equal(ErrorTypes.Limit, error.Type);
    }

    [Theory]
    [InlineData("combinations")]
    [InlineData("permutations")]
    public void PicksFollowListOrderIncludingEmptyAndOversizedPicks(string method)
    {
        string output = ScriptRunner.Run($$"""
            $items = [1, 2, 2, 3]
            for size in [0, 1, 2, 3, 4, 5] {
              echo $items->lazy()->{{method}}($size)->to_list() === $items->{{method}}($size)
            }
            """, path: Path.Combine(Path.GetTempPath(), "picks.kscript"));
        Assert.Equal(string.Concat(Enumerable.Repeat("true\n", 6)), output);
    }
}
