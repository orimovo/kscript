using System.Text.Json.Nodes;

using KScript.Language.Analysis;
using KScript.Language.Features;

namespace KScript.LanguageServer
{
    /// <summary>
    /// Where the language server gets the docs it shows in the editor: kscript passes in its docs (KScript.Docs), which
    /// this project doesn't reference. Each returns JSON for the editor, or null when the docs say nothing.
    /// </summary>
    public sealed class EditorDocsSource
    {
        /// <summary>A name (@now, list->count, echo, Shape) or a site path, and a format: <c>{ name, title, kind, markdown, html, path }</c>.</summary>
        public Func<string, string, JsonObject> Entry { get; init; }

        /// <summary>A query and a limit: <c>[{ name, title, kind, section, summary }]</c>.</summary>
        public Func<string, int, JsonArray> Search { get; init; }

        /// <summary>Code, its format and its input: <c>{ output, error, exit_code, ms, truncated }</c>.</summary>
        public Func<string, string, string, JsonObject> Run { get; init; }

        /// <summary>Code and the format to convert it to: <c>{ code }</c> or <c>{ error }</c>.</summary>
        public Func<string, string, JsonObject> Convert { get; init; }

        /// <summary>The docs page's stylesheet and script: <c>{ css, js }</c>.</summary>
        public Func<JsonObject> Assets { get; init; }
    }

    public sealed partial class KScriptLanguageServer
    {
        /// <summary>The docs the editor shows, or null when kscript gave none (as in tests of the protocol alone).</summary>
        private readonly EditorDocsSource docs;

        /// <summary>kscript/docsAt: the built-in at a position that has docs, <c>{ name, range }</c>, or null.</summary>
        private JsonNode DocsAt(JsonNode p)
        {
            DocumentAnalysis a = Analysis(p, out _);
            if (a == null || docs == null) return null;
            DocsTarget target = service.GetDocsTarget(a, Offset(a.Source, p["position"]));
            return target == null ? null : new JsonObject { ["name"] = target.Name, ["range"] = Range(a.Source, target.Span) };
        }

        /// <summary>
        /// kscript/docsForSuggestion: what the KScript Docs pane shows for the suggestion VS Code has highlighted, found
        /// as if it had been picked: its text put in place of the range it replaces, then read as the caret is. The
        /// built-in's <c>{ name }</c>, the project's own declaration as <c>{ definition }</c>, or null.
        /// </summary>
        private JsonNode DocsForSuggestion(JsonNode p)
        {
            DocumentAnalysis current = Analysis(p, out OpenDocument doc);
            string text = Text(p, "text");
            if (current == null || string.IsNullOrEmpty(text) || p["range"] is not JsonObject range) return null;
            int start = Offset(current.Source, range["start"]), end = Offset(current.Source, range["end"]);
            if (start < 0 || end < start || end > doc.Text.Length) return null;
            string picked = doc.Text.Substring(0, start) + text + doc.Text.Substring(end);
            DocumentAnalysis a = checker.Analyze(picked, doc.AnalysisPath, ProjectFor(doc.Path), doc.Kind, doc.Path);
            // On the name's second letter, as a caret on the word would be (past a @ or $ in front of it).
            int name = start + text.TakeWhile(c => !char.IsLetter(c) && c != '_').Count();
            int at = Math.Min(name + 1, start + text.Length);
            if (docs != null && service.GetDocsTarget(a, at) is DocsTarget target) return new JsonObject { ["name"] = target.Name };
            SourceLocation declared = service.GetDefinition(a, at).FirstOrDefault();
            return declared == null ? null : new JsonObject { ["definition"] = Location(doc, a, declared) };
        }

        private static string Text(JsonNode p, string name) => p?[name] is JsonValue v && v.TryGetValue(out string s) ? s : null;

        /// <summary>kscript/docs: what the docs say about a name or page, or null.</summary>
        private JsonNode DocsEntry(JsonNode p) => docs?.Entry?.Invoke(Text(p, "name"), Text(p, "format"));

        /// <summary>kscript/searchDocs: the KScript Docs pane's results for a query.</summary>
        private JsonNode SearchDocs(JsonNode p) =>
            docs?.Search?.Invoke(Text(p, "query"), p?["limit"] is JsonValue l && l.TryGetValue(out int n) ? n : 30) ?? new JsonArray();

        /// <summary>kscript/runExample: runs a docs page's example in the docs sandbox.</summary>
        private JsonNode RunExample(JsonNode p) =>
            docs?.Run?.Invoke(Text(p, "code"), Text(p, "format"), Text(p, "input")) ?? new JsonObject { ["error"] = "This kscript can't run examples in the editor." };

        /// <summary>kscript/convertExample: an example in the other format, for the page's format tabs.</summary>
        private JsonNode ConvertExample(JsonNode p) =>
            docs?.Convert?.Invoke(Text(p, "code"), Text(p, "to")) ?? new JsonObject { ["error"] = "This kscript can't convert examples in the editor." };

        /// <summary>kscript/docsAssets: the docs page's stylesheet and script.</summary>
        private JsonNode DocsAssets(JsonNode p) => docs?.Assets?.Invoke();
    }
}
