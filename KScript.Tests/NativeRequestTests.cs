using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using KScript.Data;
using KScript.Http;
using KScript.Runtime;

namespace KScript.Tests;

public sealed class NativeRequestTests : DataFixture
{
    private (Interpreter Interpreter, Module Module, UserFunction Handler) Load(string code, Compilation mode)
    {
        FileOf("handler.kscript", "import KScript.Data\nimport KScript.Http\n" + code + "\n");
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        interpreter.Options.Compile = mode;
        Module module = interpreter.Load(Path.Combine(Project, "handler.kscript"));
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("handler", out object target));
        return (interpreter, module, Assert.IsType<UserFunction>(target));
    }

    [Theory]
    [InlineData("0", true, 1)]
    [InlineData("1", false, 2)]
    [InlineData("$index", false, 1)]
    public async Task OnlyAnImmediateLiteralZeroRequestsTheFirstItem(string index, bool projected, int expected)
    {
        var (it, module, fn) = Load($$"""
            fn handler(index: int) {
              return @sql('select 1 as n union all select 2 as n')[{{index}}].n
            }
            """, Compilation.Regions);
        var sql = module.Commands["sql"];
        bool? requested = null;
        module.Commands["sql"] = new CommandDefinition(sql.Info, sql.Handler, sql.Package)
        {
            AsyncHandler = call =>
            {
                requested = call.Site.ReadsFirst;
                return sql.AsyncHandler(call);
            }
        };
        object[] args = [0d];
        Assert.True(fn.CanCallPlain(args));
        Assert.Equal((double)expected, await it.CallPlainAsync(fn, args));
        Assert.Equal(projected, requested);
    }

    [Fact]
    public async Task EmptyFirstRowIsNull()
    {
        var (it, _, fn) = Load("fn handler() { return @sql('select 1 as n where 1=0')[0] }", Compilation.Regions);
        Assert.True(fn.CanCallPlain([]));
        Assert.Null(await it.CallPlainAsync(fn, []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReusedWorkersPromoteOnlyHotMultiStepPlans(bool multi)
    {
        var (it, _, handler) = Load(multi ? """
            fn handler(id: int) {
              $value = @sql('select {$id} as n')[0].n
              return $value
            }
            """ : "fn handler(id: int) { return @sql('select {$id} as n')[0].n }", Compilation.Full);
        it.Options.ShortLived = true;
        Assert.True(handler.CanCallPlain([1d]));
        var plan = handler.AsyncPlan(it, [1d]);
        Assert.False(plan.IsCompiled);
        for (int i = 1; i <= Interpreter.RequestPlan.WarmThreshold + 2; i++)
        {
            it.BeginRequest(default);
            Assert.Equal((double)i, await it.CallPlainAsync(handler, [(double)i]));
            Assert.Equal(multi && FastBlocks.Trees && i >= Interpreter.RequestPlan.WarmThreshold, plan.IsCompiled);
        }
    }

    [Theory]
    [InlineData(true, "@lookup($id)", false)]
    [InlineData(false, "@lookup($id)", false)]
    [InlineData(true, "@lookup($id + 0)", false)]
    [InlineData(true, "@lookup($id)", true)]
    [InlineData(false, "@lookup($id + 0)", true)]
    public async Task MapSuspendsBetweenRowsAndResumesTheWholeBody(bool jit, string callback, bool rebind)
    {
        var (it, module, handler) = Load($$"""
            fn lookup(id: int) { return @sql('select {$id} as n')[0].n }
            fn changed(id: int) { return @sql('select {$id} + 10 as n')[0].n }
            fn handler() {
              $start = 4
              $ids = ($start..=6)->map(fn(id) => {{callback}})
              if $ids[0] != 4 => return 'bad'
              $last = @sql('select 8 as n')[0].n
              return [$ids, $last]
            }
            """, jit ? Compilation.Full : Compilation.Scopes);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = module.Commands["sql"];
        int calls = 0;
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                if (++calls == 2) await gate.Task;
                return await original.AsyncHandler(call);
            }
        };
        try
        {
            Assert.True(handler.CanCallPlain([]));
            var plan = handler.AsyncPlan(it, []);
            Assert.Equal(jit && RuntimeFeature.IsDynamicCodeCompiled, plan.IsCompiled);
            var pending = it.CallPlainAsync(handler, []);
            Assert.Equal(2, calls);
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, it.CurrentDepth);
            if (rebind)
            {
                Assert.True(module.Globals.TryGetFunction("changed", out object changed));
                module.Globals.DeclareFunction("lookup", changed);
            }
            gate.SetResult();
            Assert.Equal(rebind ? "[[4,5,16],8]" : "[[4,5,6],8]", Values.ToJson(await pending));
            Assert.Equal(4, calls);
            Assert.Equal(4, QueryLog.Of(it).Count);
            Assert.Equal(0, it.CurrentDepth);
        }
        finally
        {
            gate.TrySetResult();
            module.Commands["sql"] = original;
        }
    }

    [Fact]
    public async Task GuardStopsUnauthorizedRequestsAndAwaitsOnlyTheTailCall()
    {
        var (it, _, handler) = Load("""
            fn allowed(header: string) { return $header == 'yes' }
            fn handler(request: map, next: fn) {
              if not @allowed($request.headers.authorization ?? '') => @abort(401)
              return $next($request)
            }
            """, Compilation.Full);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var next = new NativeFunction("next", _ => throw new InvalidOperationException())
        {
            AsyncHandler = async call =>
            {
                calls++;
                await gate.Task;
                Assert.Equal(2, it.CurrentDepth);
                return call.Arg(0);
            }
        };
        var headers = new ScriptMap();
        var request = new ScriptMap { ["headers"] = headers };
        object[] args = [request, next];
        Assert.NotNull(handler.NextPlan(it, args));
        Assert.Equal(RuntimeFeature.IsDynamicCodeCompiled, handler.AsyncPlan(it, args).IsCompiled);
        var abort = await Assert.ThrowsAsync<KScript.Http.HttpAbortSignal>(() => it.CallPlainAsync(handler, args).AsTask());
        Assert.Equal(401, abort.Response.Status);
        Assert.Equal(0, calls);
        headers["authorization"] = "yes";
        var pending = it.CallPlainAsync(handler, args);
        Assert.False(pending.IsCompleted);
        gate.SetResult();
        Assert.Same(request, await pending);
        Assert.Equal(1, calls);
        Assert.Equal(0, it.CurrentDepth);
    }

    [Fact]
    public async Task ReusedGuardChecksTheSignatureAndKeyOnEachRequest()
    {
        var (it, _, handler) = Load("""
            fn handler(raw: string, key: string) {
              $parts = $raw->split('.')
              $message = $parts[0] + '.' + $parts[1]
              if not @secure_equals($message->hmac($key, format: base64url), $parts[2]) => @abort(401)
              $token = $raw as jwt
              return $token.claims.sub
            }
            """, Compilation.Full);
        string header = Base64Url.EncodeToString("""{"alg":"HS256","typ":"JWT"}"""u8);
        string Token(string subject, string key)
        {
            string payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"sub":"{{subject}}","exp":4102444800}"""));
            string message = $"{header}.{payload}";
            byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(message));
            return $"{message}.{Base64Url.EncodeToString(signature)}";
        }
        Task<object> Request(string token, string key)
        {
            it.BeginRequest(default);
            object[] args = [token, key];
            Assert.True(handler.CanCallPlain(args));
            return it.CallPlainAsync(handler, args).AsTask();
        }
        string first = Token("Ada", "one");
        Assert.Equal("Ada", await Request(first, "one"));
        var wrongKey = await Assert.ThrowsAsync<HttpAbortSignal>(() => Request(first, "two"));
        Assert.Equal(401, wrongKey.Response.Status);
        var wrongSignature = await Assert.ThrowsAsync<HttpAbortSignal>(() => Request(Token("Ada", "two"), "one"));
        Assert.Equal(401, wrongSignature.Response.Status);
        Assert.Equal("Ben", await Request(Token("Ben", "two"), "two"));
        Assert.Equal(0, it.CurrentDepth);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SequentialCommandsResumeInOrderAndStopAtFailure(bool jit)
    {
        var (it, module, handler) = Load("""
            fn handler() {
              $n = @sql('first')
              @sql($n)
              @sql('fail')
              @sql('unreachable')
            }
            """, jit ? Compilation.Full : Compilation.Scopes);
        var original = module.Commands["sql"];
        var calls = new List<string>();
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                await Task.Yield();
                string text = call.Str(0);
                calls.Add(text);
                if (text == "fail") throw new KScriptException("write failed", ErrorTypes.Argument);
                return "second";
            }
        };
        try
        {
            Assert.True(handler.CanCallPlain([]));
            Assert.NotNull(handler.AsyncPlan(it, []));
            var error = await Assert.ThrowsAsync<KScriptException>(() => it.CallPlainAsync(handler, []).AsTask());
            Assert.Contains("write failed", error.Message);
            Assert.Equal(new[] { "first", "second", "fail" }, calls);
            Assert.Equal(0, it.CurrentDepth);
        }
        finally { module.Commands["sql"] = original; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterleavedRequestsResumeWithTheirOwnValuesAndFailures(bool jit)
    {
        var (it, module, handler) = Load("""
            fn handler(id: string) {
              $key = @sql($id)
              return @sql($key)
              @sql('unreachable')
            }
            """, jit ? Compilation.Full : Compilation.Scopes);
        var original = module.Commands["sql"];
        var calls = new List<string>();
        var gates = new Dictionary<string, TaskCompletionSource<object>>();
        foreach (string id in new[] { "first", "second", "fail" })
            gates[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                string key = call.Str(0);
                calls.Add(key);
                if (gates.TryGetValue(key, out var gate)) return await gate.Task;
                if (key == "bad") throw new KScriptException("request failed", ErrorTypes.Argument);
                return key == "empty" ? null : key;
            }
        };
        try
        {
            Assert.True(handler.CanCallPlain(["first"]));
            Assert.NotNull(handler.AsyncPlan(it, ["first"]));
            var first = it.CallPlainAsync(handler, ["first"]);
            var second = it.CallPlainAsync(handler, ["second"]);
            var failed = it.CallPlainAsync(handler, ["fail"]);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(failed.IsCompleted);
            Assert.Equal(0, it.CurrentDepth);

            gates["second"].SetResult("empty");
            Assert.Null(await second);
            gates["fail"].SetResult("bad");
            var error = await Assert.ThrowsAsync<KScriptException>(() => failed.AsTask());
            Assert.Contains("request failed", error.Message);
            Assert.Equal(ErrorTypes.Argument, error.Type);
            Assert.Equal(5, error.Line);
            Assert.False(first.IsCompleted);
            gates["first"].SetResult("one");
            Assert.Equal("one", await first);
            Assert.Equal(new[] { "first", "second", "fail", "empty", "bad", "one" }, calls);
            Assert.Equal(0, it.CurrentDepth);
        }
        finally
        {
            foreach (var gate in gates.Values) gate.TrySetCanceled();
            module.Commands["sql"] = original;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapAwaitsTenSeparateReadsInOrder(bool jit)
    {
        var (it, module, handler) = Load("""
            fn lookup(id: int) { return @sql('select {$id} as n')[0].n }
            fn handler() { return (1..=10)->map(fn(id) => @lookup($id)) }
            """, jit ? Compilation.Full : Compilation.Scopes);
        var original = module.Commands["sql"];
        int active = 0;
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                try
                {
                    await Task.Yield();
                    return await original.AsyncHandler(call);
                }
                finally { Interlocked.Decrement(ref active); }
            }
        };
        try
        {
            Assert.True(handler.CanCallPlain([]));
            Assert.Equal("[1,2,3,4,5,6,7,8,9,10]", Values.ToJson(await it.CallPlainAsync(handler, [])));
            var ids = QueryLog.Of(it).Select(row =>
                Assert.IsType<double>(Assert.Single(Assert.IsType<List<object>>(Assert.IsType<ScriptMap>(row)["bindings"]))));
            Assert.Equal(Enumerable.Range(1, 10).Select(i => (double)i), ids);
            Assert.Equal(0, it.CurrentDepth);
        }
        finally { module.Commands["sql"] = original; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SuspendedChainKeepsErrorLocationsAndRecoversAfterCancellation(bool jit)
    {
        const string statement = "  return @sql('select 9 as n')[$row].n";
        var (it, module, handler) = Load("fn handler(row: int) {\n" + statement + "\n}", jit ? Compilation.Full : Compilation.Scopes);
        using var cancellation = new CancellationTokenSource();
        var original = module.Commands["sql"];
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                if (it.Options.Cancellation.CanBeCanceled)
                    await Task.Delay(Timeout.Infinite, it.Options.Cancellation);
                await Task.Yield();
                return await original.AsyncHandler(call);
            }
        };
        try
        {
            Assert.True(handler.CanCallPlain([0d]));
            it.BeginRequest(cancellation.Token);
            var pending = it.CallPlainAsync(handler, [0d]);
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            var stopped = await Assert.ThrowsAsync<KScriptException>(() => pending.AsTask());
            Assert.Equal(ErrorTypes.Cancelled, stopped.Type);
            Assert.Equal(4, stopped.Line);
            Assert.Equal(0, it.CurrentDepth);

            it.BeginRequest(default);
            var missing = await Assert.ThrowsAsync<KScriptException>(() => it.CallPlainAsync(handler, [1d]).AsTask());
            Assert.Equal(ErrorTypes.Null, missing.Type);
            Assert.Equal(4, missing.Line);
            Assert.Equal(statement.LastIndexOf('n') + 1, missing.Column);
            it.BeginRequest(default);
            Assert.Equal(9d, await it.CallPlainAsync(handler, [0d]));
            Assert.Equal(0, it.CurrentDepth);
        }
        finally { module.Commands["sql"] = original; }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PipelineCanSuspendInTheControllerAfterMiddleware(int layers)
    {
        var (it, module, handler) = Load("""
            fn handler(req: map, continuation: fn) {
              if not $req.ok => @abort(403)
              return $continuation($req)
            }
            fn show() { return @sql('select 23 as id')[0] }
            """, Compilation.Full);
        Assert.True(module.Globals.TryGetFunction("show", out object controller));
        var route = new Route { Controller = (UserFunction)controller, Middleware = Enumerable.Repeat(new MiddlewareRef("handler", null, handler), layers).ToList() };
        var app = new HttpApp(Project, null);
        var request = new ScriptMap { ["params"] = new ScriptMap(), ["ok"] = false };
        var context = new RequestContext(app, request);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = module.Commands["sql"];
        module.Commands["sql"] = new CommandDefinition(original.Info, original.Handler, original.Package)
        {
            AsyncHandler = async call =>
            {
                await gate.Task;
                return await original.AsyncHandler(call);
            }
        };
        try
        {
            Assert.Equal(403, (await app.PipelineAsync(context, it, route, 0, request)).Status);
            request["ok"] = true;
            var response = app.PipelineAsync(context, it, route, 0, request);
            Assert.False(response.IsCompleted);
            gate.SetResult();
            Assert.Equal("{\"id\":23}", (await response).Body);
            Assert.Equal(0, it.CurrentDepth);
        }
        finally
        {
            gate.TrySetResult();
            module.Commands["sql"] = original;
        }
    }

    [Fact]
    public void RepeatedNextStaysSynchronous()
    {
        var (it, _, handler) = Load("""
            fn handler(request: map, next: fn) {
              $first = $next($request)
              return $next($request)
            }
            """, Compilation.Full);
        int calls = 0;
        object[] args = [new ScriptMap(), new NativeFunction("next", _ => ++calls)];
        Assert.Null(handler.NextPlan(it, args));
        Assert.Equal(2, it.Call(handler, args));
    }

    [Fact]
    public async Task DisabledCompilationAndUnsupportedLoopsUseOrdinaryExecution()
    {
        var (it, _, handler) = Load("""
            fn handler() {
              $n = 1
              while $n < 3 { $n += 1 }
              return @sql('select {$n} as n')[0].n
            }
            """, Compilation.Full);
        Assert.True(handler.CanCallPlain([]));
        Assert.Null(handler.AsyncPlan(it, []));
        Assert.Equal(3d, await it.CallPlainAsync(handler, []));
        it.Options.Compile = Compilation.Off;
        Assert.Null(handler.AsyncPlan(it, []));
        Assert.Equal(3d, await it.CallPlainAsync(handler, []));
    }
}
