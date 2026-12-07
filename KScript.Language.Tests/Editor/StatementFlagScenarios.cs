using KScript.Language.Features;
using KScript.Syntax;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A statement's yes/no option given true or false by name (<c>Tr(header: true)</c>, <c>Section(numbered: false)</c>)
    /// is written as a flag, as a method's is (KS6024): at every caret position and spacing, with the fix, and
    /// <c>not name</c> for false reads with nothing to report.
    /// </summary>
    public static class StatementFlagScenarios
    {
        private const string File = "documents/scratch.kscript";
        private const string Head = "import KScript.Document\n\nDocument(title: 'Report') {\n  Table {\n";
        private const string Tail = "\n  }\n}\n";

        private static EditorScenario Row(string id, string row, EditorCheck check) => new EditorScenario(id, File, null, Head + "    " + row + Tail, check);

        /// <summary>Each caret position in <paramref name="text"/> marked with |, as a separate case.</summary>
        private static IEnumerable<(int Index, string Text)> Carets(string text)
        {
            string[] parts = text.Split('|');
            for (int i = 1; i < parts.Length; i++)
                yield return (i, string.Concat(parts.Take(i)) + "‸" + string.Concat(parts.Skip(i)));
        }

        /// <summary>The fix, applied: the document's text after its one change.</summary>
        private static EditorCheck FixWrites(string title, string expected) => c =>
        {
            QuickFix fix = c.Analysis.Diagnostics.SelectMany(d => d.Fixes ?? Array.Empty<QuickFix>()).FirstOrDefault(f => f.Title == title);
            if (fix == null) return $"no '{title}' fix";
            TextChange change = fix.Changes.Single();
            string text = c.Text.Substring(0, change.Span.Start) + change.NewText + c.Text.Substring(change.Span.End);
            return text.Contains(expected, StringComparison.Ordinal) ? null : $"the fix wrote: {text}";
        };

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string colon) in new[] { ("tight", ":"), ("spaced", ": "), ("wide", ":   "), ("space-before", " : "), ("tab", ":\t") })
            {
                foreach ((int at, string text) in Carets($"Tr(|hea|der{colon}tr|ue|) \"Total\""))
                    yield return Row($"statement-flag-true-{spacing}-{at}", text, Expect.All(
                        Expect.Reports("KS6024", DiagnosticSeverity.Warning, "'header' is a yes/no option, so write it as a flag: header."),
                        Expect.Offers("Write header"), Expect.ReportsCount(1),
                        FixWrites("Write header", "    Tr(header) \"Total\"\n")));
                foreach ((int at, string text) in Carets($"Tr(|hea|der{colon}fal|se|) \"Total\""))
                    yield return Row($"statement-flag-false-{spacing}-{at}", text, Expect.All(
                        Expect.Reports("KS6024", DiagnosticSeverity.Warning, "write it as a flag: not header."),
                        Expect.Offers("Write not header"), Expect.ReportsCount(1),
                        FixWrites("Write not header", "    Tr(not header) \"Total\"\n")));
                yield return Row($"statement-flag-variable-{spacing}", $"Tr(header{colon}$first‸) \"Total\"", Expect.DoesNotReport("KS6024"));
            }
            foreach ((string spacing, string gap) in new[] { ("one", " "), ("many", "   "), ("tab", "\t") })
            {
                foreach ((int at, string text) in Carets($"Tr(|n|ot{gap}hea|der|) \"Total\""))
                    yield return Row($"statement-flag-not-{spacing}-{at}", text, Expect.ReportsNothing());
            }
            yield return Row("statement-flag-bare", "Tr(hea‸der) \"Total\"", Expect.ReportsNothing());
            yield return new EditorScenario("statement-flag-twice", File, null, Head + "    Tr(header, not hea‸der) \"Total\"" + Tail,
                Expect.Reports("KS1005", DiagnosticSeverity.Error, "header is given twice."));
            yield return new EditorScenario("statement-flag-section", File, null,
                "import KScript.Document\n\nDocument(title: 'Report', numbered: fal‸se) {\n  Paragraph \"Hi\"\n}\n", Expect.All(
                    Expect.Reports("KS6024", DiagnosticSeverity.Warning, "write it as a flag: not numbered."),
                    FixWrites("Write not numbered", "Document(title: 'Report', not numbered) {")));
        }
    }
}
