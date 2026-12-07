using KScript.Syntax;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A response changes with one ->with() and ->without(), as VS Code shows them: the method after ->, each named
    /// option inside the brackets at every spacing, bare flags (etag, weak), @cookie() for cookie:, and the retired
    /// with_x methods reported with what to write instead.
    /// </summary>
    public static class ResponseWithScenarios
    {
        private const string File = "routes/scratch.kscript";

        private static EditorScenario Route(string id, string line, EditorCheck check) =>
            new EditorScenario(id, File, null, "import KScript.Http\n\nfn show() {\n  return " + line + "\n}\n\necho @show()\n", check);

        private static readonly (string Name, string Open, string Close)[] Spacings =
        {
            ("tight", "(", ")"),
            ("spaced", "( ", " )"),
            ("wide", "(   ", "   )"),
            ("tab", "(\t", "\t)"),
        };

        public static IEnumerable<EditorScenario> All()
        {
            yield return Route("response-with-method", "@response('ok')->‸", Expect.All(
                Expect.ShowsAfterTyping("->", "with", "without"), Expect.CompletesNone("with_header", "with_cookie", "with_etag", "with_status", "with_type", "with_cache", "without_cookie")));
            foreach ((string spacing, string open, string close) in Spacings)
            {
                yield return Route($"response-with-options-{spacing}", $"@response('ok')->with{open}‸{close}",
                    Expect.Completes("status:", "type:", "headers:", "cookie:", "etag", "weak", "etag_from:", "cache:"));
                yield return Route($"response-without-options-{spacing}", $"@response('ok')->without{open}‸{close}",
                    Expect.Completes("cookie:", "headers:"));
                yield return Route($"response-with-all-{spacing}",
                    $"@response('ok')->with{open}status: 201, headers: {{ 'X-A': 'b' }}, cookie: @cookie('theme', 'dark', expires: 30d, not http_only), etag, weak, cache: 300‸{close}",
                    Expect.ReportsNothing());
                yield return Route($"response-without-all-{spacing}", $"@response('ok')->without{open}cookie: 'theme', headers: ['Server']‸{close}", Expect.ReportsNothing());
                yield return Route($"response-with-etag-flag-literal-{spacing}", $"@response('ok')->with{open}etag: true‸{close}", Expect.All(
                    Expect.Reports("KS6024", DiagnosticSeverity.Warning, "write it as a flag: etag."),
                    Expect.FixWrites("Write etag", $"  return @response('ok')->with{open}etag{close}")));
            }
            foreach ((string old, string message) in new[]
            {
                ("with_header('X-A', 'b')", "Use ->with(headers: { name: value })."),
                ("with_status(201)", "Use ->with(status: code)."),
                ("with_type('text/csv')", "Use ->with(type: content_type)."),
                ("with_cookie('theme', 'dark')", "Use ->with(cookie: @cookie(name, value, expires?: duration, ...))."),
                ("without_cookie('theme')", "Use ->without(cookie: name)."),
                ("with_etag()", "Use ->with(etag) for a hash of the body"),
                ("with_cache(300)", "Use ->with(cache: directives)."),
            })
                yield return Route("response-retired-" + old.Substring(0, old.IndexOf('(')), $"@response('ok')->{old}‸",
                    Expect.Reports("KS5003", DiagnosticSeverity.Error, message));
            yield return Route("response-cookie-command", "@response('ok')->with(cookie: @coo‸)", Expect.Completes("cookie"));
        }
    }
}
