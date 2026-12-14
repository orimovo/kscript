using System.Text;

using KScript.Data;
using KScript.Http;
using KScript.Pages;
using KScript.Runtime;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace KScript.Tests;

public sealed class HttpExecutionPlanSqlTests : DataFixture
{
    [Fact]
    public async Task LiteralSqlRebindsAndHonoursLocalOverridesAfterWarmup()
    {
        FileOf("handler.kscript", """
            import KScript.Data
            fn handler(id) { return @sql('select {$id} as n')[0].n }
            """);
        var interpreter = new Interpreter(KScriptHost.ForText(new StringWriter()));
        interpreter.Options.Compile = Compilation.Full;
        var module = interpreter.Load(Path.Combine(Project, "handler.kscript"));
        interpreter.RunModule(module);
        Assert.True(module.Globals.TryGetFunction("handler", out var target));
        var handler = Assert.IsType<UserFunction>(target);
        Assert.True(handler.CanCallPlain([1d]));
        Assert.Equal(1d, await interpreter.CallPlainAsync(handler, [1d]));
        Assert.Equal(2d, await interpreter.CallPlainAsync(handler, [2d]));
        module.Globals.DeclareFunction("sql", new NativeFunction("sql", call =>
        {
            Assert.Equal("select {$id} as n", call.Arg(0));
            return new List<object> { new ScriptMap { ["n"] = 9d } };
        }));
        Assert.Equal(9d, await interpreter.CallPlainAsync(handler, [3d]));
        Assert.Equal(2, QueryLog.Of(interpreter).Count);
    }
}

public class HttpExecutionPlanTests
{
    [Fact]
    public void RouteCapturesReplaceOnlyUnobservedParameterMaps()
    {
        var request = new ScriptMap();
        request.SetDeferred("params", ScriptMap.EmptyMap);
        var captures = ScriptMap.WithInlineRow(["id"], "42");
        HttpApp.BindParameters(request, captures);
        Assert.Same(captures, request["params"]);

        request.SetDeferred("params", ScriptMap.EmptyMap);
        var observed = Assert.IsType<ScriptMap>(request["params"]);
        HttpApp.BindParameters(request, captures);
        Assert.Same(observed, request["params"]);
        Assert.Equal("42", observed["id"]);
        observed["extra"] = true;
        observed["id"] = "old";
        HttpApp.BindParameters(request, captures);
        Assert.Equal("42", observed["id"]);
        Assert.Equal(true, observed["extra"]);
        Assert.Single(captures);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(9000)]
    public async Task InputRetainsOriginalQueryAndJsonAcrossMutations(int declaredLength)
    {
        using var site = new TempSite(("routes.kscript", """
            import KScript.Http
            Routes {
              Post(path: "/save") {
                $request.json.title = 'changed'
                $request.query.flag = 'edited'
                return $request.input
              }
            }
            """));
        var request = new DefaultHttpContext().Request;
        request.Method = "POST";
        request.Path = "/save";
        request.QueryString = new QueryString("?flag=first&title=query");
        request.ContentType = "application/json";
        byte[] data = Encoding.UTF8.GetBytes("""{"title":"café"}""");
        request.Body = new MemoryStream(data);
        request.ContentLength = declaredLength == 0 ? data.Length : declaredLength;
        var result = await new HttpApp(site.Root).HandleAsync(request);
        Assert.Equal(200, result.Status);
        var input = Assert.IsType<ScriptMap>(Values.ParseJson(result.Body));
        Assert.Equal("first", input["flag"]);
        Assert.Equal("café", input["title"]);
    }

    [Fact]
    public async Task TailForwardReadsReplacedRequestAndPreservesAborts()
    {
        using var site = new TempSite(("middleware.kscript", """
            import KScript.Http
            fn forward(request: map, next: fn) {
              if $request.params.id == 'deny' => @abort(403)
              $request.params.id = 'changed'
              return $next($request)
            }
            """), ("routes.kscript", """
            import KScript.Http
            import "middleware.kscript"
            Routes {
              Get(path: "/check/{id}", middleware: [forward]) { return $id }
              Get(path: "/stop/{id}", middleware: [forward]) { @abort(409) }
            }
            """));
        var app = new HttpApp(site.Root);
        Task<PageResult> Get(string path)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "GET";
            request.Path = path;
            return app.HandleAsync(request);
        }

        Assert.Equal(403, (await Get("/check/deny")).Status);
        Assert.Equal("changed", (await Get("/check/start")).Body);
        Assert.Equal(409, (await Get("/stop/start")).Status);
    }

    private static RouteTable Routes()
    {
        var routes = new RouteTable();
        void Add(string path, string method = "GET", string where = null) =>
            routes.Add(new Route { Pattern = new RoutePattern(path, where), Methods = [method] });
        Add("/");
        Add("/p/{id}", where: "id: int");
        Add("/p/123");
        Add("/p/list");
        Add("/p/list", "POST");
        Add("/search/{term?}");
        Add("/files/{path*}");
        return routes;
    }

    [Fact]
    public void ServerLookupsPreserveFirstMatchCapturesAndMethodErrors()
    {
        var table = Routes();
        foreach (var path in new[] { "/", "/P/123", "/p/123/", "/p/abc", "/p/list", "/p//list", "/p\\list",
                                     "/search", "/search/a", "/files", "/files/a/b", "  /files/b/ ", "/nowhere" })
        foreach (var method in new[] { "get", "POST", "HEAD", "OPTIONS", "DELETE" })
        {
            var normal = table.Match(method, path);
            var fast = table.MatchRequest(method, path);
            Assert.Same(normal?.Route, fast?.Route);
            Assert.Same(normal?.PathRoute, fast?.PathRoute);
            Assert.Equal(normal?.Allowed, fast?.Allowed);
            Assert.Equal(normal?.Index, fast?.Index);
            Assert.Equal(Values.ToJson(normal?.Parameters ?? new ScriptMap()), Values.ToJson(fast?.Parameters ?? new ScriptMap()));
        }
    }

    [Fact]
    public void LiteralRouteLookupsDoNotAllocateOrShareUserMaps()
    {
        var table = Routes();
        var worker = Routes();
        var match = table.MatchRequest("GET", "/p/list");
        Assert.Null(match.Parameters);
        var local = worker.Same(match, table);
        for (int i = 0; i < 100; i++) worker.Same(table.MatchRequest("GET", "/p/list"), table);
        long before = GC.GetAllocatedBytesForCurrentThread();
        RouteMatch last = null;
        for (int i = 0; i < 1000; i++) last = worker.Same(table.MatchRequest("GET", "/p/list"), table);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Same(local, last);
        Assert.Equal(0, used);
        table.Match("GET", "/p/list").Parameters["other"] = 1;
        Assert.Empty(table.Match("GET", "/p/list").Parameters);
    }

    [Fact]
    public async Task SaturatedServerCanStillRunNestedRequestsAndHonoursCancellation()
    {
        using var site = new TempSite(("routes.kscript", """
            import KScript.Http
            Routes {
              Get(path: /check) { return 'ok' }
            }
            """));
        var app = new HttpApp(site.Root);
        Task<PageResult> Get()
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "GET";
            request.Path = "/check";
            return app.HandleAsync(request);
        }

        app.Table();
        int capacity = app.WorkerSlots.CurrentCount;
        for (int i = 0; i < capacity; i++) await app.WorkerSlots.WaitAsync();
        using (RequestDeadline.Start(TimeSpan.FromMinutes(1), new CancellationToken(true)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(Get);
        Assert.Equal("ok", (await Get().WaitAsync(TimeSpan.FromSeconds(5))).Body);
        Assert.Equal(0, app.WorkerSlots.CurrentCount);
        for (int i = 0; i < capacity; i++) app.WorkerSlots.Release();
        Assert.Equal("ok", (await Get()).Body);
        Assert.Equal(capacity, app.WorkerSlots.CurrentCount);
    }

    [Fact]
    public async Task ReturnedSlotSkipsCancelledWaiterAndAdmitsOneRequest()
    {
        var slots = new HttpApp.WorkerGate(1);
        Assert.True(await slots.WaitAsync());
        using var cancel = new CancellationTokenSource();
        var cancelled = slots.WaitAsync(stop: cancel.Token).AsTask();
        var first = slots.WaitAsync().AsTask();
        var second = slots.WaitAsync().AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        slots.Release();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(second.IsCompleted);
        Assert.Equal(0, slots.CurrentCount);
        slots.Release();
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(5)));
        slots.Release();
        Assert.Equal(1, slots.CurrentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentRequestsFinishOnceWhileAnotherHandlerWaits(bool inline)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var server = new TestServer((request, _) =>
        {
            if (request.Url.AbsolutePath == "/slow")
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(15));
            }
            return (200, request.Url.AbsolutePath, "text/plain");
        });
        using var site = new TempSite(("controller.kscript", $$"""
            import KScript.Net
            fn fetch(id) => @api("{{server.Url}}/{$id}").body
            """), ("middleware.kscript", """
            fn forward(request, next) { return $next($request) }
            """), ("routes.kscript", inline ? $$"""
            import KScript.Http
            import KScript.Net
            import "middleware.kscript"
            Routes {
              Get(path: "/fetch/{id}", middleware: [forward]) {
                return @api("{{server.Url}}/{$id}").body
              }
            }
            """ : """
            import KScript.Http
            import "controller.kscript" as c
            Routes {
              Get(path: "/fetch/{id}", to: @c.fetch)
            }
            """));
        var app = new HttpApp(site.Root);
        int capacity = app.WorkerSlots.CurrentCount;
        Task<PageResult> Get(string id)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "GET";
            request.Path = "/fetch/" + id;
            return app.HandleAsync(request);
        }

        var timeout = TimeSpan.FromSeconds(5);
        var slow = Get("slow");
        string[] ids = ["a", "b", "c", "d"];
        try
        {
            await entered.Task.WaitAsync(timeout);
            var responses = await Task.WhenAll(ids.Select(Get)).WaitAsync(timeout);
            Assert.Equal(ids.Select(id => "/" + id), responses.Select(response => response.Body));
            Assert.False(slow.IsCompleted);
            Assert.Equal(capacity - 1, app.WorkerSlots.CurrentCount);
        }
        finally { release.Set(); }
        Assert.Equal("/slow", (await slow.WaitAsync(timeout)).Body);
        Assert.Equal(capacity, app.WorkerSlots.CurrentCount);
        Assert.Equal(new[] { "/a", "/b", "/c", "/d", "/slow" }, server.Requests.Select(request => request.Path).Order());
    }

    [Fact]
    public async Task WorkerBindingsKeepPathPrecedenceAndFreshValues()
    {
        using var site = new TempSite(("routes.kscript", """
            import KScript.Http
            Routes {
              Get(path: /p/{query}) { return "{$query}:{$request.path}" }
            }
            """));
        var app = new HttpApp(site.Root, null);
        await Parallel.ForEachAsync(Enumerable.Range(0, 128), async (id, _) =>
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "GET";
            request.Path = "/p/" + id;
            var result = await app.HandleAsync(request);
            Assert.Equal($"{id}:/p/{id}", result.Body);
        });
    }

    [Fact]
    public async Task BodylessControllerGetsSignedQueryCookiesAndPeerAddress()
    {
        using var site = new TempSite(("controller.kscript", """
            import KScript.Http
            fn details(request) => { valid: $request.has_valid_signature, tags: $request.input.tag, sid: $request.cookies.sid, ip: $request.ip }
            """), ("routes.kscript", """
            import KScript.Http
            import "controller.kscript" as c
            Routes {
              Get(path: "/details", to: @c.details)
            }
            """));
        var app = new HttpApp(site.Root);
        var request = new DefaultHttpContext().Request;
        request.Method = "get";
        request.Path = "/details";
        request.Headers.Cookie = "sid=abc";
        request.Headers["X-Forwarded-For"] = "192.0.2.7";
        request.HttpContext.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        string url = SignedUrls.Sign("/details?tag=a&tag=b", null);
        request.QueryString = new QueryString(url["/details".Length..]);
        var page = await app.HandleAsync(request);
        Assert.Equal(200, page.Status);
        var fields = Assert.IsType<ScriptMap>(Values.ParseJson(page.Body));
        Assert.Equal(true, fields["valid"]);
        Assert.Equal(new object[] { "a", "b" }, Assert.IsType<List<object>>(fields["tags"]));
        Assert.Equal("abc", fields["sid"]);
        Assert.Equal("127.0.0.1", fields["ip"]);

        request.QueryString = new QueryString(request.QueryString.Value.Replace("tag=a", "tag=c"));
        var changed = await app.HandleAsync(request);
        Assert.Equal(false, Assert.IsType<ScriptMap>(Values.ParseJson(changed.Body))["valid"]);
    }

    private sealed class BodyDetected : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    [Theory]
    [InlineData("length")]
    [InlineData("chunked")]
    [InlineData("feature")]
    [InlineData("form")]
    public async Task GetBodyDetectionStillReadsAndLimitsBytes(string source)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = "GET";
        byte[] bytes = "tag=a&tag=b"u8.ToArray();
        request.Body = new MemoryStream(bytes);
        switch (source)
        {
            case "length": request.ContentLength = bytes.Length; break;
            case "chunked": request.Headers.TransferEncoding = "chunked"; break;
            case "feature": request.HttpContext.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetected()); break;
            case "form": request.ContentType = "application/x-www-form-urlencoded"; break;
        }
        var (map, error) = await PageServer.ReadPageRequestAsync(request, false, bodyLimit: bytes.Length);
        Assert.Null(error);
        Assert.Equal("tag=a&tag=b", map["body"]);
        var form = Assert.IsType<ScriptMap>(map["form"]);
        if (source == "form") Assert.Equal(new object[] { "a", "b" }, Assert.IsType<List<object>>(form["tag"]));
        else Assert.Empty(form);

        request.Body.Position = 0;
        var refused = await PageServer.ReadPageRequestAsync(request, false, bodyLimit: bytes.Length - 1);
        Assert.Null(refused.Request);
        Assert.Equal(413, refused.Error.Status);
    }

    private sealed class WaitingApplication(Task ready) : IHttpApplication<DefaultHttpContext>
    {
        public List<string> Events { get; } = new();

        public DefaultHttpContext CreateContext(IFeatureCollection features) => new(features);

        public async Task ProcessRequestAsync(DefaultHttpContext context)
        {
            var map = await PageServer.BuildRequestAsync(context.Request);
            context.Response.OnStarting(() => { Events.Add("starting"); return Task.CompletedTask; });
            context.Response.OnCompleted(() => { Events.Add("completed"); return Task.CompletedTask; });
            await ready;
            Events.Add("ready");
            var headers = (ScriptMap)map["headers"];
            await PageServer.WriteTextAsync(context.Response, $"<p>{headers["host"]} {headers["content-length"]} ✓</p>");
        }

        public void DisposeContext(DefaultHttpContext context, Exception exception)
        {
            Assert.Null(exception);
            Events.Add("disposed");
        }
    }

    [Fact]
    public async Task BufferedResponseWaitsForHandlerAndFinishesCallbacks()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = new WaitingApplication(ready.Task);
        var pending = LeanServer.AnswerInMemoryAsync(app,
            "GET / HTTP/1.1\r\nHost: example.test\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
        Assert.False(pending.IsCompleted);
        ready.SetResult();
        string response = Encoding.UTF8.GetString(await pending);
        const string body = "<p>example.test 0 ✓</p>";
        Assert.Contains($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n", response);
        Assert.EndsWith("\r\n\r\n" + body, response);
        Assert.Equal(new[] { "ready", "starting", "completed", "disposed" }, app.Events);
    }
}
