using System.Net;
using KScript.Pages;
using KScript.Runtime;
using Microsoft.AspNetCore.Http;

namespace KScript.Tests;

public sealed class RequestMemoryTests
{
    [Fact]
    public async Task Script_routes_recover_after_each_oversized_request()
    {
        string fixture = Path.Combine(Conventions.CliConventionTests.RepoRoot(), "KScript.Tests", "TestData", "request-memory", "routes.kscript");
        using var root = new TempSite(("routes.kscript", File.ReadAllText(fixture)));
        var app = new KScript.Http.HttpApp(root.Root, null) { Production = true };
        app.Table();
        var site = new PageSite(root.Root) { RequestBudget = 4 * 1024 * 1024 };
        using var stop = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = PageServer.RunAsync(site, TestServer.FreePort(), "127.0.0.1", TextWriter.Null,
            app.HandleAsync, stop.Token, listening.SetResult);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(await listening.Task.WaitAsync(TimeSpan.FromSeconds(10))) };
            Assert.Equal("ready", await http.GetStringAsync("/ready"));
            foreach (string path in new[] { "/repeat", "/multiply", "/list", "/repeat" })
            {
                using var response = await http.GetAsync(path);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter.Delta);
                Assert.Equal("ready", await http.GetStringAsync("/ready"));
            }
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Theory]
    [InlineData("echo 'xy'->repeat(1000000)")]
    [InlineData("echo 'xy' * 1000000")]
    [InlineData("echo @range(1000000)")]
    [InlineData("$numbers = 0..1000000\necho $numbers")]
    [InlineData("for i in 0..500000 { $row = 'row ' + $i }")]
    public void Big_operations_stop_inside_the_request_even_without_a_timeout(string script)
    {
        using var request = RequestDeadline.StartRequest(null, default, 1024 * 1024);
        var interpreter = new Interpreter(new KScriptHost(TextWriter.Null), options: new InterpreterOptions { ShortLived = true });
        var error = Assert.Throws<KScriptException>(() => interpreter.RunText(script, "request.kscript"));
        Assert.Equal(ErrorTypes.Limit, error.Type);
        Assert.True(request.MemoryExceeded);
        Assert.True(request.Allocated < 2 * 1024 * 1024);
    }

    [Fact]
    public async Task Worker_switches_preserve_the_budget_and_a_new_request_starts_fresh()
    {
        using (var request = RequestDeadline.StartRequest(null, default, 1024 * 1024))
        {
            await Task.Run(() => GC.KeepAlive(new byte[600000]));
            Assert.True(request.Allocated >= 600000);
            Assert.Throws<KScriptException>(() => MemoryGuard.Before(600000));
        }
        MemoryGuard.Before(long.MaxValue);
        using var next = RequestDeadline.StartRequest(null, default, 1024 * 1024);
        MemoryGuard.Before(600000);
        Assert.False(next.MemoryExceeded);
    }

    [Fact]
    public void Pressure_reduces_concurrency_then_recovers_and_only_persistent_pressure_restarts()
    {
        int restarts = 0;
        using var memory = new ServerMemory(null, () => restarts++, monitor: false);
        memory.Update(0, 86, 100, false);
        Assert.True(memory.Enter());
        Assert.False(memory.Enter());
        Assert.Equal(1, memory.Active);
        memory.Leave();
        memory.Update(1000, 95, 100, false);
        Assert.False(memory.Enter());
        memory.Update(30000, 30, 100, false);
        Assert.True(memory.Enter());
        Assert.True(memory.Enter());
        memory.Leave();
        memory.Leave();
        memory.Update(31000, 95, 100, false);
        Assert.Equal(0, restarts);
        memory.Update(61000, 95, 100, false);
        memory.Update(62000, 95, 100, false);
        Assert.Equal(1, restarts);
        Assert.True(memory.Recycling);
        Assert.False(memory.Enter());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("*/*", false)]
    [InlineData("application/json, text/html;q=0.0", false)]
    [InlineData("application/json;type=text/html", false)]
    [InlineData("application/json;profile=\"a,text/html,b\"", false)]
    [InlineData("text/html;q=0, text/html;level=1;q=1", true)]
    [InlineData("text/html", true)]
    [InlineData("application/xhtml+xml, TEXT/HTML; charset=utf-8; q=0.9", true)]
    public async Task Only_explicit_html_clients_receive_the_prebuilt_busy_page(string accept, bool html)
    {
        using var memory = new ServerMemory(null, null, monitor: false);
        long length = 0;
        foreach (string method in new[] { "GET", "HEAD" })
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = "/private";
            if (accept != null) context.Request.Headers.Accept = accept;
            using var body = new MemoryStream();
            context.Response.Body = body;
            await memory.Reject(context);
            var response = context.Response;
            Assert.Equal(503, response.StatusCode);
            Assert.Equal("Accept", response.Headers.Vary.ToString());
            Assert.Equal("no-store", response.Headers.CacheControl.ToString());
            Assert.Equal("1", response.Headers.RetryAfter.ToString());
            Assert.Equal(html ? "text/html; charset=utf-8" : "text/plain; charset=utf-8", response.ContentType);
            if (method == "GET")
            {
                length = body.Length;
                Assert.InRange(length, 1, 2048);
                string text = System.Text.Encoding.UTF8.GetString(body.ToArray());
                Assert.DoesNotContain("private", text);
                if (html) Assert.Contains("<h1>Service temporarily unavailable</h1>", text);
                else Assert.Equal("Service temporarily unavailable. Please retry shortly.\n", text);
            }
            else Assert.Equal(0, body.Length);
            Assert.Equal(length, response.ContentLength);
        }
    }

    [Theory]
    [InlineData(90, false, "heap-pressure")]
    [InlineData(10, true, "system-pressure")]
    public async Task Admission_logs_distinguish_pressure_and_bound_request_data(int heap, bool highLoad, string cause)
    {
        using var log = new StringWriter();
        using var memory = new ServerMemory(log, null, monitor: false);
        memory.Update(0, heap, 100, highLoad);
        Assert.True(memory.Enter());
        Assert.False(memory.Enter());
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/test\r\n" + new string('x', 4096);
        await memory.Reject(context);
        memory.Leave();
        string line = log.ToString().TrimEnd();
        Assert.StartsWith($"cause={cause} 503 busy: GET /test__", line);
        Assert.True(line.Length < 512);
        Assert.Matches(@" allocated=0 budget=0 heap=\d+ limit=\d+ active=1$", line);
    }

    [Fact]
    public async Task System_pressure_can_stop_a_request_well_below_its_budget()
    {
        using var log = new StringWriter();
        using var memory = new ServerMemory(log, null, monitor: false);
        using var request = RequestDeadline.StartRequest(null, default, 256 * MemoryGuard.MiB);
        var original = MemoryGuard.Memory;
        try
        {
            MemoryGuard.Memory = () => (950, 900);
            Assert.Throws<KScriptException>(() => request.CheckAllocation(MemoryGuard.Every));
        }
        finally { MemoryGuard.Memory = original; }
        await memory.Reject(new DefaultHttpContext(), request);
        Assert.True(request.Allocated < request.Budget);
        Assert.StartsWith("cause=system-pressure 503 request memory limit:", log.ToString());
    }

    [Fact]
    public async Task Allocation_limit_survives_a_second_check_and_is_logged_separately()
    {
        using var log = new StringWriter();
        using var memory = new ServerMemory(log, null, monitor: false);
        using var request = RequestDeadline.StartRequest(null, default, 1024 * 1024);
        Assert.Throws<KScriptException>(() => MemoryGuard.Before(long.MaxValue));
        Assert.Throws<KScriptException>(() => MemoryGuard.Before(100000));
        await memory.Reject(new DefaultHttpContext(), request);
        Assert.StartsWith("cause=allocation-limit 503 request memory limit:", log.ToString());
    }

    [Fact]
    public async Task Out_of_memory_closes_admission_briefly_and_respects_head()
    {
        using var log = new StringWriter();
        using var memory = new ServerMemory(log, null, monitor: false);
        var context = new DefaultHttpContext();
        context.Request.Method = "HEAD";
        context.Response.Body = new MemoryStream();
        await memory.Reject(context, exhausted: true);
        Assert.StartsWith("cause=out-of-memory 503 out of memory: HEAD", log.ToString());
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Equal("1", context.Response.Headers.RetryAfter.ToString());
        Assert.Equal(0, context.Response.Body.Length);
        Assert.False(memory.Enter());
        memory.Update(Environment.TickCount64 + 2000, 20, 100, false);
        Assert.True(memory.Enter());
        memory.Leave();
    }

    [Fact]
    public async Task A_busy_page_returns_a_small_503_with_diagnostics_and_other_requests_keep_working()
    {
        using var root = new TempSite(("_500.html", "custom error"));
        var site = new PageSite(root.Root) { RequestBudget = 1024 * 1024, RequestTimeout = null };
        var log = new StringWriter();
        using var stop = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = PageServer.RunAsync(site, TestServer.FreePort(), "127.0.0.1", log, async request =>
        {
            if (request.Path == "/large")
            {
                started.SetResult();
                await finish.Task;
                MemoryGuard.Before(2000000);
            }
            if (request.Path == "/oom")
                return new PageResult { Status = 500, Failure = new Exception("wrapped", new OutOfMemoryException()) };
            return new PageResult { Body = "fine" };
        }, stop.Token, listening.SetResult);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(await listening.Task.WaitAsync(TimeSpan.FromSeconds(10))) };
            var large = http.GetAsync("/large?private=value");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("fine", await http.GetStringAsync("/small"));
            finish.SetResult();
            using var busy = await large;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), busy.Headers.RetryAfter.Delta);
            Assert.True(busy.Headers.CacheControl.NoStore);
            Assert.DoesNotContain("custom error", await busy.Content.ReadAsStringAsync());
            Assert.Equal("fine", await http.GetStringAsync("/small"));
            using var oom = await http.GetAsync("/oom");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, oom.StatusCode);
            Assert.Contains("ok", await http.GetStringAsync(PageServer.HealthPath));
        }
        finally
        {
            finish.TrySetResult();
            stop.Cancel();
            await server;
        }
        Assert.Contains("cause=request-budget 503 request memory limit: GET /large allocated=", log.ToString());
        Assert.Contains("heap=", log.ToString());
        Assert.Contains("active=", log.ToString());
        Assert.DoesNotContain("private=value", log.ToString());
    }

    [Fact]
    public void An_out_of_memory_error_survives_script_error_conversion()
    {
        using var request = RequestDeadline.StartRequest(null, default, 1024 * 1024);
        var error = ErrorReport.ToKScript(new OutOfMemoryException());
        Assert.Equal(ErrorTypes.Limit, error.Type);
        Assert.True(request.MemoryExceeded);
        Assert.True(request.OutOfMemory);
    }

    [Fact]
    public void An_unsupervised_server_reopens_after_sustained_pressure()
    {
        using var memory = new ServerMemory(null, null, monitor: false);
        memory.Update(0, 99, 100, true);
        memory.Update(60000, 99, 100, true);
        Assert.False(memory.Enter());
        Assert.False(memory.Recycling);
        memory.Update(61000, 10, 100, false);
        Assert.True(memory.Enter());
        memory.Leave();
    }

    [Fact]
    public async Task A_large_render_is_stopped_and_the_next_page_is_served()
    {
        using var root = new TempSite(("big.html", "<for each=\"n\" in=\"5000\">" + new string('x', 4096) + "</for>"),
            ("small.html", "<p>OK</p>"));
        var site = new PageSite(root.Root) { RequestBudget = 4 * 1024 * 1024 };
        using var stop = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = PageServer.RunAsync(site, TestServer.FreePort(), "127.0.0.1", null, null, stop.Token, listening.SetResult);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(await listening.Task.WaitAsync(TimeSpan.FromSeconds(10))) };
            using var large = await http.GetAsync("/big");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, large.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), large.Headers.RetryAfter.Delta);
            Assert.Contains("OK", await http.GetStringAsync("/small"));
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }
}
