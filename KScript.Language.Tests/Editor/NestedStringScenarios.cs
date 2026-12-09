using KScript.Language.Features;
using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A "string" inside the <c>{ }</c> of another one: <c>echo "a { @shout("x {$name}") } b"</c>. In every spacing inside
    /// the braces, the editor must read it as one string (no missing-quote error, the rest of the line still text), suggest
    /// and hover inside the inner string's own braces, colour the inner string as a string and its code as code, and
    /// still report a real problem inside it, at the caret, as VS Code shows it.
    /// </summary>
    public static class NestedStringScenarios
    {
        private const string File = "lib/scratch.kscript";
        private const string Names = "fn shout(text: string): string => $text->upper()\n$name = 'ada'\n$count = 2\necho $name\necho $count\necho @shout('hi')\n";

        /// <summary>The ways the space inside a { } is written: a name, then the text after { (and before }).</summary>
        public static readonly (string Name, string Gap)[] Gaps =
        {
            ("tight", ""),
            ("spaced", " "),
            ("wide", "    "),
            ("tab", "\t"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) => new EditorScenario(id, File, null, Names + body + "\n", check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string g) in Gaps)
            {
                string id = "nested-string-" + spacing;
                yield return Script($"{id}-clean", $"echo \"a {{{g}@shout(\"x {{{g}$name{g}}}\"){g}}} b\"‸", ReportsNothing());
                yield return Script($"{id}-method-on-it", $"echo \"a {{{g}\"x {{$name}}\"->upper(){g}}} b\"‸", ReportsNothing());
                yield return Script($"{id}-two-inner-strings", $"echo \"{{{g}$count > 1 ? \"{{$count}} names\" : \"one name\"{g}}}\"‸", ReportsNothing());
                yield return Script($"{id}-suggests-in-inner-braces", $"echo \"a {{{g}@shout(\"x {{{g}$‸{g}}}\"){g}}} b\"", Completes("name", "count"));
                yield return Script($"{id}-suggests-while-typing", $"echo \"a {{{g}@shout(\"x {{{g}$na‸{g}}}\"){g}}} b\"", Completes("name"));
                yield return Script($"{id}-suggests-methods", $"echo \"a {{{g}\"x\"->up‸{g}}} b\"", Completes("upper"));
                yield return Script($"{id}-unknown-name-inside", $"echo \"a {{{g}@shout(\"x {{{g}$nmae‸{g}}}\"){g}}} b\"",
                    Expect.All(Reports("KS4001", DiagnosticSeverity.Error), ReportsCount(1)));
                yield return Script($"{id}-line-after-is-code", $"echo \"a {{{g}@shout(\"x\"){g}}} b\"\nech‸o 1", ReportsNothing());
                yield return Script($"{id}-escaped-quotes-in-echo", $"echo \"a {{{g}\\‸\"x\\\"->upper(){g}}} b\"",
                    Expect.All(Reports("KS2001", DiagnosticSeverity.Error, "A string inside { } needs no backslashes"), ReportsCount(1),
                        FixWrites("Remove the backslashes", $"echo \"a {{{g}\"x\"->upper(){g}}} b\"")));
                yield return Script($"{id}-escaped-quotes-in-value", $"$label = \"a {{{g}\\‸\"x\\\"->upper(){g}}} b\"\necho $label",
                    Expect.All(Reports("KS2001", DiagnosticSeverity.Error, "A string inside { } needs no backslashes"), ReportsCount(1),
                        FixWrites("Remove the backslashes", $"$label = \"a {{{g}\"x\"->upper(){g}}} b\"")));
                yield return Script($"{id}-colours-dont-overlap", $"echo \"a {{{g}@shout(\"x {{{g}$name{g}}}\"){g}}} b\"‸", TokensDoNotOverlap());
            }

            yield return Script("nested-string-hover-inner-variable", "echo \"a { @shout(\"x {$na‸me}\") } b\"", Hovers("string"));
            yield return Script("nested-string-colours-inner-variable", "echo \"a { @shout(\"x {$name}\") } b\"‸", Colours("$name}", SemanticTokenType.Variable));
            yield return Script("nested-string-signature-inside", "echo \"a { \"x {$name}\"->pad(‸) } b\"", SignatureShows("pad("));
            yield return Script("nested-string-single-quote-holding-double", "echo \"{ $name == '\"' ? 'quote' : 'no' }\"‸", ReportsNothing());
            yield return Script("nested-string-unclosed-brace-still-errors", "echo \"a { @shout(\"x\") b\"‸", ReportsError());
        }
    }
}
