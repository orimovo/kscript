using KScript;
using KScript.Http;
using KScript.Pages;
using KScript.Runtime;
using KScript.Output;
using KScript.Tests;

/// <summary>The per-request work kscript serve keeps small: route info, text joins and the production request log.</summary>
public class ServeSetupTests
{
    [Fact]
    public void Plain_responses_allocate_extra_headers_and_cookies_only_when_written()
    {
        var response = HttpResponse.Text("ok");
        var page = new PageResult();
        Assert.False(response.HasHeaders);
        Assert.False(page.HasHeaders);
        Assert.False(page.HasCookies);
        Assert.Null(PageServer.ResponseProblem(page));
        response.Headers["X-Value"] = "one";
        page.Headers["X-Value"] = "two";
        page.Cookies.Add("session=example");
        Assert.True(response.HasHeaders);
        Assert.True(page.HasHeaders);
        Assert.True(page.HasCookies);
        Assert.Equal("one", response.Headers["x-value"]);
        Assert.Equal("two", page.Headers["x-value"]);
        Assert.Null(PageServer.ResponseProblem(page));
        page.Cookies.Add("bad\nvalue");
        Assert.NotNull(PageServer.ResponseProblem(page));
    }

    [Fact]
    public void Finishing_a_request_still_runs_each_cookie_hook_once_in_order()
    {
        var request = new ScriptMap();
        Assert.Null(RequestHooks.FinishIfAny(request));
        RequestHooks.OnFinish(request, () => new[] { "a=1" });
        RequestHooks.OnFinish(request, () => null);
        RequestHooks.OnFinish(request, () => new[] { "b=2" });
        Assert.Equal(new[] { "a=1", "b=2" }, RequestHooks.FinishIfAny(request));
        Assert.Empty(RequestHooks.Finish(request));
        Assert.NotSame(RequestHooks.Finish(request), RequestHooks.Finish(request));
    }

    [Fact]
    public void EachRequestGetsItsOwnCopyOfTheRouteInfo()
    {
        var route = new Route { Methods = new[] { "GET" }, Pattern = new RoutePattern("/people/{id}"), Name = "people.show" };

        ScriptMap first = RouteCatalog.RequestInfo(route);
        // A script that changes its request's route info...
        first["name"] = "changed";
        ((List<object>)first["methods"]).Clear();
        ((List<object>)first["parameters"]).Add("extra");

        // ...leaves the next request's as the route says.
        ScriptMap second = RouteCatalog.RequestInfo(route);
        Assert.Equal("people.show", second["name"]);
        Assert.Equal(new object[] { "GET", "HEAD" }, (List<object>)second["methods"]);
        Assert.Equal(new object[] { "id" }, (List<object>)second["parameters"]);
        Assert.Equal(RouteCatalog.HttpInfo(route, null).Keys, second.Keys);
    }

    [Fact]
    public void RouteListsCanBeSerialisedBeforeBeingReadAndMutated()
    {
        var route = new Route { Methods = new[] { "GET" }, Pattern = new RoutePattern("/people/{id}") };
        string expected = Values.ToJson(RouteCatalog.HttpInfo(route, null));
        Parallel.For(0, 32, _ =>
        {
            var info = RouteCatalog.RequestInfo(route);
            Assert.Equal(expected, Values.ToJson(info));
            var methods = Assert.IsType<List<object>>(info["methods"]);
            methods.Clear();
            Assert.Same(methods, info["methods"]);
            Assert.NotEqual(expected, Values.ToJson(info));
        });
        Assert.Equal(expected, Values.ToJson(RouteCatalog.RequestInfo(route)));
    }

    [Theory]
    [InlineData(42d)]
    [InlineData(-7d)]
    [InlineData(0d)]
    [InlineData(2.5d)]
    [InlineData(1e20)]
    [InlineData(9007199254740991d)]
    [InlineData(-9007199254740991d)]
    [InlineData(9d)]
    [InlineData(10d)]
    [InlineData(-10d)]
    [InlineData(1000000d)]
    public void TextJoinedToANumberReadsAsTheNumbersOwnText(double number)
    {
        Assert.Equal("Item " + Values.ToStr(number), Values.JoinText("Item ", number, textFirst: true));
        Assert.Equal(Values.ToStr(number) + " items", Values.JoinText(" items", number, textFirst: false));
    }

    [Fact]
    public void EachCharacterHtmlEscapesIsFoundAtEveryPlaceInTextsOfEveryLength()
    {
        // Short texts are checked a vector at a time, from both ends: every place must still be seen.
        for (int length = 0; length <= 20; length++)
        {
            string plain = new string('a', length);
            Assert.False(Values.NeedsEscape(plain), $"length {length}");
            for (int at = 0; at < length; at++)
            {
                foreach (char special in "<>&\"'")
                {
                    string text = plain.Remove(at, 1).Insert(at, special.ToString());
                    Assert.True(Values.NeedsEscape(text), $"{special} at {at} of {length}");
                }
                // Neighbours of the five, and characters whose low byte is one of them, are not.
                foreach (char other in "=;%#(\u013c\u0122")
                    Assert.False(Values.NeedsEscape(plain.Remove(at, 1).Insert(at, other.ToString())), $"{other} at {at} of {length}");
            }
        }
    }

    [Fact]
    public void TwoTextsJoinWholeWhateverTheirLengths()
    {
        for (int first = 0; first <= 20; first++)
        {
            for (int second = 0; second <= 20; second++)
            {
                string a = string.Concat(Enumerable.Range(0, first).Select(i => (char)('a' + i))), b = string.Concat(Enumerable.Range(0, second).Select(i => (char)('A' + i)));
                Assert.Equal(a + b, Values.Join(a, b));
            }
        }
    }

    [Fact]
    public void TextJoinedToAnythingElseReadsAsBefore()
    {
        Assert.Equal("Hello Ada", Values.JoinText("Hello ", "Ada", textFirst: true));
        Assert.Equal("true!", Values.JoinText("!", true, textFirst: false));
        Assert.Equal("nothing: " + Values.ToStr(null), Values.JoinText("nothing: ", null, textFirst: true));
    }

    [Fact]
    public void TheProductionRequestLogWritesEveryLineInOrder()
    {
        var target = new StringWriter();
        using (var log = new BatchedLog(target))
        {
            for (int i = 0; i < 5000; i++) log.WriteLine($"GET /page {i}");
        }
        // Disposing writes what is still queued.
        string[] lines = target.ToString().Split(target.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5000, lines.Length);
        for (int i = 0; i < lines.Length; i++) Assert.Equal($"GET /page {i}", lines[i]);
    }

    [Fact]
    public void AnInterpolatedNumberInAScriptReadsTheSameWhenCompiled()
    {
        using var site = new TempSite(("main.kscript", """
            fn label(n) => "Item {$n}"
            fn suffix(n) => "{$n} left"
            echo (1..=3)->map(fn(n) => label($n))->join(', ')
            echo [1.5, -2, 1000000]->map(fn(n) => suffix($n))->join(', ')
            """));
        var output = new StringWriter { NewLine = "\n" };
        var interpreter = new Interpreter(new KScriptHost(output, output));
        interpreter.Run(interpreter.Load(Path.Combine(site.Root, "main.kscript")));
        Assert.Equal("Item 1, Item 2, Item 3\n1.5 left, -2 left, 1000000 left\n", output.ToString());
    }

    [Fact]
    public async Task ARouteAnswerIsSentWithItsLengthAndReadsTheSame()
    {
        using var site = new TempSite(("routes.kscript", """
            import KScript.Http

            Routes {
              Get(path: /hi) {
                return 'Héllo, wörld!'
              }
              Get(path: /who) {
                return $headers['x-who'] ?? 'nobody'
              }
            }
            """));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> server = HttpServer.RunAsync(site.Root, null, TestServer.FreePort(), "127.0.0.1", TextWriter.Null, stop.Token,
            started: address => started.TrySetResult(address), production: true);
        try
        {
            string address = await started.Task.WaitAsync(stop.Token);
            using var client = new HttpClient();
            using var reply = await client.GetAsync(address + "/hi", stop.Token);
            // Its length in bytes is known up front, so the answer isn't sent in chunks.
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("Héllo, wörld!"), reply.Content.Headers.ContentLength);
            Assert.NotEqual(true, reply.Headers.TransferEncodingChunked);
            Assert.Equal("Héllo, wörld!", await reply.Content.ReadAsStringAsync(stop.Token));
            Assert.Equal("nosniff", reply.Headers.GetValues("X-Content-Type-Options").Single());

            // A HEAD request gets the length and no body.
            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, address + "/hi"), stop.Token);
            Assert.Equal(System.Net.HttpStatusCode.OK, head.StatusCode);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync(stop.Token));

            // Header names are lower case in $headers, whatever case the client sent.
            using var asked = new HttpRequestMessage(HttpMethod.Get, address + "/who");
            asked.Headers.TryAddWithoutValidation("X-Who", "Ada");
            using var who = await client.SendAsync(asked, stop.Token);
            Assert.Equal("Ada", await who.Content.ReadAsStringAsync(stop.Token));
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARequestQueuedInTheBatchedLogIsWrittenAsTheLineLogRequestWrites(bool colour)
    {
        var expected = new StringWriter();
        var cli = new CliOutput(expected, colour, 80);
        PageServer.LogRequest(cli, "GET", "/people/42?sort=name", 3, 200, "12:34:56");
        PageServer.LogRequest(cli, "POST", "/a%0Ab", 12, 404, "12:34:57");
        PageServer.LogRequest(cli, "GET", "/", 0, 500, "12:34:58");

        var target = new StringWriter();
        using (var log = new BatchedLog(target))
        {
            log.LayOut(colour, 80);
            log.Request("12:34:56", "GET", "/people/42", "?sort=name", 3, 200);
            // A control character in the path is shown escaped, as LogText shows it.
            log.Request("12:34:57", "POST", "/a\nb", null, 12, 404);
            log.Request("12:34:58", "GET", "/", "", 0, 500);
        }
        Assert.Equal(expected.ToString(), target.ToString());
    }

    [Fact]
    public void A_logged_path_is_written_as_in_a_url()
    {
        // Spaces and direction marks from a decoded path stay percent-encoded in the log, as `Path + QueryString` gives them.
        var request = new Microsoft.AspNetCore.Http.DefaultHttpContext().Request;
        request.Path = "/a b\u202Ec";
        request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?q=1");
        Assert.Equal("/a%20b%E2%80%AEc", request.Path.ToUriComponent());
        Assert.Equal(request.Path + request.QueryString, request.Path.ToUriComponent() + request.QueryString.ToUriComponent());
    }

    [Theory]
    [InlineData(false, 200, 3)]
    [InlineData(true, 200, 0)]
    [InlineData(true, 404, 12)]
    [InlineData(true, 503, 1234)]
    [InlineData(true, 302, 10)]
    [InlineData(false, 500, 99999)]
    public void TheRequestLogLineIsLaidOutAsTwoColumns(bool colour, int status, long took)
    {
        foreach (string target in new[] { "/", "/people/42?sort=name", "/" + new string('x', 120) })
        {
            var built = new StringWriter();
            PageServer.LogRequest(new CliOutput(built, colour, 80), "GET", target, took, status, "12:34:56");

            var expected = new StringWriter();
            var cli = new CliOutput(expected, colour, 80);
            CliStyle style = cli.Style;
            string code = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string coloured = status >= 500 ? style.Apply(code, "1;31") : status >= 400 ? style.Apply(code, "1;33") : status >= 300 ? style.Cyan(code) : style.Green(code);
            cli.TwoColumn($"{style.Gray("12:34:56")} GET {target}", $"{style.Gray($"~ {took}ms")} {coloured}");

            Assert.Equal(expected.ToString(), built.ToString());
        }
    }

    [Theory]
    [InlineData("/api/users/42")]
    [InlineData("/")]
    [InlineData("")]
    [InlineData("api/users")]
    [InlineData("//api///users//")]
    [InlineData(" /api/users ")]
    [InlineData("/api\\users\\42")]
    [InlineData("/a/b c/d")]
    [InlineData("///")]
    [InlineData("x")]
    public void APathIsCutIntoTheSamePartsAsSplittingItAtEverySlash(string path)
    {
        string[] expected = path.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expected, RoutePattern.PartsOf(path));
    }

    [Fact]
    public void PlainJsonIsWhatTheFullWriterWrites()
    {
        string longText = new string('a', 40) + " plain " + new string('z', 40);
        var values = new object[]
        {
            new ScriptMap { ["id"] = 42.0, ["name"] = "User 42", ["roles"] = new List<object> { "admin", "editor" }, ["active"] = true, ["none"] = null },
            new ScriptMap { ["text"] = longText, ["n"] = -9007199254740991.0, ["inner"] = new ScriptMap { ["deep"] = new List<object> { 1.0, false } } },
            new ScriptMap { ["quote"] = "say \"hi\"" },
            new ScriptMap { ["slash"] = "a\\b" },
            new ScriptMap { ["line"] = "a\nb" },
            new ScriptMap { ["accent"] = "café" },
            new ScriptMap { ["long quote"] = longText + "\"" },
            new List<object>(),
            new ScriptMap(),
            "~ ! { } [ ]",
            1.5,
        };
        foreach (object value in values)
        {
            using var stream = new MemoryStream();
            Values.WriteJson(stream, value);
            Assert.Equal(System.Text.Encoding.UTF8.GetString(stream.ToArray()), Values.ToJson(value));
        }
    }
}
