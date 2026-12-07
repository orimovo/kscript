using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// Type rules that name a const instead of a written value, as VS Code shows them: <c>pattern: $name_line</c>,
    /// <c>min: $shortest</c>, <c>one_of: $sizes</c>, <c>string(pattern: $slug_re)</c>, one this file declares or one it
    /// imports (<c>pattern: $route_pattern</c>, <c>pattern: puzzle.route_pattern</c>). The const's value is read as if it
    /// were written there: the pattern's named groups are offered and checked in <c>.group()</c>, written values are
    /// checked against it, and the const is used (hover, go to definition, not unused). A variable or an unknown name is
    /// an error at the name. Suggestions after <c>$</c> in a rule are the consts, at every caret position and spacing.
    /// </summary>
    public static class RuleConstantScenarios
    {
        private const string File = "main.kscript";

        private const string NameLine = "const $name_line = /^(?<name>[A-Z]+) is .+$/\n\n";

        private static string Line(string rule, string body = ".group('name')") =>
            NameLine + "type Line with [string] {\n  pattern: " + rule + "\n\n  fn name(): string => " + body + "\n}\n\necho Line('ADA is here')->name()\n";

        private static EditorScenario S(string id, string text, EditorCheck check) => new EditorScenario(id, File, null, text, check);

        /// <summary>The ways the space after the rule's colon is written.</summary>
        private static readonly (string Name, string Gap)[] Gaps =
        {
            ("none", ""),
            ("one", " "),
            ("many", "    "),
            ("tab", "\t"),
        };

        public static IEnumerable<EditorScenario> All()
        {
            yield return S("rule-const-clean", Line("$name_line"), ReportsNothing());
            yield return S("rule-const-groups-offered", Line("$name_line", ".group(‸)"), ShowsOnly(null, "0", "1", "name"));
            yield return S("rule-const-group-checked", Line("$name_line", ".group('nam‸')"),
                Reports("KS5009", DiagnosticSeverity.Error, "There is no group named 'nam'. Did you mean 'name'?"));
            yield return S("rule-const-value-checked", NameLine + "type Line with [string] {\n  pattern: $name_line\n}\n\n$line: Line = 'ada is h‸ere'\necho $line\n",
                Reports("KS5012", DiagnosticSeverity.Error, "'ada is here' doesn't fit Line: it must match /^(?<name>[A-Z]+) is .+$/."));
            yield return S("rule-const-hover", Line("$name_l‸ine"), Hovers("name_line"));
            yield return S("rule-const-defines", Line("$name_l‸ine"), Defines("main.kscript", 1));
            yield return S("rule-const-references", Line("$name_l‸ine"), FindsReferences(2));

            // Other rules: a number and a list, checked against written values as if written in place.
            const string Sizes = "const $shortest = 3\nconst $sizes = ['s', 'm', 'l']\n\ntype Code with [string] {\n  min: $shortest\n}\n\ntype Size with [string] {\n  one_of: $sizes\n}\n\n";
            yield return S("rule-const-min-clean", Sizes + "$code: Code = 'abc'\n$size: Size = 'm'\necho $code + $size\n", ReportsNoErrors());
            yield return S("rule-const-min-checked", Sizes + "$code: Code = 'a‸b'\necho $code\n", Reports("KS5012", DiagnosticSeverity.Error, "'ab' doesn't fit Code"));
            yield return S("rule-const-one-of-checked", Sizes + "$size: Size = 'x‸l'\necho $size\n", Reports("KS5012", DiagnosticSeverity.Error, "'xl' doesn't fit Size: it must be one of s, m, l."));
            yield return S("rule-const-one-of-offered", Sizes + "$size: Size = '‸'\necho $size\n", ShowsOnly(null, "s", "m", "l"));

            // A const declared below the type, as the run declares it ahead of the statements.
            yield return S("rule-const-below-clean", "type Word with [string] {\n  pattern: $word_re\n}\n\nconst $word_re = /^[a-z]+$/\n\n$word: Word = 'hello'\necho $word\n", ReportsNothing());

            // Imported: without an alias by its $name, with one as alias.name.
            const string Lights = "type Lights with [string] {\n  pattern: ";
            yield return S("rule-const-imported-clean", "import \"lib/puzzle-input.kscript\"\n\n" + Lights + "$route_pattern\n}\n\n$lights: Lights = 'roygbv'\necho $lights\n", ReportsNothing());
            yield return S("rule-const-imported-checked", "import \"lib/puzzle-input.kscript\"\n\n" + Lights + "$route_pattern\n}\n\n$lights: Lights = 'bl‸ue'\necho $lights\n",
                Reports("KS5012", DiagnosticSeverity.Error, "'blue' doesn't fit Lights: it must match roygbv."));
            yield return S("rule-const-imported-defines", "import \"lib/puzzle-input.kscript\"\n\n" + Lights + "$route_pat‸tern\n}\n", Defines("lib/puzzle-input.kscript", 8));
            yield return S("rule-const-alias-clean", "import \"lib/puzzle-input.kscript\" as puzzle\n\n" + Lights + "puzzle.route_pattern\n}\n\n$lights: Lights = 'roygbv'\necho $lights\n", ReportsNothing());
            yield return S("rule-const-alias-checked", "import \"lib/puzzle-input.kscript\" as puzzle\n\n" + Lights + "puzzle.route_pattern\n}\n\n$lights: Lights = 'bl‸ue'\necho $lights\n",
                Reports("KS5012", DiagnosticSeverity.Error, "'blue' doesn't fit Lights: it must match roygbv."));
            yield return S("rule-const-alias-defines", "import \"lib/puzzle-input.kscript\" as puzzle\n\n" + Lights + "puzzle.route_pat‸tern\n}\n", Defines("lib/puzzle-input.kscript", 8));

            // Type arguments: a field's or a parameter's type.
            const string Slug = "const $slug_re = /^[a-z-]+$/\n\n";
            yield return S("rule-const-argument-clean", Slug + "fn slug(text: string(pattern: $slug_re)) => $text\n\necho @slug('hello-there')\n", ReportsNothing());
            yield return S("rule-const-argument-checked", Slug + "fn slug(text: string(pattern: $slug_re)) => $text\n\necho @slug('Hello‸')\n",
                Reports("KS5012", DiagnosticSeverity.Error, "This doesn't fit string(pattern: $slug_re): it must match /^[a-z-]+$/."));
            yield return S("rule-const-argument-field", Slug + "type Post {\n  slug: string(pattern: $slug_re)\n}\n\n$post = Post(slug: 'Hel‸lo')\necho $post\n",
                Reports("KS5012", DiagnosticSeverity.Error, "it must match /^[a-z-]+$/."));
            yield return S("rule-const-argument-defines", Slug + "fn slug(text: string(pattern: $slug_r‸e)) => $text\n\necho @slug('hello')\n", Defines("main.kscript", 1));

            // Mistakes, reported at the name wherever the caret is in it.
            string Word(string rule) => "$count = 3\nconst $total = 'x'\n\ntype Word with [string] {\n  " + rule + "\n}\n\necho $count\n";
            foreach (int at in Enumerable.Range(0, "count".Length + 1))
                yield return S($"rule-const-variable-error-{at}", Word("min: $" + "count".Insert(at, "‸")),
                    Reports("KS3006", DiagnosticSeverity.Error, "min: takes a written value or a const, and $count is a variable that can change. Declare it with const $count = ... so the rule stays the same."));
            foreach (int at in Enumerable.Range(0, "totl".Length + 1))
                yield return S($"rule-const-unknown-error-{at}", Word("pattern: $" + "totl".Insert(at, "‸")),
                    Reports("KS4001", DiagnosticSeverity.Error, "pattern: names $totl, which isn't declared. Did you mean $total?"));
            yield return S("rule-const-not-pattern", "const $limit = 3\n\ntype Word with [string] {\n  pattern: $lim‸it\n}\n",
                Reports("KS3006", DiagnosticSeverity.Error, "pattern: needs a regular expression, and $limit is a number."));
            yield return S("rule-const-alias-unknown", "import \"lib/puzzle-input.kscript\" as puzzle\n\n" + Lights + "puzzle.route_patern‸\n}\n",
                Reports("KS4001", DiagnosticSeverity.Error, "pattern: names puzzle.route_patern, but puzzle has no const called route_patern. Did you mean puzzle.route_pattern?"));

            // Suggestions after the $: the consts, never a variable, at each spacing and as the name is typed.
            foreach ((string gap, string space) in Gaps)
            {
                foreach (string rule in new[] { "pattern", "min", "one_of" })
                {
                    string Typed(string typed) => NameLine + "$count = 3\ntype Word with [string] {\n  " + rule + ":" + space + "$" + typed + "‸\n}\n";
                    yield return S($"rule-const-offered-{rule}-{gap}", Typed(""), Expect.All(ShowsAfterTyping("$", "name_line"), CompletesNone("count", "$count")));
                    yield return S($"rule-const-offered-typed-{rule}-{gap}", Typed("nam"), Expect.All(ShowsAfterTyping(null, "name_line"), CompletesNone("count")));
                    yield return S($"rule-const-picked-{rule}-{gap}", Typed("na"), EnterWrites(null, "name_line", "name_line"));
                }
                yield return S($"rule-const-argument-offered-{gap}", NameLine + "fn slug(text: string(pattern:" + space + "$‸)) => $text\n", ShowsAfterTyping("$", "name_line"));
            }
            yield return S("rule-const-offered-imported", "import \"lib/puzzle-input.kscript\"\n\n" + Lights + "$rou‸\n}\n", ShowsAfterTyping(null, "route_pattern"));
        }
    }

    /// <summary>Runs <see cref="RuleConstantScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class RuleConstantScenarioTests
    {
        public static IEnumerable<object[]> Ids() => RuleConstantScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUnique() =>
            Assert.Empty(RuleConstantScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = RuleConstantScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
