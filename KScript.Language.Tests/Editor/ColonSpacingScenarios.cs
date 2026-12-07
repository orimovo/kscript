using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A value picked straight after a name's colon lands one space after it, as Format Document writes it: Enter on
    /// <c>int</c> after <c>y:</c> leaves <c>y: int</c>, never <c>y:int</c>. Checked on every line of a type's body (the
    /// second field was the one that went wrong), for variables, parameters and returns, in every spacing after the
    /// colon, and as VS Code shows the list (Ctrl+Space with nothing typed, or a few letters typed).
    /// </summary>
    public static class ColonSpacingScenarios
    {
        private const string File = "lib/scratch.kscript";

        private static EditorScenario Script(string id, string body, EditorCheck check) => new EditorScenario(id, File, null, body, check);

        /// <summary>
        /// What is written after the colon before Enter. Never a missing space; extra spaces are left for Format Document,
        /// except in a type's body, where the field's type replaces them too.
        /// </summary>
        private static readonly (string Name, string Typed, string Trigger)[] Spacings =
        {
            ("tight", "", null),
            ("tight-letter", "i", null),
            ("tight-letters", "in", null),
            ("one-space", " ", " "),
            ("one-space-letter", " i", null),
            ("many-spaces", "   ", " "),
            ("tab", "\t", null),
        };

        /// <summary>Places a name's colon is written, with ‸ where the type goes, and the line before the caret.</summary>
        private static readonly (string Name, string Before, string After, string Head)[] Places =
        {
            ("type-first-field", "type Point {\n  x:", "\n  y: int\n}\n", "  x:"),
            ("type-second-field", "type Point {\n  x: int\n  y:", "\n}\n", "  y:"),
            ("type-optional-field", "type Point {\n  x: int\n  y?:", "\n}\n", "  y?:"),
            ("type-field-after-comment", "type Point {\n  x: int\n  /// Down the page.\n  y:", "\n}\n", "  y:"),
            ("type-field-before-method", "type Point {\n  x: int\n  y:", "\n\n  fn sum() => .x + .y\n}\n", "  y:"),
            ("model-second-field", "model Note {\n  title: string\n  words:", "\n}\n", "  words:"),
            ("variable", "$count:", " = 1\n", "$count:"),
            ("parameter", "fn add(a:", ") => $a\n", "fn add(a:"),
            ("second-parameter", "fn add(a: int, b:", ") => $a + $b\n", "fn add(a: int, b:"),
            ("return", "fn half(n: int):", " => $n / 2\n", "fn half(n: int):"),
        };

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string place, string before, string after, string head) in Places)
            {
                foreach ((string spacing, string typed, string trigger) in Spacings)
                {
                    string code = before + typed + "‸" + after;
                    string tail = after.Split('\n')[0];
                    bool body = place.StartsWith("type-", StringComparison.Ordinal) || place.StartsWith("model-", StringComparison.Ordinal);
                    string kept = typed.TrimEnd('i', 'n');
                    string leaves = !body && kept is "   " or "\t" ? kept + "int" : " int";
                    yield return Script($"colon-spacing-{place}-{spacing}", code, EnterLeavesLine(trigger, "int", head + leaves + tail));
                }
            }

            // Kyle's file: x: int already written, y: typed tight on the next line.
            yield return Script("colon-spacing-kyles-point", "/// Point.\ntype Point {\n  x: int\n  y:i‸\n}\n", EnterLeavesLine(null, "int", "  y: int"));
            // A colon inside a string or a comment isn't a name's colon: nothing is added there.
            yield return Script("colon-spacing-not-in-string", "$s = 'y:‸'\n", CompletesNone("int"));
        }
    }
}
