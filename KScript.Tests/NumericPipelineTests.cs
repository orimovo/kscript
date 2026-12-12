using KScript.Runtime;
using KScript.Syntax;

namespace KScript.Tests;

public sealed class NumericPipelineTests
{
    [Theory]
    [InlineData("take(2)", "[4,6]", 6)]
    [InlineData("take(0)", "[]", 6)]
    [InlineData("first()", "4", 5)]
    [InlineData("sum()", "18", 5)]
    public void PlainAndPackedNumbersKeepTheSameSteps(string consumer, string expected, int interpretedSteps)
    {
        var interpreter = new Interpreter(options: new InterpreterOptions { Compile = Compilation.Full });
        Module module = interpreter.LoadText("$xs = [1, 2, 3, 4]", "pipeline.kscript");
        interpreter.Run(module);
        var use = Assert.IsType<MethodCallNode>(ExpressionParser.ParseExpression(
            "$xs->filter(fn(n) => $n > 1)->map(fn(n) => $n * 2)->" + consumer).Root);
        Assert.Equal("xs", NumericPipeline.Source(use).Name);
        var ctx = new EvalContext(module, null);
        var numbers = new NumericList(4);
        numbers.AddRange(1, 1, 0, 4);
        foreach (object source in new object[] { numbers.Box(), new ScopeVariables.OwnedList(numbers) })
        foreach (bool compiled in new[] { true, false })
        {
            long before = interpreter.steps;
            Assert.True(NumericPipeline.TryApply(interpreter, ctx, use, source, compiled, out object result));
            Assert.Equal(expected, Values.ToJson(result).Replace(" ", ""));
            Assert.Equal(before + (compiled ? 2 : interpretedSteps), interpreter.steps);

            // When a limit check is due, ordinary evaluation must perform it at the right location.
            interpreter.Options.MaxSteps = interpreter.steps + 1;
            interpreter.StepCheck();
            long atLimit = interpreter.steps;
            Assert.False(NumericPipeline.TryApply(interpreter, ctx, use, source, compiled, out _));
            Assert.Equal(atLimit, interpreter.steps);
            interpreter.Options.MaxSteps = null;
            interpreter.StepCheck();
        }
    }

    [Theory]
    [InlineData("take(1)")]
    [InlineData("first()")]
    [InlineData("take(0)")]
    public void AResultPrefixStillEvaluatesTheEntireMap(string consumer)
    {
        string script = "$xs = [1, 2, 3]\necho $xs->filter(fn(n) => $n > 0)->map(fn(n) => 1 / (3 - $n))->" + consumer;
        foreach (var mode in new[] { Compilation.Off, Compilation.Regions, Compilation.Full })
        {
            var interpreter = new Interpreter(options: new InterpreterOptions { Compile = mode });
            var error = Assert.Throws<KScriptException>(() => interpreter.RunText(script, "suffix.kscript"));
            Assert.Equal(ErrorTypes.Math, error.Type);
            Assert.Equal(2, error.Line);
        }
    }

    [Fact]
    public void SingleStagesAndMixedTailsUseListSemantics()
    {
        const string script = """
            $xs = [1, 2, 3]
            echo $xs->filter(fn(n) => $n > 1)->first()
            echo $xs->map(fn(n) => $n * 2)->take(2)->join(',')
            echo $xs->filter(fn(n) => $n > 1)->sum()
            echo $xs->map(fn(n) => $n + 1)->sum()
            $mixed = [1, 2, 'end']
            echo $mixed->map(fn(n) => $n)->take(3)->join(',')
            """;
        Assert.Equal("2\n2,4\n5\n9\n1,2,end\n", ScriptRunner.Run(script, path: "single.kscript"));
    }

    [Fact]
    public void CallsRunInStageOrderAndWideSumsStayExact()
    {
        const string script = """
            fn keep(n) {
              echo "keep { $n }"
              return true
            }
            fn twice(n) {
              echo "twice { $n }"
              return $n * 2
            }
            $xs = [1, 2]
            echo $xs->filter(fn(n) => @keep($n))->map(fn(n) => @twice($n))->first()
            $large = [4503599627370496, 4503599627370496, 1]
            echo $large->filter(fn(n) => $n > 0)->map(fn(n) => $n + 0)->sum()
            """;
        var output = new StringWriter { NewLine = "\n" };
        new Interpreter(KScriptHost.ForText(output)).RunText(script, "calls.kscript");
        Assert.Equal("keep 1\nkeep 2\ntwice 1\ntwice 2\n2\n9007199254740993\n", output.ToString());
    }

    [Theory]
    [InlineData("filter(fn(n) => $n > 1)", 9, 4)]
    [InlineData("map(fn(n) => $n * 2)", 20, 4)]
    [InlineData("filter(fn(n) => $n > 1)->map(fn(n) => $n * 2)", 18, 7)]
    public void LazySumCountsEachVisitedStage(string stages, int expected, int visits)
    {
        var interpreter = new Interpreter();
        Module module = interpreter.LoadText("$xs = [1, 2, 3, 4]", "lazy-sum.kscript");
        interpreter.Run(module);
        var use = Assert.IsType<MethodCallNode>(ExpressionParser.ParseExpression(
            "$xs->lazy()->" + stages + "->sum()").Root);
        var ctx = new EvalContext(module, null);
        var input = module.Globals.PeekStored(NumericPipeline.Source(use).Name);
        long before = interpreter.steps;
        Assert.True(NumericPipeline.TryApply(interpreter, ctx, use, input, true, out object result));
        Assert.Equal((double)expected, result);
        Assert.Equal(before + visits + (visits == 7 ? 2 : 1), interpreter.steps);
        interpreter.Options.MaxSteps = interpreter.steps + 3;
        interpreter.StepCheck();
        Assert.False(NumericPipeline.TryApply(interpreter, ctx, use, input, true, out _));
    }

    [Theory]
    [InlineData((int)Compilation.Full)]
    [InlineData((int)Compilation.Regions)]
    public void AStoredReductionKeepsItsValuesUntilTheyEscape(int compile)
    {
        var interpreter = new Interpreter(options: new InterpreterOptions { Compile = (Compilation)compile });
        Module module = interpreter.LoadText("""
            $ys = $xs->filter(fn(n) => $n % 2 == 0)->map(fn(n) => $n * 3)
            $total = $ys->sum()
            """, "packed-sum.kscript");
        // Seed the same packed input as the native CLI, independent of the host's loop compiler.
        var input = new NumericList(10000);
        input.AddRange(0, 1, 0, 10000);
        module.Globals = new Scope();
        module.Globals.Declare("xs", new ScopeVariables.OwnedList(input));
        interpreter.StepCheck();
        interpreter.ExecuteNodes(module.Root.Children, module.Globals, module);
        Assert.NotNull(module.Globals.PeekNumbers("ys"));
        Assert.Equal(74985000d, module.Globals.PeekStored("total"));
        Assert.True(module.Globals.TryGet("ys", out var result));
        Assert.Equal(5000, Assert.IsType<List<object>>(result).Count);
        Assert.Null(module.Globals.PeekNumbers("ys"));
        Assert.Equal(29994d, ((List<object>)result)[4999]);
    }

    [Fact]
    public void LazyScanChecksCancellationAndStepLimitsAcrossBatches()
    {
        const string script = """
            $xs = 0..4096
            echo $xs->lazy()->filter(fn(n) => $n % 2 == 0)->map(fn(n) => $n * 3)->sum()
            """;
        Assert.Equal("12576768", ScriptRunner.Run(script, path: "batch.kscript").Trim());
        var limited = new Interpreter(options: new InterpreterOptions { MaxSteps = 5500 });
        var error = Assert.Throws<KScriptException>(() => limited.RunText(script, "limited.kscript"));
        Assert.Equal(ErrorTypes.Limit, error.Type);

        var interpreter = new Interpreter();
        var module = interpreter.LoadText("$xs = 0..4096", "cancel.kscript");
        interpreter.Run(module);
        var use = Assert.IsType<MethodCallNode>(ExpressionParser.ParseExpression(
            "$xs->lazy()->map(fn(n) => $n * 2)->sum()").Root);
        interpreter.Options.Cancellation = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => NumericPipeline.TryApply(interpreter,
            new EvalContext(module, null), use, module.Globals.PeekStored("xs"), true, out _));
    }

    [Fact]
    public void LazyArithmeticFallsBackWithoutSkippingErrorsOrWideNumbers()
    {
        const string script = """
            $xs = [4503599627370496, 4503599627370496, 1]
            echo $xs->lazy()->map(fn(n) => $n + 0)->sum()
            $xs = [1, 2, 3]
            echo $xs->lazy()->filter(fn(n) => $n < 3)->map(fn(n) => 2 / (3 - $n))->sum()
            """;
        Assert.Equal("9007199254740993\n3\n", ScriptRunner.Run(script, path: "wide.kscript"));
        var error = Assert.Throws<KScriptException>(() => ScriptRunner.Run(
            script.Replace("$n < 3", "$n <= 3"), path: "late.kscript"));
        Assert.Equal(ErrorTypes.Math, error.Type);
    }
}
