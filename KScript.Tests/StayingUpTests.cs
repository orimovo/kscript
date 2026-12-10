using System.Net;
using System.Text;

using KScript.Http;
using KScript.Mail;
using KScript.Net;
using KScript.Pages;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// How a served site stays up when something goes badly wrong: the supervisor that starts it again after a crash
/// (serve.restart), the stop for a request when memory runs low, /_health, the site's own _500.html, and failures sent
/// to the log providers (a webhook, Sentry, mail, a file).
/// </summary>
public sealed class StayingUpTests
{
    private static async Task Serve(TempSite site, Func<HttpClient, Task> test, bool production = false, StringWriter log = null)
    {
        ProjectConfig project = File.Exists(Path.Combine(site.Root, ProjectConfig.FileName)) ? ProjectConfig.FindAndLoad(site.Root) : null;
        using var stop = new CancellationTokenSource();
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = HttpServer.RunAsync(site.Root, project, TestServer.FreePort(), "127.0.0.1", log, stop.Token,
            started: url => listening.SetResult(url), production: production);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(await listening.Task.WaitAsync(TimeSpan.FromSeconds(10))) };
            await test(http);
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    private const string FailingRoutes = "import KScript.Http\nRoutes {\n  Get(path: /boom) { throw Error \"the till is empty\" }\n  Get(path: /fine) { return 'fine' }\n}\n";

    #region The supervisor

    [Fact]
    public void Only_a_crash_starts_the_site_again()
    {
        Assert.False(ServeSupervisor.Crashed(0));
        Assert.False(ServeSupervisor.Crashed(ExitCodes.Failed));
        Assert.False(ServeSupervisor.Crashed(ExitCodes.Usage));
        Assert.False(ServeSupervisor.Crashed(ExitCodes.Interrupted));
        Assert.True(ServeSupervisor.Crashed(ExitCodes.Internal));
        Assert.True(ServeSupervisor.Crashed(134)); // SIGABRT: a stack overflow
        Assert.True(ServeSupervisor.Crashed(137)); // SIGKILL: the system's out-of-memory killer
        Assert.True(ServeSupervisor.Crashed(unchecked((int)0xC00000FD))); // a stack overflow on Windows
    }

    [Fact]
    public void Production_is_supervised_unless_serve_restart_says_no()
    {
        Func<string, string> none = _ => null;
        Assert.True(ServeSupervisor.Wanted(null, production: true, none));
        Assert.False(ServeSupervisor.Wanted(null, production: false, none));
        Assert.False(ServeSupervisor.Wanted(ServeSettings.No, production: true, none));
        Assert.True(ServeSupervisor.Wanted(ServeSettings.OnFailure, production: false, none));
        // The site it starts serves itself.
        Assert.False(ServeSupervisor.Wanted(null, production: true, name => name == ServeSupervisor.Variable ? "1" : null));
        Assert.True(ServeSupervisor.IsRestart(name => name == ServeSupervisor.Variable ? ServeSupervisor.Restarted : null));
        Assert.True(ServeSupervisor.IsSupervisor(name => name == ServeSupervisor.SupervisorVariable ? "1" : null));
    }

    [Fact]
    public void The_small_kscript_beside_kscript_full_supervises_the_site()
    {
        string folder = Path.Combine("opt", "kscript", "bin");
        string full = Path.Combine(folder, "kscript-full"), small = Path.Combine(folder, "kscript");
        Func<string, bool> both = path => path == full || path == small;
        Assert.Equal(small, ServeSupervisor.SmallSupervisor((full, Array.Empty<string>()), both));
        Assert.Equal(small + ".exe", ServeSupervisor.SmallSupervisor((full + ".exe", Array.Empty<string>()), path => path == small + ".exe"));
        // No small kscript there: kscript-full supervises, as before.
        Assert.Null(ServeSupervisor.SmallSupervisor((full, Array.Empty<string>()), path => path == full));
        // A build run another way (dotnet KScript.dll, or a binary not named kscript-full) supervises itself.
        Assert.Null(ServeSupervisor.SmallSupervisor(("dotnet", new[] { Path.Combine(folder, "KScript.dll") }), both));
        Assert.Null(ServeSupervisor.SmallSupervisor((Path.Combine(folder, "KScript"), Array.Empty<string>()), _ => true));
    }

    [Fact]
    public void Serve_restart_is_read_from_kscript_json()
    {
        var config = ProjectConfig.Parse("""{ "serve": { "restart": "no" } }""", Path.Combine(Path.GetTempPath(), ProjectConfig.FileName));
        Assert.Equal(ServeSettings.No, config.Serve.Restart);
        Assert.Empty(config.Errors);
        config = ProjectConfig.Parse("""{ "serve": { "restart": "always" } }""", Path.Combine(Path.GetTempPath(), ProjectConfig.FileName));
        Assert.Null(config.Serve.Restart);
        Assert.Contains("serve.restart should be on_failure or no, not 'always'.", config.Errors);
    }

    [Fact]
    public void The_site_is_started_with_the_same_command()
    {
        var cli = new CommandLine { Out = TextWriter.Null, Error = TextWriter.Null };
        Assert.Equal(new[] { "serve", "site", "--port", "80", "--env", "production" }, cli.ServeChildArgs(new[] { "site", "--port", "80" }, compiled: false, "production"));
        // A compiled site adds its main page itself.
        Assert.Equal(new[] { "--port", "80", "--env", "production" }, cli.ServeChildArgs(new[] { "/app/index.html", "--port", "80" }, compiled: true, "production"));
    }

    /// <summary>Runs the supervisor over a shell script standing in for the site, with no waits between starts.</summary>
    private static (int Code, string Error, List<TimeSpan> Waits) Supervise(string script)
    {
        var error = new StringWriter();
        var waits = new List<TimeSpan>();
        int code = ServeSupervisor.Run("/bin/sh", new[] { "-c", script }, error, (delay, _) => waits.Add(delay));
        return (code, error.ToString(), waits);
    }

    [Fact]
    public void A_site_that_crashes_is_started_again_and_one_that_stops_is_not()
    {
        if (OperatingSystem.IsWindows()) return;
        using var site = new TempSite();
        string count = Path.Combine(site.Root, "starts");
        string seen = Path.Combine(site.Root, "seen");
        // Killed by the system twice, then stops normally (as after Ctrl+C or SIGTERM).
        var (code, error, waits) = Supervise(
            $"echo x >> '{count}'; echo \"$KSCRIPT_SUPERVISED ${{KSCRIPT_SUPERVISOR:-none}}\" >> '{seen}'; " +
            $"if [ $(wc -l < '{count}') -lt 3 ]; then kill -9 $$; fi; exit 0");
        Assert.Equal(0, code);
        Assert.Equal(3, File.ReadAllLines(count).Length);
        // The first start applies migrations; a restart doesn't. The site never thinks it is the supervisor.
        Assert.Equal(new[] { "1 none", "restart none", "restart none" }, File.ReadAllLines(seen));
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, waits);
        Assert.Contains("The site stopped unexpectedly. Starting it again in 1 second.", error);
        Assert.Contains("Starting it again in 2 seconds.", error);
        Assert.Contains("most likely because the machine ran out of memory", error);

        // A mistake kscript reports before serving (a wrong setting, a port in use) isn't started again.
        (code, error, waits) = Supervise("echo 'serve.port should be a number.' >&2; exit 2");
        Assert.Equal(2, code);
        Assert.Empty(waits);
        Assert.Equal("serve.port should be a number.\n", error.Replace("\r\n", "\n"));
    }

    [Fact]
    public void The_wait_doubles_up_to_thirty_seconds_and_starts_again_once_the_site_settles()
    {
        if (OperatingSystem.IsWindows()) return;
        using var site = new TempSite();
        string count = Path.Combine(site.Root, "starts");
        TimeSpan settled = ServeSupervisor.Settled;
        try
        {
            var (_, _, waits) = Supervise($"echo x >> '{count}'; [ $(wc -l < '{count}') -lt 8 ] && kill -9 $$; exit 0");
            Assert.Equal(new[] { 1, 2, 4, 8, 16, 30, 30 }, waits.Select(w => (int)w.TotalSeconds));

            // A site that stayed up for a minute before it crashed is started again after the first wait.
            File.Delete(count);
            ServeSupervisor.Settled = TimeSpan.Zero;
            (_, _, waits) = Supervise($"echo x >> '{count}'; [ $(wc -l < '{count}') -lt 4 ] && kill -9 $$; exit 0");
            Assert.Equal(new[] { 1, 1, 1 }, waits.Select(w => (int)w.TotalSeconds));
        }
        finally
        {
            ServeSupervisor.Settled = settled;
        }
    }

    [Fact]
    public void What_the_runtime_says_as_it_crashes_goes_to_a_crash_report_not_the_log()
    {
        if (OperatingSystem.IsWindows()) return;
        using var site = new TempSite();
        string count = Path.Combine(site.Root, "starts");
        var (code, error, _) = Supervise(
            $"echo x >> '{count}'; [ $(wc -l < '{count}') -gt 1 ] && exit 0; " +
            "echo 'Serving the site.' >&2; echo 'Stack overflow.' >&2; echo '   at KScript.Runtime.Values.ToStr(System.Object)' >&2; kill -ABRT $$");
        Assert.Equal(0, code);
        Assert.Contains("Serving the site.", error);
        Assert.DoesNotContain("Stack overflow.", error);
        Assert.DoesNotContain("System.Object", error);
        Assert.Contains("kscript ran out of stack space", error);
        Assert.Contains("crash report", error);
        string report = new DirectoryInfo(CrashReports.Folder!).GetFiles("crash-*.txt").OrderByDescending(f => f.LastWriteTimeUtc).First().FullName;
        Assert.Contains(Path.GetFileName(report), error.Replace("\n", string.Empty).Replace(" ", string.Empty));
        Assert.Contains("at KScript.Runtime.Values.ToStr(System.Object)", File.ReadAllText(report));
    }

    #endregion

    #region Memory

    [Fact]
    public void A_request_still_asking_for_memory_when_the_server_is_nearly_out_is_stopped()
    {
        long every = MemoryGuard.Every;
        var memory = MemoryGuard.Memory;
        try
        {
            MemoryGuard.Every = 1024 * 1024;
            const string script = "for i in 1..200000 { $row = 'row ' + $i }";
            var host = new KScriptHost(new StringWriter());

            // Plenty of memory: the request runs to the end.
            MemoryGuard.Memory = () => (100, 900);
            new Interpreter(host, options: new InterpreterOptions { ShortLived = true }).RunText(script, "big.kscript");

            // Above the collector's high-load mark: the request asking for more is the one stopped.
            MemoryGuard.Memory = () => (950, 900);
            var stopped = Assert.Throws<KScriptException>(() => new Interpreter(host, options: new InterpreterOptions { ShortLived = true }).RunText(script, "big.kscript"));
            Assert.Equal(ErrorTypes.Limit, stopped.Type);
            Assert.StartsWith("The server was nearly out of memory, so this request was stopped while it was still asking for more", stopped.Message);

            // A script that isn't answering a request is never stopped for it.
            new Interpreter(host).RunText(script, "big.kscript");
        }
        finally
        {
            MemoryGuard.Every = every;
            MemoryGuard.Memory = memory;
        }
    }

    #endregion

    #region /_health and _500.html

    [Fact]
    public async Task Health_answers_ok_without_running_anything()
    {
        using var site = new TempSite(("routes.kscript", FailingRoutes));
        var log = new StringWriter();
        await Serve(site, async http =>
        {
            using var health = await http.GetAsync(PageServer.HealthPath);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Equal("""{"status":"ok"}""", await health.Content.ReadAsStringAsync());
            Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);
            Assert.True(health.Headers.CacheControl?.NoStore);
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, PageServer.HealthPath));
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        }, log: log);
        Assert.DoesNotContain("/_health", log.ToString());
    }

    [Fact]
    public async Task In_production_a_failed_page_shows_the_sites_own_500_page()
    {
        using var site = new TempSite(
            ("routes.kscript", FailingRoutes),
            ("_layout.html", "<html><body><main>{$content}</main></body></html>"),
            ("_500.html", "<h1>Sorry, {$request.path} broke</h1>"));
        var log = new StringWriter();
        await Serve(site, async http =>
        {
            using var broken = await http.GetAsync("/boom");
            Assert.Equal(HttpStatusCode.InternalServerError, broken.StatusCode);
            string html = await broken.Content.ReadAsStringAsync();
            Assert.Contains("<h1>Sorry, /boom broke</h1>", html);
            Assert.DoesNotContain("the till is empty", html);
            // Everyone else is still served.
            Assert.Equal("fine", await http.GetStringAsync("/fine"));
        }, production: true, log: log);
        Assert.Contains("the till is empty", log.ToString());

        // While working on the site the error itself is shown, not the page.
        await Serve(site, async http =>
        {
            string html = await (await http.GetAsync("/boom")).Content.ReadAsStringAsync();
            Assert.Contains("the till is empty", html);
            Assert.DoesNotContain("Sorry", html);
        });
    }

    [Fact]
    public async Task A_500_page_that_fails_too_falls_back_to_the_plain_one()
    {
        using var site = new TempSite(("routes.kscript", FailingRoutes), ("_500.html", "<h1>{$nope->upper()}</h1>"));
        var log = new StringWriter();
        await Serve(site, async http =>
        {
            using var broken = await http.GetAsync("/boom");
            Assert.Equal(HttpStatusCode.InternalServerError, broken.StatusCode);
            Assert.Contains(PageServer.HiddenErrorMessage, await broken.Content.ReadAsStringAsync());
        }, production: true, log: log);
        Assert.Contains("_500.html failed too, so the plain error page was sent.", log.ToString());
    }

    #endregion

    #region Reporting failures

    [Fact]
    public async Task Failures_go_to_the_log_providers_in_the_settings()
    {
        using var site = new TempSite(
            ("routes.kscript", FailingRoutes),
            (ProjectConfig.FileName, """{ "config": { "logging": { "providers": [{ "type": "file", "path": "logs/errors.log", "format": "json", "level": "error" }] } } }"""));
        await Serve(site, async http =>
        {
            Assert.Equal(HttpStatusCode.InternalServerError, (await http.GetAsync("/boom?x=1")).StatusCode);
            Assert.Equal("fine", await http.GetStringAsync("/fine"));
        }, production: true);
        // The server stopping sends what was queued.
        string line = File.ReadAllLines(Path.Combine(site.Root, "logs", "errors.log")).Single();
        var entry = (ScriptMap)Values.ParseJson(line);
        Assert.Equal("error", entry["level"]);
        Assert.Equal("http", entry["category"]);
        Assert.Equal("GET /boom failed: the till is empty", entry["message"]);
        Assert.Equal("GET", entry["method"]);
        Assert.Equal("/boom", entry["path"]);
        Assert.Equal(500.0, entry["status"]);
        Assert.Equal("Error", entry["type"]);
        Assert.EndsWith("routes.kscript", (string)entry["file"]);
        Assert.Equal(3.0, entry["line"]);
    }

    [Fact]
    public void A_site_without_log_providers_reports_nothing()
    {
        using var site = new TempSite();
        Assert.Null(ServerErrors.For(new PageSite(site.Root), null));
    }

    [Fact]
    public void A_full_queue_counts_what_it_left_out()
    {
        LogEntry entry = ServerErrors.Entry(new KScriptException("out of stock", ErrorTypes.Limit), "POST", "/cart", 500, left: 12);
        Assert.Equal(12.0, entry.Fields["left_out"]);
        Assert.Equal("POST /cart failed: out of stock", entry.Message);
        Assert.Equal(LogLevel.Error, entry.Level);
    }

    [Fact]
    public void The_server_finds_log_provider_types_without_an_import()
    {
        // Every kind a built-in package adds is in the table the server's reports use, and the table names no others.
        var registry = PackageRegistry.Default;
        var added = registry.Names.Select(registry.Get).Where(p => p != null)
            .SelectMany(p => p.LogProviders.Keys.Select(type => (type, p.Name))).ToList();
        Assert.Equal(added.OrderBy(a => a.type).Select(a => $"{a.type}={a.Name}"),
            PackageRegistry.LogProviderPackages.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
        Assert.Equal("sentry", registry.LogProvider("sentry")!.Type);
        Assert.Null(registry.LogProvider("carrier-pigeon"));
    }

    [Fact]
    public void Sentry_events_go_to_the_projects_envelope_address()
    {
        var (envelope, key) = SentryLogProvider.Parse("https://abc123@o42.ingest.sentry.io/7", "logging.providers[0]");
        Assert.Equal("https://o42.ingest.sentry.io/api/7/envelope/", envelope.ToString());
        Assert.Equal("abc123", key);
        (envelope, _) = SentryLogProvider.Parse("http://abc@sentry.example.com:9000/tools/sentry/3", "x");
        Assert.Equal("http://sentry.example.com:9000/tools/sentry/api/3/envelope/", envelope.ToString());
        var wrong = Assert.Throws<KScriptException>(() => SentryLogProvider.Parse("https://o42.ingest.sentry.io/7", "logging.providers[0]"));
        Assert.Equal("logging.providers[0]: the Sentry DSN should look like https://KEY@o0.ingest.sentry.io/PROJECT.", wrong.Message);
    }

    [Fact]
    public void A_failure_is_a_sentry_event_with_its_type_file_and_line()
    {
        LogEntry entry = ServerErrors.Entry(new KScriptException("the till is empty") { File = "/site/routes.kscript", Line = 3 }, "GET", "/boom", 500, 0);
        string[] lines = SentryLogProvider.Envelope(entry, "https://abc@o1.ingest.sentry.io/7", environment: "production").Split('\n');
        Assert.Contains("\"dsn\":\"https://abc@o1.ingest.sentry.io/7\"", lines[0]);
        Assert.Equal("{\"type\":\"event\"}", lines[1]);
        var ev = (ScriptMap)Values.ParseJson(lines[2]);
        Assert.Equal("error", ev["level"]);
        Assert.Equal("http", ev["logger"]);
        Assert.Equal("production", ev["environment"]);
        var exception = (ScriptMap)((List<object>)((ScriptMap)ev["exception"])["values"])[0];
        Assert.Equal("Error", exception["type"]);
        Assert.Equal("GET /boom failed: the till is empty", exception["value"]);
        var frame = (ScriptMap)((List<object>)((ScriptMap)exception["stacktrace"])["frames"])[0];
        Assert.Equal("/site/routes.kscript", frame["filename"]);
        Assert.Equal(3.0, frame["lineno"]);
        Assert.Equal("/boom", ((ScriptMap)ev["request"])["url"]);
    }

    [Fact]
    public async Task Sentry_gets_each_failure_from_the_server()
    {
        var bodies = new List<string>();
        var headers = new List<string>();
        using var sentry = new TestServer((request, body) =>
        {
            lock (bodies)
            {
                bodies.Add(body);
                headers.Add(request.Headers["X-Sentry-Auth"] ?? string.Empty);
            }
            return (200, "{}", "application/json");
        });
        using var site = new TempSite(
            ("routes.kscript", FailingRoutes),
            (ProjectConfig.FileName, """{ "config": { "logging": { "providers": [{ "type": "sentry", "dsn_env": "TEST_STAYING_UP_DSN", "level": "error", "environment": "production" }] } } }"""));
        var log = new StringWriter();
        Environment.SetEnvironmentVariable("TEST_STAYING_UP_DSN", $"http://pubkey@localhost:{sentry.Port}/5");
        try
        {
            await Serve(site, async http => await http.GetAsync("/boom"), production: true, log: log);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEST_STAYING_UP_DSN", null);
        }
        Assert.True(bodies.Count == 1, log.ToString());
        string sent = bodies[0];
        Assert.Contains("the till is empty", sent);
        Assert.StartsWith("Sentry sentry_version=7, sentry_key=pubkey, sentry_client=kscript/", headers[0]);
    }

    [Fact]
    public void Mail_gathers_entries_into_one_email_at_most_every_few_minutes()
    {
        using var site = new TempSite((ProjectConfig.FileName, """{ "config": { "mail": { "driver": "fake", "from": "site@example.com" } } }"""));
        var host = new KScriptHost(TextWriter.Null) { WorkingDirectory = site.Root };
        var interpreter = new Interpreter(host);
        var provider = new MailLogProvider(new LogProviderContext
        {
            Options = new ScriptMap { ["to"] = "ops@example.com", ["every"] = "5m" },
            Interpreter = interpreter,
            Where = "logging.providers[0]",
        });
        var now = new DateTime(2026, 12, 9, 22, 0, 0, DateTimeKind.Utc);
        provider.Clock = () => now;
        FakeMailer mail = FakeMailer.Start(host);

        provider.Write(ServerErrors.Entry(new KScriptException("the till is empty"), "GET", "/boom", 500, 0));
        provider.Write(ServerErrors.Entry(new KScriptException("no stock"), "POST", "/cart", 500, 0));
        provider.Flush();
        Assert.Single(mail.Messages);
        ScriptMap sent = mail.Messages[0];
        Assert.Equal("[error] GET /boom failed: the till is empty (and 1 more)", sent["subject"]);
        Assert.Contains("POST /cart failed: no stock", (string)sent["text"]);
        Assert.Equal("site@example.com", sent["from"]);

        // Another failure a minute later waits for the five minutes to pass.
        now = now.AddMinutes(1);
        provider.Write(ServerErrors.Entry(new KScriptException("again"), "GET", "/boom", 500, 0));
        provider.Flush();
        Assert.Single(mail.Messages);
        now = now.AddMinutes(5);
        provider.Flush();
        Assert.Equal(2, mail.Messages.Count);

        var missing = Assert.Throws<KScriptException>(() => new MailLogProvider(new LogProviderContext { Interpreter = interpreter, Where = "logging.providers[0]" }));
        Assert.Equal("logging.providers[0] needs to: the address (or list of addresses) to email.", missing.Message);
    }

    #endregion
}
