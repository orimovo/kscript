using KScript.Http;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Tests;

/// <summary>
/// http.server_header: responses don't say that KScript answered them unless the project asks, everywhere or in
/// named environments, with or without the version. Served pages, routes, live streams and in-process @api() calls agree.
/// </summary>
public sealed class ServerHeaderTests
{
    private static ServerHeaderSetting Read(string json, out List<string> warnings)
    {
        ProjectConfig project = ProjectConfig.Parse($$"""{ "http": { "server_header": {{json}} } }""", "kscript.json");
        warnings = project.Warnings;
        return project.Http.ServerHeader;
    }

    [Fact]
    public void Nothing_is_sent_unless_the_project_asks()
    {
        ServerHeaderSetting setting = ProjectConfig.Parse("{ }", "kscript.json").Http.ServerHeader;
        Assert.Null(setting.ValueFor(null));
        Assert.Null(setting.ValueFor("local"));
        Assert.Null(setting.ValueFor("production"));
    }

    [Theory]
    [InlineData("false", null)]
    [InlineData("true", HttpIdentity.Product)]
    [InlineData("\"version\"", HttpIdentity.Product + "/")]
    public void One_value_sets_every_environment(string json, string expected)
    {
        ServerHeaderSetting setting = Read(json, out var warnings);
        Assert.Empty(warnings);
        foreach (string environment in new[] { null, "local", "production" })
        {
            string value = setting.ValueFor(environment);
            if (expected == null) Assert.Null(value);
            else Assert.StartsWith(expected, value);
        }
    }

    [Fact]
    public void The_version_is_the_running_kscript()
    {
        Assert.Equal(HttpIdentity.Product + "/" + HttpIdentity.Version, Read("\"version\"", out _).ValueFor(null));
        Assert.Matches(@"^\d+\.\d+\.\d+", HttpIdentity.Version);
    }

    [Fact]
    public void Named_environments_send_it_and_every_other_one_does_not()
    {
        ServerHeaderSetting setting = Read("""{ "local": "version", "Staging": true, "production": false }""", out var warnings);
        Assert.Empty(warnings);
        Assert.Equal(HttpIdentity.ProductWithVersion, setting.ValueFor("local"));
        // Environment names are matched as kscript --env matches them, whatever their case.
        Assert.Equal(HttpIdentity.Product, setting.ValueFor("staging"));
        Assert.Null(setting.ValueFor("production"));
        Assert.Null(setting.ValueFor("test"));
        Assert.Null(setting.ValueFor(null));
    }

    [Theory]
    [InlineData("\"KScript\"", "http.server_header should be false")]
    [InlineData("1", "http.server_header should be false")]
    [InlineData("null", "http.server_header should be false")]
    [InlineData("""{ "local": "yes" }""", "http.server_header.local should be false, true or \"version\"")]
    public void A_wrong_value_is_a_warning_that_lists_the_right_ones(string json, string warning)
    {
        ServerHeaderSetting setting = Read(json, out var warnings);
        Assert.Contains(warnings, w => w.StartsWith(warning, StringComparison.Ordinal));
        Assert.Null(setting.ValueFor("local"));
    }

    private static async Task<HttpResponseMessage> Serve(TempSite site, string environment, string path)
    {
        ProjectConfig project = ProjectConfig.Load(Path.Combine(site.Root, "kscript.json"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> server = HttpServer.RunAsync(project.SiteRoot, project, TestServer.FreePort(), "127.0.0.1", TextWriter.Null, stop.Token,
            started: address => started.TrySetResult(address), environment: environment);
        try
        {
            using var client = new HttpClient();
            HttpResponseMessage reply = await client.GetAsync(await started.Task.WaitAsync(stop.Token) + path, stop.Token);
            await reply.Content.LoadIntoBufferAsync();
            return reply;
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    private static string ServerOf(HttpResponseMessage reply) =>
        reply.Headers.TryGetValues("Server", out var values) ? string.Join(",", values) : null;

    private static TempSite Site(string setting) => new(
        ("kscript.json", setting == null ? """{ "name": "shop" }""" : $$"""{ "name": "shop", "http": { "server_header": {{setting}} } }"""),
        ("index.html", "<p>Shop</p>"),
        ("routes/api.kscript", """
            import KScript.Http
            Routes {
              Get(path: /ping) { return { ok: true } }
            }
            """));

    [Fact]
    public async Task Kscript_serve_sends_no_server_header_by_default()
    {
        using var site = Site(null);
        using var page = await Serve(site, null, "/");
        Assert.Contains("Shop", await page.Content.ReadAsStringAsync());
        Assert.Null(ServerOf(page));
        using var route = await Serve(site, "production", "/api/ping");
        Assert.Null(ServerOf(route));
    }

    [Fact]
    public async Task Kscript_serve_sends_the_header_the_environment_asks_for()
    {
        using var site = Site("""{ "local": "version", "staging": true }""");
        using (var local = await Serve(site, "local", "/"))
            Assert.Equal(HttpIdentity.ProductWithVersion, ServerOf(local));
        using (var staging = await Serve(site, "staging", "/api/ping"))
            Assert.Equal(HttpIdentity.Product, ServerOf(staging));
        using (var production = await Serve(site, "production", "/"))
            Assert.Null(ServerOf(production));
    }

    [Fact]
    public async Task Http_headers_and_a_response_still_choose_their_own_server_header()
    {
        using var site = new TempSite(
            ("kscript.json", """{ "name": "shop", "http": { "server_header": true, "headers": { "Server": "shop" } } }"""),
            ("index.html", "<p>Shop</p>"),
            ("own.html", """<respond header-server="my-app">own</respond>"""));
        using (var page = await Serve(site, null, "/"))
            Assert.Equal("shop", ServerOf(page));
        using (var own = await Serve(site, null, "/own"))
            Assert.Equal("my-app", ServerOf(own));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("true", HttpIdentity.Product)]
    [InlineData("\"version\"", HttpIdentity.Product + "/")]
    public void An_in_process_api_call_sees_what_the_served_site_would_send(string setting, string expected)
    {
        using var site = Site(setting);
        var output = new StringWriter();
        new Interpreter(KScriptHost.ForText(output)).RunText(
            "import KScript.Net\necho @api('/api/ping')->header('server') ?? 'none'", Path.Combine(site.Root, "client.kscript"));
        string server = output.ToString().Trim();
        if (expected == null) Assert.Equal("none", server);
        else Assert.StartsWith(expected, server);
    }
}
