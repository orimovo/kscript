using KScript.Syntax;

using static KScript.Language.Tests.Editor.Expect;

namespace KScript.Language.Tests.Editor
{
    /// <summary>
    /// One-line ifs, <c>if $ready =&gt; @greet('Ada')</c>: a condition, an arrow and one statement on the same line.
    /// In every spacing of the arrow (<c>=&gt;</c>, <c> =&gt; </c>, tabs, many spaces), the editor must report nothing
    /// for a correct line, hover and suggest in the condition and in the statement, and report mistakes where they
    /// are, as VS Code shows them.
    /// </summary>
    public static class OneLineIfScenarios
    {
        private const string File = "lib/scratch.kscript";

        private const string Setup = "fn greet(who: string) {\n  echo \"Hello, { $who }\"\n}\n\n$ready = true\n$count = 3\n$names = ['ada', 'grace']\n";

        /// <summary>The ways the arrow between the condition and the statement is spaced: a name, then the text.</summary>
        public static readonly (string Name, string Arrow)[] Arrows =
        {
            ("tight", "=>"),
            ("spaced", " => "),
            ("space-before", " =>"),
            ("space-after", "=> "),
            ("wide", "    =>    "),
            ("tab", "\t=>\t"),
        };

        /// <summary>The gaps between a condition and a statement written without the arrow: a name, then the text.</summary>
        public static readonly (string Name, string Gap)[] Gaps =
        {
            ("space", " "),
            ("wide", "    "),
            ("tab", "\t"),
            ("mixed", " \t "),
        };

        /// <summary>
        /// Every simple statement a one-line if holds, as (name, code before the line, the statement, code after): the
        /// arrow left out before each must be reported on the statement, with a fix that writes it.
        /// </summary>
        private static readonly (string Name, string Before, string Condition, string Statement, string After)[] Statements =
        {
            ("echo", "", "$count == 3", "echo 'yes'", ""),
            ("call", "", "$count == 3", "@greet('Ada')", ""),
            ("assignment", "", "$count == 3", "$count = 0", ""),
            ("compound", "", "$count == 3", "$count += 1", ""),
            ("break", "for name in $names {\n  ", "$name == 'ada'", "break", "\n}"),
            ("continue", "for name in $names {\n  ", "$name == 'ada'", "continue", "\n}"),
            ("return", "fn check(flag: bool) {\n  ", "$flag", "return 'set'", "\n  return 'unset'\n}\necho @check(true)"),
            ("throw", "fn need(flag: bool) {\n  ", "not $flag", "throw Validation \"flag needed\"", "\n  return true\n}\necho @need(true) catch => false"),
        };

        private static EditorScenario Script(string id, string body, EditorCheck check) =>
            new EditorScenario(id, File, null, Setup + body + Uses, check);

        /// <summary>After the line being checked: uses of everything Setup declares, so nothing is reported unused.</summary>
        private const string Uses = "\n@greet('Bea')\necho $ready\necho $count\necho $names\n";

        public static IEnumerable<EditorScenario> All()
        {
            foreach ((string spacing, string arrow) in Arrows)
            {
                string id = "one-line-if-" + spacing;
                yield return Script($"{id}-clean", $"if $ready{arrow}@greet('Ada')‸", ReportsNothing());
                yield return Script($"{id}-clean-echo", $"if $count > 2{arrow}echo 'more than two'‸", ReportsNothing());
                yield return Script($"{id}-hover-condition", $"if $rea‸dy{arrow}echo 'yes'", Hovers("$ready: bool"));
                yield return Script($"{id}-hover-statement", $"if $ready{arrow}echo $cou‸nt", Hovers("$count: number"));
                yield return Script($"{id}-hover-function", $"if $ready{arrow}@gre‸et('Ada')", Hovers("@greet(who: string)"));
                yield return Script($"{id}-variables-in-condition", $"if $‸{arrow}echo 'yes'", ShowsAfterTyping("$", "ready", "count"));
                yield return Script($"{id}-variables-in-statement", $"if $ready{arrow}echo $‸", ShowsAfterTyping("$", "ready", "count"));
                yield return Script($"{id}-functions-in-statement", $"if $ready{arrow}@‸", ShowsAfterTyping("@", "greet"));
                yield return Script($"{id}-statement-keywords", $"if $ready{arrow}ec‸", ShowsAfterTyping(null, "echo"));
                yield return Script($"{id}-methods-in-statement", $"if $ready{arrow}echo $names->‸", ShowsAfterTyping(">", "count", "map"));
                yield return Script($"{id}-signature-in-statement", $"if $ready{arrow}@greet(‸)", SignatureShows("greet("));
                yield return Script($"{id}-error-in-statement", $"if $ready{arrow}echo $nope‸", Reports("KS4001", DiagnosticSeverity.Error));
                yield return Script($"{id}-error-in-condition", $"if $nope‸{arrow}echo 'yes'", Reports("KS4001", DiagnosticSeverity.Error));
                yield return Script($"{id}-lambda-in-condition", $"if $names->any(fn(name) => $na‸me == 'ada'){arrow}echo 'found'", Hovers("param $name: string"));
                yield return Script($"{id}-lambda-clean", $"if $names->any(fn(name) => $name == 'ada'){arrow}echo 'found'‸", ReportsNothing());
                yield return Script($"{id}-no-statement", $"if $ready{arrow}‸", ReportsError("Write what to do after =>"));
                yield return Script($"{id}-block-after-arrow", $"if $ready{arrow}{{ echo 'yes' }}‸", ReportsError("Drop the =>"));
                yield return Script($"{id}-chain", $"if $count == 1{arrow}echo 'one'\nelif $count == 3{arrow}echo 'thr‸ee'\nelse{arrow}echo 'other'", ReportsNothing());
                yield return Script($"{id}-colours-dont-overlap", $"if $ready{arrow}@greet('Ada')‸", TokensDoNotOverlap());
            }

            // The arrow left out (if $tie == null break), or then in its place: "did you mean =>", on the statement,
            // with a fix that writes the arrow, at every caret position in the statement's first word and every gap.
            foreach ((string spacing, string gap) in Gaps)
            {
                foreach ((string name, string before, string test, string statement, string after) in Statements)
                {
                    string id = $"one-line-if-missing-arrow-{name}-{spacing}";
                    string indent = before.Length == 0 ? "" : "  ";
                    string condition = $"if {test}{gap}";
                    string fixedLine = $"{indent}{condition}=> {statement}";
                    int word = statement.IndexOfAny(new[] { ' ', '(' }) is int w and > 0 ? w : statement.Length;
                    for (int caret = 0; caret <= word; caret++)
                    {
                        string line = condition + statement.Insert(caret, "‸");
                        yield return Script($"{id}-at-{caret}-error", before + line + after, ReportsError("Did you mean =>?"));
                        yield return Script($"{id}-at-{caret}-fix", before + line + after, FixWrites("Add =>", fixedLine));
                    }
                    yield return Script($"{id}-fixed", $"{before}{condition}=> {statement}‸{after}", ReportsNothing());
                    yield return Script($"{id}-then", $"{before}{condition}th‸en{gap}{statement}{after}", Expect.All(ReportsError("Did you mean =>?"), FixWrites("Change then to =>", $"{indent}{condition}=>{gap}{statement}")));
                }
                yield return Script($"one-line-if-missing-arrow-elif-{spacing}", $"if $count == 1 => echo 'one'\nelif $count == 3{gap}ec‸ho 'three'", Expect.All(ReportsError("Did you mean =>? Write => before what the one-line elif does"), FixWrites("Add =>", $"elif $count == 3{gap}=> echo 'three'")));
                yield return Script($"one-line-if-missing-arrow-else-{spacing}", $"if $count == 1 => echo 'one'\nelse{gap}ec‸ho 'other'", Expect.All(ReportsError("Did you mean =>? Write => before what the one-line else does"), FixWrites("Add =>", $"else{gap}=> echo 'other'")));
                yield return Script($"one-line-if-then-block-{spacing}", $"if $ready{gap}th‸en{gap}{{ echo 'yes' }}", Expect.All(ReportsError("Drop then"), Offers("Remove then")));
                yield return Script($"one-line-if-then-nothing-after-{spacing}", $"if $ready{gap}th‸en", ReportsError("Write what to do after =>"));
                // A condition that still needs a value isn't missing an arrow: the next word is part of it.
                yield return Script($"one-line-if-joined-condition-{spacing}", $"if $ready and{gap}$count > 2 => echo 'both'‸", ReportsNothing());
                yield return Script($"one-line-if-not-condition-{spacing}", $"if not{gap}$ready => echo 'not yet'‸", ReportsNothing());
                yield return Script($"one-line-if-block-condition-{spacing}", $"if‸ $count > 2{gap}{{\n  echo 'big'\n}}", Expect.All(ReportsNoErrors(), Reports("KS6027")));
            }

            // KS6027: an if whose block does one simple thing is written on one line, with a fix that writes it, at
            // every caret position on the if and in every spacing of the block.
            foreach ((string spacing, string gap) in Gaps)
            {
                foreach ((string name, string before, string test, string statement, string after) in Statements)
                {
                    string id = $"one-line-if-block-{name}-{spacing}";
                    string indent = before.Length == 0 ? "" : "  ";
                    string block = $"if {test}{gap}{{\n{indent}  {statement}\n{indent}}}";
                    for (int caret = 0; caret <= 2; caret++)
                    {
                        string marked = block.Insert(caret, "‸");
                        yield return Script($"{id}-at-{caret}-warns", before + marked + after, Reports("KS6027", DiagnosticSeverity.Warning, $"write it on one line: if {test} => {statement}"));
                        yield return Script($"{id}-at-{caret}-fix", before + marked + after, FixWrites("Write it on one line", $"{indent}if {test} => {statement}"));
                    }
                    yield return Script($"{id}-same-line", $"{before}i‸f {test}{gap}{{ {statement} }}{after}", FixWrites("Write it on one line", $"{indent}if {test} => {statement}"));
                    yield return Script($"{id}-only-warning", $"{before}if {test}{gap}{{\n{indent}  {statement}‸\n{indent}}}{after}", Expect.All(ReportsNoErrors(), ReportsCount(1)));
                }
            }

            // Blocks that stay blocks: more than one thing, a comment, an else, a block statement, a long line.
            yield return Script("one-line-if-block-two-statements", "if $ready {\n  echo 'yes'\n  echo $count‸\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-comment", "if $ready {\n  // why it greets\n  @greet('Ada')‸\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-with-else", "if $ready {\n  echo 'yes'‸\n} else {\n  echo 'no'\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-with-elif", "if $count == 1 {\n  echo 'one'‸\n} elif $count == 3 {\n  echo 'three'\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-loop", "if $ready {\n  for name in $names {\n    echo $name‸\n  }\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-nested-if", "if $ready {\n  if $count > 2 => echo 'both'‸\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-too-long", "if $ready and $count > 2 and $names->count() > 1 {\n  echo 'all three of them are true today'‸\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-block-catch-condition", "fn load() {\n  return true\n}\nif @load() catch => false {\n  echo 'loaded'‸\n}", DoesNotReport("KS6027"));
            yield return Script("one-line-if-arrow-not-reported", "if $ready => echo 'yes'‸", DoesNotReport("KS6027"));

            // Where a one-line if sits, and what it can't hold.
            yield return Script("one-line-if-continue", "for name in $names {\n  if $name == 'ada' => continue‸\n  echo $name\n}", ReportsNothing());
            yield return Script("one-line-if-return", "fn first_long(words: string[]) {\n  for word in $words {\n    if $word->count() > 3 => return $word‸\n  }\n  return null\n}\necho @first_long($names)", ReportsNothing());
            yield return Script("one-line-if-assignment", "$label = 'few'\nif $count > 2 => $label = 'many'‸\necho $label", ReportsNothing());
            yield return Script("one-line-if-catch-in-condition", "fn load() {\n  return true\n}\nif @load() catch => false => echo 'loaded'‸", ReportsNothing());
            yield return Script("one-line-if-block-fix", "if $ready => ‸{ echo 'yes' }", Offers("Remove =>"));
            yield return Script("one-line-if-statement-on-next-line", "if $ready =>‸\n  echo 'yes'", ReportsError("Write what to do after =>"));
            yield return Script("one-line-if-no-loop-inside", "if $ready => for‸ name in $names { echo $name }", ReportsError("A one-line if does one simple statement"));
            yield return Script("one-line-if-no-nested-if", "if $ready => if‸ $count > 2 => echo 'both'", ReportsError("A one-line if does one simple statement"));
            yield return Script("one-line-if-else-after-block", "if $ready {\n  echo 'yes'\n} else => echo 'no'‸", ReportsNothing());
            yield return Script("one-line-if-else-on-same-line", "if $ready => echo 'yes' el‸se => echo 'no'", ReportsError("Put else on a new line"));
            yield return Script("one-line-if-half-written", "if‸ =>", ReportsError());
            yield return Script("one-line-if-inside-block", "if $ready {\n  if $count > 2 => echo $cou‸nt\n}", Hovers("$count: number"));
        }
    }
}
