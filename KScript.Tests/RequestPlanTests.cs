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
