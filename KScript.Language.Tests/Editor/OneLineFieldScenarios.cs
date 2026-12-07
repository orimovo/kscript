using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A type's fields may share one line, split by commas as an enum's values are: <c>type Rule { name, kind, x?, y? }</c>.
    /// Fields with no type and optional fields (<c>x?</c>) work there as on their own lines. Each case runs with every
    /// spacing around the commas and inside the braces, and is checked as VS Code shows it: no errors, suggestions
    /// after a comma and after a field's ':', hovers, go to definition and the fields of a value made from the type.
    /// </summary>
    public static class OneLineFieldScenarios
    {
        private const string File = "types/rule.kscript";

        /// <summary>The ways the space around a comma (before, after) and inside the braces is written.</summary>
        public static readonly (string Name, string Before, string After, string Inside)[] Spacings =
        {
            ("none", "", "", ""),
            ("one", "", " ", " "),
            ("many", "   ", "   ", "   "),
            ("tab", "\t", "\t", "\t"),
            ("mixed", " \t", "  ", " "),
        };

        /// <summary>What a statement start shows, none of which may appear among a type's fields.</summary>
        private static readonly string[] Statements = { "echo", "if", "for", "while", "match", "const", "@now", "$log" };

        private static EditorScenario Script(string id, string text, EditorCheck check) => new EditorScenario(id, File, null, text, check);

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string before, string after, string inside) in Spacings)
            {
                string comma = before + "," + after;
                string id = "one-line-fields-" + spacing;
                string Type(params string[] fields) => "/// A rule.\ntype Rule {" + inside + string.Join(comma, fields) + inside + "}\n";
                string untyped = Type("name", "kind", "x?", "y?", "dx?", "dy?", "a?", "b?");
                string typed = Type("name: string", "kind: string = 'at'", "x?: int", "tags: string[] = ['a', 'b']", "size: string(min: 1, max: 9)");

                // Untyped, optional and typed fields on one line: nothing to report.
                yield return Script($"{id}-untyped-clean", untyped.Replace("kind", "ki‸nd"), ReportsNothing());
                yield return Script($"{id}-typed-clean", typed.Replace("kind:", "ki‸nd:"), ReportsNothing());
                yield return Script($"{id}-trailing-comma-clean", Type("name", "kind", "x?") .Replace(inside + "}", comma + inside + "}").Replace("kind", "ki‸nd"), ReportsNothing());
                // A field's name hovers like any field's.
                yield return Script($"{id}-hover-untyped", untyped.Replace("kind", "ki‸nd"), Hovers("kind"));
                yield return Script($"{id}-hover-typed", typed.Replace("size:", "si‸ze:"), Hovers("size"));

                // After a comma comes another field: never a statement.
                yield return Script($"{id}-after-comma-no-statements", Type("name", "kind‸"), CompletesNone(Statements));
                yield return Script($"{id}-after-comma-typed-no-statements", Type("name: string", "‸"), CompletesNone(Statements));
                // After a field's ':' come the types, whichever field of the line it is.
                yield return Script($"{id}-type-of-first-field", Type("name: ‸", "kind"), ShowsAfterTyping(null, "string", "int"));
                yield return Script($"{id}-type-of-middle-field", Type("name", "kind: st‸", "x?"), ShowsAfterTyping(null, "string"));
                yield return Script($"{id}-type-of-last-field", Type("name", "x?: ‸"), ShowsAfterTyping(null, "string", "int"));
                yield return Script($"{id}-type-not-a-field", Type("name", "kind: ‸", "x?"), CompletesNone("name", "x", "echo"));

                // A rule after a comma is still an error: a rule's value may hold commas.
                string native = "type Code with [string] {" + inside + "min: 1" + comma + "max: 9‸" + inside + "}\n";
                yield return new EditorScenario($"{id}-rule-comma-error", "natives/code.kscript", null, native,
                    Reports("KS1001", DiagnosticSeverity.Error, "Separate type rules with a newline or a semicolon."));

                // Fields in brackets are the old spelling: an error whose fix moves them into a one-line block.
                string bracketed = "type Rule(fi‸elds: [name" + comma + "kind" + comma + "x?: int])\n";
                yield return Script($"{id}-fields-in-brackets-error", bracketed, Reports("KS6012", DiagnosticSeverity.Error, "Write the fields in the block: type Rule { name, kind, x?: int }"));
                yield return Script($"{id}-fields-in-brackets-fix", bracketed, FixWrites("Move the fields into the block", "type Rule { name, kind, x?: int }"));
                yield return Script($"{id}-fields-in-brackets-keeps-options", "type Rule(extra: keep" + comma + "fi‸elds: [name])\n",
                    FixWrites("Move the fields into the block", "type Rule(extra: keep) { name }"));

                // A value made from the type: its fields are suggested, linked and hovered.
                string use = untyped + "\n$rule = Rule(name: 'a', kind: 'b', x: 3)\necho $rule.kind\n";
                yield return Script($"{id}-member-suggested", use.Replace("echo $rule.kind", "echo $rule.‸"), ShowsAfterTyping(".", "name", "kind", "x", "dy", "b"));
                yield return Script($"{id}-member-definition", use.Replace("echo $rule.kind", "echo $rule.ki‸nd"), Defines(File, 2));
                yield return Script($"{id}-argument-suggested", use.Replace("Rule(name: 'a', kind: 'b', x: 3)", "Rule(name: 'a', ‸)"), ShowsAfterTyping(null, "kind:", "x:", "dx:"));
            }
        }
    }
}
