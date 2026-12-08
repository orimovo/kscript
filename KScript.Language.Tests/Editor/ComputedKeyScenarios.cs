using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Computed map keys, <c>{ [$name]: 1 }</c>, written in every spacing: no error, variables suggested inside the
    /// brackets and after the colon, and the mistakes (empty brackets, a missing <c>]</c> or <c>:</c>) reported where
    /// the caret is.
    /// </summary>
    public static class ComputedKeyScenarios
    {
        private const string File = "lib/scratch.kscript";

        private const string Values = "$name = 'ada'\n$score = 3\n";

        /// <summary>The spacings a computed key is written in: a name, the text inside the brackets and the text around the colon.</summary>
        private static readonly (string Name, string Inside, string Around)[] Spacings =
        {
            ("tight", string.Empty, string.Empty),
            ("spaced", string.Empty, " "),
            ("inner", " ", " "),
            ("wide", "   ", "   "),
            ("tab", "\t", "\t"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) =>
            new EditorScenario(id, File, null, Values + (body.Contains('‸') ? body : body + "‸\n"), check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string inside, string around) in Spacings)
            {
                string id = "computed-key-" + spacing;
                string key = "[" + inside + "$name" + inside + "]";
                string colon = (around.Length > 0 && spacing != "spaced" ? around : string.Empty) + ":" + (around.Length > 0 ? around : string.Empty);
                yield return Script($"{id}-clean", $"$scores = {{{around}{key}{colon}$score{around}}}\necho $scores\n", ReportsNoErrors());
                yield return Script($"{id}-read", $"$scores = {{{around}{key}{colon}$score{around}}}\necho $scores['ada']\n", ReportsNothing());
                yield return Script($"{id}-key-suggests", $"$scores = {{{around}[{inside}$‸", ShowsAfterTyping("$", "name", "score"));
                yield return Script($"{id}-value-suggests", $"$scores = {{{around}{key}{colon}$‸", ShowsAfterTyping("$", "name", "score"));
                yield return Script($"{id}-unknown-name", $"$scores = {{{around}[{inside}$nmae‸{inside}]{colon}1{around}}}\necho $scores\n", Reports("KS4001"));
                yield return Script($"{id}-empty", $"$scores = {{{around}[{inside}]‸{colon}1{around}}}\n", ReportsError("Write the key's value between [ and ]"));
                yield return Script($"{id}-no-colon", $"$scores = {{{around}{key} 1‸{around}}}\n", ReportsError("Expected ':'"));
                yield return Script($"{id}-not-closed", $"$scores = {{{around}[{inside}$name{colon}‸1{around}}}\n", ReportsError("Expected ']' to close the computed key"));
                yield return Script($"{id}-next-line", $"$scores = {{\n  {key}{colon}1\n  bob: 2\n  [{inside}$name->upper(){inside}]{colon}$score\n}}\necho $scores‸\n", ReportsNoErrors());
            }
        }
    }
}
