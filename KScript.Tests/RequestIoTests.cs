using KScript.Data;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class RequestIoTests
{
    [Fact]
    public void NativePlaceholdersKeepTheOriginalLogAndFallbackForComplexSql()
    {
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        var module = interpreter.CreateModule(null, new[] { "KScript.Data" });
        var scope = new Scope();
        scope.Declare("id", 7d);
        scope.Declare("title", "a 'quoted' value");
        var call = new CallContext(interpreter, "sql", null, scope: scope, module: module);
        const string text = "update notes set title = {$title} where id = {$id}";
        var bound = DataPackage.Bind(call, text, PostgresDialect.Instance);
        Assert.Equal("update notes set title = @p1 where id = @p2", bound.Text);
        Assert.Equal("update notes set title = $1 where id = $2", bound.PositionalText);
        Assert.Equal(new object[] { "a 'quoted' value", 7L }, bound.Parameters);
        Assert.Null(DataPackage.Bind(call, text, SqliteDialect.Instance).PositionalText);
        foreach (string sql in new[] { "select '{$id}'", "select {$id} -- comment", "select {$id}; select 1",
                                      "select {$id} /* other */", "select {$id}, $1", "select {$id}, @p1", "select {$id}0" })
            Assert.Null(DataPackage.Bind(call, sql, PostgresDialect.Instance).PositionalText);
        scope.Assign("id", new List<object> { 7d, 8d });
        Assert.Null(DataPackage.Bind(call, "select 7 where 7 in {$id}", PostgresDialect.Instance).PositionalText);
    }

    [Fact]
    public void RebindingPostgresScalarsPreservesTypesAndEarlierValues()
    {
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        var module = interpreter.CreateModule(null, new[] { "KScript.Data" });
        var scope = new Scope();
        scope.Declare("id", 7d);
        scope.Declare("active", true);
        var call = new CallContext(interpreter, "sql", null, scope: scope, module: module);
        SqlStatement Bind() => DataPackage.Bind(call, "select {$id}, {$active}", PostgresDialect.Instance);
        var first = Bind();
        var second = Bind();
        Assert.NotSame(first.Parameters, second.Parameters);
        Assert.Same(first.Parameters[0], second.Parameters[0]);
        Assert.Same(first.Parameters[1], second.Parameters[1]);
        scope.Assign("active", null);
        foreach (double id in new[] { -1d, 0d, 255d, 256d, 3.5d, 9e15 })
        {
            scope.Assign("id", id);
            var bound = Bind();
            Assert.Equal("select @p1, @p2", bound.Text);
            Assert.Equal("select $1, $2", bound.PositionalText);
            if (id == 3.5d || id == 9e15) Assert.Equal(id, Assert.IsType<double>(bound.Parameters[0]));
            else Assert.Equal((long)id, Assert.IsType<long>(bound.Parameters[0]));
            Assert.Null(bound.Parameters[1]);
        }
        Assert.Equal(new object[] { 7L, true }, first.Parameters);
    }

    [Fact]
    public async Task CancelledOutboundCallDoesNotPoisonTheNextAsyncOrBlockingCall()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var server = new TestServer((_, _) =>
        {
            int number = Interlocked.Increment(ref calls);
            if (number == 1)
            {
                entered.SetResult();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            return (200, number.ToString(), "text/plain");
        });
        var it = new Interpreter(KScriptHost.ForText(new StringWriter()));
        var module = it.CreateModule(null, new[] { "KScript.Net" });
        var api = module.Commands["api"];
        var call = new CallContext(it, "api", [server.Url], scope: new Scope(), module: module);
        var prior = OutboundPolicy.Current;
        using var cancel = new CancellationTokenSource();
        try
        {
            OutboundPolicy.Use(new OutboundPolicy(["localhost"]));
            it.BeginRequest(cancel.Token);
            var pending = api.AsyncHandler(call);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.AsTask());
            release.Set();
            it.BeginRequest(default);
            var next = Assert.IsType<Net.ResponseValue>(await api.AsyncHandler(call));
            var sync = Assert.IsType<Net.ResponseValue>(api.Handler(call));
            Assert.Equal("2", next.Body);
            Assert.Equal("3", sync.Body);
            Assert.NotSame(next.Headers, sync.Headers);
            Assert.Equal(3, calls);
        }
        finally
        {
            release.Set();
            OutboundPolicy.Use(prior);
        }
    }

    [Fact]
    public async Task OutboundChainYieldsUntilTheResponseAndChecksPolicyOnReuse()
    {
        using var release = new ManualResetEventSlim();
        using var server = new TestServer((_, _) =>
        {
            release.Wait(TimeSpan.FromSeconds(5));
            return (200, "{\"count\":42}", "application/json");
        });
        using var site = new TempSite(("handler.kscript", """
            import KScript.Net
            fn handler(url: string) {
              return @api($url)->check()->convert(from: json)
            }
            """));
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        Module module = interpreter.Load(Path.Combine(site.Root, "handler.kscript"));
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("handler", out object target));
        var fn = Assert.IsType<UserFunction>(target);
        object[] args = [server.Url.ToString()];
        Assert.True(fn.CanCallPlain(args));
        var prior = OutboundPolicy.Current;
        try
        {
            OutboundPolicy.Use(new OutboundPolicy([new Uri(server.Url.ToString()).Host]));
            var pending = interpreter.CallPlainAsync(fn, args);
            Assert.False(pending.IsCompleted);
            release.Set();
            Assert.Equal(42d, Assert.IsType<ScriptMap>(await pending)["count"]);
            OutboundPolicy.Use(new OutboundPolicy());
            var ex = await Assert.ThrowsAsync<KScriptException>(() => interpreter.CallPlainAsync(fn, args).AsTask());
            Assert.Equal(ErrorTypes.Permission, ex.Type);
        }
        finally
        {
            release.Set();
            OutboundPolicy.Use(prior);
        }
    }
}
