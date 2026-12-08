using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// A value's <c>->type()</c> compared with a type, as VS Code shows it, in the factory fixture project
    /// (Fixtures/factory), where NumberEntry, MultiplierEntry and BackspaceEntry are made from MicrowaveButton and
    /// DoubleZeroEntry from NumberEntry. After <c>$button->type() == ‸</c> (and !=, ===, !==) and at a new arm of
    /// <c>match $button->type() { ‸ }</c>, statement or value, only types are offered: MicrowaveButton and every type
    /// made from it, never variables, commands or Unrelated. Each case runs at every caret position and in every spacing.
    /// A type that can't be the value's, an == left before a match's {, and an arm's result are checked too.
    /// </summary>
    public static class TypeNameScenarios
    {
        private const string Main = "../factory/main.kscript";

        private static readonly string[] Family = { "MicrowaveButton", "NumberEntry", "MultiplierEntry", "BackspaceEntry", "DoubleZeroEntry" };

        private static string[] FamilyWithout(params string[] used) => Family.Except(used).ToArray();

        private const string Head = "fn parse_buttons(input: string): MicrowaveButton[] =>\n  $input->split(' ')->map(fn(label) => MicrowaveButton($label))\n\n";

        /// <summary>A loop over buttons whose body is <paramref name="body"/>, indented two spaces.</summary>
        private static string Loop(string body) => Head + "for button in @parse_buttons('1 2') {\n" + body + "\n}\n";

        private static EditorScenario Script(string id, string text, EditorCheck check) => new EditorScenario(id, Main, null, text, check);

        /// <summary>The ways an operator is spaced: before it, then after it (a wrapped line included).</summary>
        private static readonly (string Name, string Before, string After)[] Spacings =
        {
            ("tight", "", ""),
            ("spaced", " ", " "),
            ("before-only", " ", ""),
            ("after-only", "", " "),
            ("wide", "  ", "   "),
            ("tab", "\t", "\t"),
            ("wrapped", " ", "\n    "),
        };

        private static readonly string[] Operators = { "==", "!=", "===", "!==" };

        /// <summary>Each caret position in <paramref name="text"/> marked with ¦, as a separate case.</summary>
        private static IEnumerable<(int Index, string Text)> Carets(string text)
        {
            string[] parts = text.Split('¦');
            for (int i = 1; i < parts.Length; i++)
                yield return (i, string.Concat(parts.Take(i)) + "‸" + string.Concat(parts.Skip(i)));
        }

        /// <summary>The trigger VS Code asks with at the end of <paramref name="before"/>: a space or tab typed, else Ctrl+Space or a letter.</summary>
        private static string TriggerAfter(string before) => before.EndsWith(' ') ? " " : null;

        public static IEnumerable<EditorScenario> All()
        {
            foreach (string op in Operators)
            {
                string name = op switch { "==" => "eq", "!=" => "ne", "===" => "strict-eq", _ => "strict-ne" };
                foreach ((string spacing, string before, string after) in Spacings)
                {
                    string compare = "$button->type()" + before + op + after;
                    // An empty slot: every type the button can be, and nothing else.
                    yield return Script($"type-name-{name}-{spacing}-if-empty", Loop("  if " + compare + "‸ => echo 'yes'"),
                        Expect.All(ShowsOnly(TriggerAfter(after), Family), CompletesNone("$button", "Unrelated", "@parse_buttons")));
                    yield return Script($"type-name-{name}-{spacing}-value-empty", Loop("  $same = " + compare + "‸"),
                        Expect.All(ShowsOnly(TriggerAfter(after), Family), CompletesNone("$button", "Unrelated")));
                    // A type being typed, at each caret: the start shows them all, then only what the letters fit.
                    foreach ((int at, string text) in Carets(Loop("  if " + compare + "¦Mul¦tiplierEntry¦ => echo 'yes'")))
                        yield return Script($"type-name-{name}-{spacing}-typed-{at}", text,
                            at == 1 ? ShowsOnly(null, Family) : ShowsOnly(null, "MultiplierEntry"));
                    // A type the button can never be: reported on the name, and the comparison never changes.
                    foreach ((int at, string text) in Carets(Loop("  if " + compare + "Unrel¦ated¦ => echo 'yes'")))
                        yield return Script($"type-name-{name}-{spacing}-unrelated-{at}", text, Expect.All(
                            Reports("KS5005", DiagnosticSeverity.Warning,
                                $"$button is a MicrowaveButton, so $button->type() is never Unrelated and this is always {(op is "==" or "===" ? "false" : "true")}. It can be MicrowaveButton, BackspaceEntry, MultiplierEntry, NumberEntry, DoubleZeroEntry."),
                            ReportsCount(1)));
                    // An == before a match's { is left over: one error, and its fix takes it away.
                    string spelled = string.Join("¦", op.ToCharArray());
                    string sameLine = after.Contains('\n') ? " " : after;
                    foreach ((int at, string text) in Carets(Loop("  match $button->type()" + before + "¦" + spelled + "¦" + sameLine + "{\n    NumberEntry => echo 'n'\n    _ => echo 'other'\n  }")))
                        yield return Script($"type-name-{name}-{spacing}-match-operator-{at}", text, Expect.All(
                            Reports("KS2001", DiagnosticSeverity.Error, $"A match compares $button->type() with each arm's pattern itself, so leave out the {op}: match $button->type() {{ pattern => ... }}."),
                            ReportsCount(1),
                            FixWrites($"Remove the {op}", "  match $button->type()" + sameLine + "{")));
                }
            }

            // Every type the button can be, written once each: nothing to report.
            yield return Script("type-name-match-clean", Loop("  match $button->type() {\n    MicrowaveButton => echo 'm'\n    NumberEntry, DoubleZeroEntry => echo 'n'\n    'MultiplierEntry' => echo 'x'\n    BackspaceEntry => echo 'b'\n  }"), ReportsNothing());
            yield return Script("type-name-compare-clean", Loop("  if $button->type() == DoubleZeroEntry => echo 'zero'\n  echo $button->type() != 'NumberEntry'"), ReportsNothing());

            // A new arm in a match statement or a match value, in every spacing of its line.
            foreach ((string spacing, string indent) in new[] { ("spaces", "    "), ("tab", "\t\t"), ("none", "") })
            {
                foreach ((string form, string open, string close, string one, string two) in new[]
                {
                    ("statement", "  match $button->type() {\n", "\n  }", "echo 1", "echo 2"),
                    ("value", "  $kind = match $button->type() {\n", "\n  }\n  echo $kind", "1", "2"),
                })
                {
                    string Arms(string arms) => Loop(open + arms + close);
                    yield return Script($"type-name-arm-{form}-{spacing}-first", Arms(indent + "‸"),
                        Expect.All(ShowsOnly(null, Family), CompletesNone("$button", "Unrelated", "_ =>", "echo")));
                    yield return Script($"type-name-arm-{form}-{spacing}-next", Arms(indent + "NumberEntry => " + one + "\n" + indent + "‸"),
                        ShowsOnly(null, FamilyWithout("NumberEntry")));
                    foreach ((int at, string text) in Carets(Arms(indent + "NumberEntry => " + one + "\n" + indent + "¦Back¦spaceEntry¦ => " + two)))
                        yield return Script($"type-name-arm-{form}-{spacing}-typed-{at}", text,
                            at == 1 ? ShowsOnly(null, FamilyWithout("NumberEntry")) : ShowsOnly(null, "BackspaceEntry"));
                    foreach ((int at, string text) in Carets(Arms(indent + "NumberEntry,¦ ¦ => " + one)))
                        yield return Script($"type-name-arm-{form}-{spacing}-comma-{at}", text,
                            ShowsOnly(at == 2 ? " " : null, FamilyWithout("NumberEntry")));
                    // A space typed to indent the new arm's line leaves Enter free for a new line.
                    yield return Script($"type-name-arm-{form}-{spacing}-indenting", Arms(indent + " ‸"), ShowsNothingAfterTyping(" "));
                    // Enter on a type writes the arm's arrow too, and nothing more when the arrow is already there.
                    yield return Script($"type-name-arm-{form}-{spacing}-enter", Arms(indent + "Bac‸"),
                        EnterLeavesLine(null, "BackspaceEntry", indent + "BackspaceEntry => "));
                    yield return Script($"type-name-arm-{form}-{spacing}-enter-arrow", Arms(indent + "Bac‸ => " + two),
                        EnterLeavesLine(null, "BackspaceEntry", indent + "BackspaceEntry => " + two));
                    // In an arm's result any value goes.
                    yield return Script($"type-name-arm-{form}-{spacing}-result", Arms(indent + "NumberEntry => $‸"),
                        Expect.All(ShowsAfterTyping("$", "button"), CompletesNone("BackspaceEntry")));
                    // An arm naming a type the button can never be, bare or quoted with a typo.
                    yield return Script($"type-name-arm-{form}-{spacing}-unrelated", Arms(indent + "Unrelated‸ => " + one), Expect.All(
                        Reports("KS5005", DiagnosticSeverity.Warning, "$button is a MicrowaveButton, so $button->type() is never Unrelated and this arm never matches."),
                        ReportsCount(1)));
                    yield return Script($"type-name-arm-{form}-{spacing}-typo", Arms(indent + "'NumberEntri'‸ => " + one), Expect.All(
                        Reports("KS5005", DiagnosticSeverity.Warning, "Did you mean NumberEntry?"),
                        FixWrites("Change to NumberEntry", indent + "'NumberEntry' => " + one)));
                }
            }

            // A space after the match's { on its own line leaves Enter free; Ctrl+Space there still asks for a type.
            yield return Script("type-name-arm-after-brace-space", Loop("  match $button->type() { ‸\n  }"), ShowsNothingAfterTyping(" "));
            yield return Script("type-name-arm-after-brace-ctrl-space", Loop("  match $button->type() { ‸ }"), ShowsOnly(null, Family));

            // A block arm's statements are statements: echo is offered, not only types.
            yield return Script("type-name-arm-block", Loop("  match $button->type() {\n    NumberEntry => {\n      ec‸\n    }\n  }"),
                ShowsAfterTyping(null, "echo"));

            // The button's type comes from as as well as from a function's return type.
            yield return Script("type-name-as-list", Head + "for button in ['1'] as MicrowaveButton[] {\n  if $button->type() == ‸ => echo 'yes'\n}\n",
                ShowsOnly(" ", Family));
            // A value whose type isn't known could be any type: all of them, still no variables.
            yield return Script("type-name-unknown-receiver", "fn describe(thing) => $thing->type() == ‸\n",
                Expect.All(ShowsAfterTyping(" ", "MicrowaveButton", "Unrelated", "DoubleZeroEntry"), CompletesNone("$thing")));
            // Text's ->type() is never a declared type: nothing to offer.
            yield return Script("type-name-built-in-receiver", "$name = 'Joan'\necho $name->type() == ‸\n", ShowsNothingAfterTyping(" "));
            // Anywhere else == still offers values.
            yield return Script("type-name-other-equality", Loop("  if $button == ‸ => echo 'yes'"), ShowsAfterTyping(" ", "$button"));
        }
    }
}
