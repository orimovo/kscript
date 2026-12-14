using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class RequestPlanTests : DataFixture
{
    private (Interpreter Interpreter, Module Module, UserFunction Function) Load(string code)
    {
        FileOf("handler.kscript", "import KScript.Data\n" + code + "\n");
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        Module module = interpreter.Load(Path.Combine(Project, "handler.kscript"));
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("handler", out object function));
        return (interpreter, module, Assert.IsType<UserFunction>(function));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 3)]
    public async Task ExpressionBodySuspendsAndStillHonoursStepLimitAndShadowing(bool field, int steps)
    {
        var (it, module, fn) = Load("fn handler(key: string) => @sql($key)" + (field ? ".answer" : ""));
        object Result(string text) => field ? new ScriptMap { ["answer"] = text } : text;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        module.OwnTables();
        var original = module.Commands["sql"];
        int calls = 0;
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                calls++;
                await gate.Task;
                Assert.Equal(1, it.CurrentDepth);
                return Result(call.Str(0));
            }
        };
        Assert.True(fn.CanCallPlain(["first"]));
        Assert.NotNull(fn.AsyncPlan(it, ["first"]));
        it.Options.MaxSteps = steps;
        it.BeginRequest(default);
        var pending = it.CallPlainAsync(fn, ["first"]);
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, it.CurrentDepth);
        }
        finally { gate.SetResult(); }
        Assert.Equal("first", await pending);
        Assert.Equal(0, it.CurrentDepth);

        it.Options.MaxSteps = steps - 1;
        it.BeginRequest(default);
        var stopped = await Assert.ThrowsAsync<KScriptException>(() => it.CallPlainAsync(fn, ["blocked"]).AsTask());
        Assert.Equal(ErrorTypes.Limit, stopped.Type);
        it.Options.MaxSteps = steps;
        it.BeginRequest(default);
        module.Globals.DeclareFunction("sql", new NativeFunction("sql", call => Result("local " + call.Str(0))));
        Assert.Equal("local second", await it.CallPlainAsync(fn, ["second"]));
        Assert.Equal(1, calls);
        it.Options.Compile = Compilation.Off;
        Assert.Null(fn.AsyncPlan(it, ["third"]));
    }

    [Fact]
    public async Task ExpressionBodyKeepsFailureOriginAndRecoversAfterCancellation()
    {
        const string source = "fn handler(key) => @sql($key).answer";
        var (it, module, fn) = Load(source);
        module.OwnTables();
        var original = module.Commands["sql"];
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                if (call.Str(0) == "cancel") await Task.Delay(Timeout.Infinite, it.Options.Cancellation);
                await Task.Yield();
                if (call.Str(0) == "error") throw new FormatException("bad value");
                return new ScriptMap { ["answer"] = call.Str(0) };
            }
        };
        Assert.True(fn.CanCallPlain(["cancel"]));
        using var stop = new CancellationTokenSource();
        it.BeginRequest(stop.Token);
        var pending = it.CallPlainAsync(fn, ["cancel"]);
        Assert.False(pending.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.AsTask());
        Assert.Equal(0, it.CurrentDepth);
        it.BeginRequest(default);
        var error = await Assert.ThrowsAsync<KScriptException>(() => it.CallPlainAsync(fn, ["error"]).AsTask());
        Interpreter.WithLocation(error, module);
        Assert.Equal(ErrorTypes.Format, error.Type);
        Assert.Equal(2, error.Line);
        Assert.Equal(source.IndexOf('@') + 1, error.Column);
        Assert.Equal("ok", await it.CallPlainAsync(fn, ["ok"]));
    }

    [Fact]
    public async Task CompoundExpressionBodyUsesOrdinaryEvaluation()
    {
        var (it, _, fn) = Load("fn handler() => @sql('select 6 as n')[0].n + 1");
        Assert.True(fn.CanCallPlain([]));
        Assert.Null(fn.AsyncPlan(it, []));
        Assert.Equal(7d, await it.CallPlainAsync(fn, []));
    }

    [Theory]
    [InlineData("")]
    [InlineData("$copy = $id")]
    public async Task ForwardedMapClosuresKeepEachCheckedArgument(string extraLocal)
    {
        var (it, _, fn) = Load($$"""
            fn capture(id: int) {
              @sql('select {$id} as n')
              $id += 10
              {{extraLocal}}
              return fn(x) => $id + $x
            }
            fn handler() { return (1..=4)->map(fn(item) => @capture($item)) }
            """);
        Assert.True(fn.CanCallPlain([]));
        for (int run = 0; run < 2; run++)
        {
            var closures = Assert.IsType<List<object>>(await it.CallPlainAsync(fn, []));
            Assert.Equal(4, closures.Count);
            for (int i = 0; i < closures.Count; i++)
                Assert.Equal(12d + i, it.Call(Assert.IsAssignableFrom<ICallable>(closures[i]), [1d]));
        }
        Assert.Equal(8, QueryLog.Of(it).Count);
    }

    [Fact]
    public async Task PlainFunctionSuspendsAndResumesWithTheSameScope()
    {
        var (it, module, fn) = Load("""
            fn handler(id: int) {
              $result = @sql('select {$id} as n')[0].n
              return @sql('select {$result} as again')[0]
            }
            """);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CommandDefinition original = module.Commands["sql"];
        int calls = 0;
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async c =>
            {
                calls++;
                await gate.Task;
                Assert.Equal(1, it.CurrentDepth);
                return await original.AsyncHandler(c);
            }
        };
        try
        {
            object[] args = { 42d };
            Assert.True(fn.CanCallPlain(args));
            var pending = it.CallPlainAsync(fn, args);
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, it.CurrentDepth);
            gate.SetResult();
            Assert.Equal(42d, Assert.IsType<ScriptMap>(await pending)["again"]);
            Assert.Equal(7d, Assert.IsType<ScriptMap>(await it.CallPlainAsync(fn, new object[] { 7d }))["again"]);
            Assert.Equal(4, calls);
            Assert.Equal(0, it.CurrentDepth);
            Assert.Equal(4, QueryLog.Of(it).Count);
        }
        finally
        {
            gate.TrySetResult();
            module.Commands["sql"] = original;
        }
    }

    [Fact]
    public async Task CancellationIsLocatedAndNextRequestCanRun()
    {
        var (it, _, fn) = Load("fn handler() { return @sql('select 1 as n')[0].n }");
        object[] args = Array.Empty<object>();
        Assert.True(fn.CanCallPlain(args));
        it.BeginRequest(new CancellationToken(true));
        KScriptException ex = await Assert.ThrowsAsync<KScriptException>(() => it.CallPlainAsync(fn, args).AsTask());
        Assert.Equal(ErrorTypes.Cancelled, ex.Type);
        Assert.True(ex.HasLocation);
        it.BeginRequest(default);
        Assert.Equal(1d, await it.CallPlainAsync(fn, args));
    }

    [Theory]
    [InlineData("@sql('select 9 as n')[0].n")]
    [InlineData("@identity(@sql('select 9 as n')[0].n)")]
    public async Task SuspendedFailuresKeepTheirSourceAndLeaveThePlanReusable(string expression)
    {
        var (it, module, fn) = Load($$"""
            fn identity(value) { return $value }
            fn handler() {
              return {{expression}}
            }
            """);
        var original = module.Commands["sql"];
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                await gate.Task;
                if (++calls == 1) throw new FormatException("invalid value");
                return await original.AsyncHandler(call);
            }
        };
        try
        {
            Assert.True(fn.CanCallPlain([]));
            var pending = it.CallPlainAsync(fn, []);
            Assert.False(pending.IsCompleted);
            gate.SetResult();
            var error = await Assert.ThrowsAsync<KScriptException>(() => pending.AsTask());
            Assert.Equal(ErrorTypes.Format, error.Type);
            Assert.Equal(4, error.Line);
            Assert.Equal(0, it.CurrentDepth);
            Assert.Equal(9d, await it.CallPlainAsync(fn, []));
            Assert.Equal(2, calls);
            Assert.Single(QueryLog.Of(it));
        }
        finally
        {
            gate.TrySetResult();
            module.Commands["sql"] = original;
        }
    }

    [Fact]
    public async Task InlinePlanRechecksShadowedFunctionsAndSqlErrors()
    {
        var (it, module, fn) = Load("""
            fn lookup() { return @sql('select 12 as n')[0].n }
            fn handler() { return @lookup() }
            """);
        async Task<object> RunBody(Scope scope) =>
            Assert.IsType<ReturnSignal>(await it.ExecuteNodesSignalledAsync(fn.Element.Children, scope, module)).Value;
        Assert.Equal(12d, await RunBody(module.Globals.Child()));
        Scope shadow = module.Globals.Child();
        shadow.DeclareFunction("lookup", new NativeFunction("lookup", _ => 23d));
        Assert.Equal(23d, await RunBody(shadow));
        Assert.Equal(12d, await RunBody(module.Globals.Child()));
        Scope broken = module.Globals.Child();
        broken.DeclareFunction("lookup", new NativeFunction("lookup", _ => throw new KScriptException("bad", ErrorTypes.Query)));
        KScriptException error = await Assert.ThrowsAsync<KScriptException>(() => RunBody(broken));
        Assert.Equal(ErrorTypes.Query, error.Type);
        Assert.True(error.HasLocation);
    }
}
