using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Syntax;

namespace KScript.Language.Tests
{
    /// <summary>
    /// What the editor got wrong in the programs of samples/programs, each in a few lines: false problems, problems it
    /// missed, and values whose type it lost.
    /// </summary>
    public class ProgramFixTests
    {
        private static readonly LanguageService Service = new LanguageService();

        private static List<Diagnostic> Problems(string text) =>
            Service.Analyze(text, "test.kscript").Diagnostics.Where(d => d.Code is not ("KS6003" or "KS6002")).ToList();

        private static void NoProblems(string text)
        {
            List<Diagnostic> problems = Problems(text);
            Assert.True(problems.Count == 0, string.Join("\n", problems.Select(p => $"{p.Code} {p.Message}")));
        }

        private static string Hover(string text, string name, int occurrence = 0)
        {
            DocumentAnalysis analysis = Service.Analyze(text, "test.kscript");
            int at = System.Text.RegularExpressions.Regex.Matches(text, @"\$" + name + @"\b").Skip(occurrence).First().Index;
            string markdown = Service.GetHover(analysis, at + 1)?.Markdown ?? string.Empty;
            return markdown.Split('\n').FirstOrDefault(l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal)) ?? string.Empty;
        }

        private const string Roads = "type Road {\n  minutes: int\n  closed: bool = false\n}\n\n";

        [Fact]
        public void A_graph_parameters_edge_type_counts_as_used_and_must_be_known()
        {
            const string Text = "fn quickest(roads: graph(of: string, edge: Road)): number => " +
                "$roads->path(from: 'a', to: 'b', by: .minutes)?.cost ?? -1\n";

            NoProblems(Roads + Text);
            Diagnostic unknown = Assert.Single(Problems(Text));
            Assert.Contains("Unknown type 'Road'", unknown.Message);
        }

        [Fact]
        public void A_typed_graphs_callbacks_get_its_edges_and_nodes()
        {
            const string Text = Roads + "$roads: graph(of: string, edge: Road) = []\n" +
                "$fast = $roads->path(from: 'a', to: 'b', where: fn(road) => not $road.closed)\n" +
                "echo $fast.nodes\n" +
                "echo $roads->walk(from: 'a', until: fn(town) => $town == 'b')\n" +
                "echo $roads->groups()->map(fn(towns) => $towns->join('/'))\n";

            NoProblems(Text);
            Assert.Equal("let $roads: graph(of: string, edge: Road)", Hover(Text, "roads"));
            Assert.Equal("param $road: graph_edge", Hover(Text, "road"));
            Assert.Equal("param $town: string", Hover(Text, "town"));
            Assert.Equal("param $towns: string[]", Hover(Text, "towns"));
        }

        [Fact]
        public void An_edges_misspelt_field_is_named_with_the_fields_it_has()
        {
            const string Text = Roads + "$roads: graph(of: string, edge: Road) = []\n" +
                "echo $roads->path(from: 'a', to: 'b', by: .minuts, where: fn(road) => not $road.closd)\n";

            List<Diagnostic> problems = Problems(Text);
            Assert.Equal(2, problems.Count);
            Assert.All(problems, p => Assert.Equal("KS5010", p.Code));
            Assert.Contains(problems, p => p.Message.Contains("'minuts'. Did you mean minutes?"));
            Assert.Contains(problems, p => p.Message.Contains("'closd'. Did you mean closed?"));
        }

        [Fact]
        public void A_map_literals_values_and_any_maps_keys_are_typed_in_a_loop()
        {
            const string Text = "$scripts = { picker: 'F2', sorter: 'R' }\n" +
                "for name, script in $scripts {\n  echo $script->upper()\n}\n" +
                "fn scores(): map => { ann: 3 }\n\nfor key in @scores()->keys() {\n  echo $key\n}\n";

            NoProblems(Text);
            Assert.Equal("loop $script: string", Hover(Text, "script"));
            Assert.Equal("loop $key: string", Hover(Text, "key"));
        }

        [Fact]
        public void A_csv_blocks_rows_have_its_header_columns()
        {
            const string Text = "$table = ```csv\n  town,minutes\n  Ashby,12\n  ```\n" +
                "for row in $table->cells() {\n  echo $row.minutes + 1\n}\n";

            NoProblems(Text);
            DocumentAnalysis analysis = Service.Analyze(Text, "test.kscript");
            string hover = Service.GetHover(analysis, Text.IndexOf("$row", StringComparison.Ordinal) + 1).Markdown;
            Assert.Contains("town: string", hover);
            Assert.Contains("minutes: number", hover);
        }

        [Fact]
        public void An_enum_word_in_a_ternary_takes_the_parameters_or_fields_type()
        {
            const string Kinds = "enum Shade { red, blue }\n\ntype Paint {\n  shade: Shade\n}\n\n" +
                "fn paint(color: Shade): string => \"{ $color }\"\n\n$warm = true\n";

            NoProblems(Kinds + "echo @paint(color: $warm ? .red : .blue)\necho Paint(shade: $warm ? .red : .blue)\n");
            Diagnostic call = Assert.Single(Problems(Kinds + "echo @paint($warm ? .red : .bleu)\n"));
            Assert.Contains("Shade has no 'bleu'", call.Message);
            Diagnostic field = Assert.Single(Problems(Kinds + "echo Paint(shade: .reed)\n"));
            Assert.Contains("Shade has no 'reed'", field.Message);
        }

        [Fact]
        public void An_operator_on_the_right_of_an_unknown_value_is_not_called_missing()
        {
            const string Text = "type Point {\n  x: int\n\n  operator +(other: Point): Point => Point(x: .x + $other.x)\n\n" +
                "  fn moved(): Point[] => [Point(x: 1)]->map(fn(step) => $this + $step)\n}\n";

            Assert.DoesNotContain(Problems(Text), p => p.Message.Contains("has no operator"));
        }

        [Fact]
        public void A_records_own_method_given_to_push_is_called_not_mapped()
        {
            const string Text = "type Reader {\n  words: string[]\n  at: int = 0\n\n" +
                "  fn all(): string[] {\n    $found: string[] = []\n    while .at < .words->count() {\n" +
                "      $found = $found->push(.next())\n    }\n    return $found\n  }\n\n" +
                "  private fn next(): string {\n    .at += 1\n    return .words[.at - 1]\n  }\n}\n";

            NoProblems(Text);
        }
    }
}
