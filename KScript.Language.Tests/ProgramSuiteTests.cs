using KScript.Language.Analysis;
using KScript.Language.Features;

namespace KScript.Language.Tests
{
    /// <summary>
    /// The programs in samples/programs are whole programs of several files each. SampleTests checks that every file
    /// has no problems; these check that the editor knows what the values in them are, as a person hovering would
    /// see, so a type the editor loses along a chain of imports, methods and loops fails here.
    /// </summary>
    public class ProgramSuiteTests
    {
        private static readonly LanguageService Service = new LanguageService();

        private static string Root => Path.Combine(AppContext.BaseDirectory, "samples", "programs");

        /// <summary>The first line of the hover on the <paramref name="occurrence"/>th <c>$name</c> in the file.</summary>
        private static string Hover(string file, string name, int occurrence)
        {
            string path = Path.Combine(Root, file);
            string text = File.ReadAllText(path);
            DocumentAnalysis analysis = Service.Analyze(text, path);
            System.Text.RegularExpressions.Match found = System.Text.RegularExpressions.Regex.Matches(text, @"\$" + name + @"\b")
                .Skip(occurrence).FirstOrDefault();
            Assert.True(found != null, $"{file} has no ${name} number {occurrence + 1}.");
            int at = found.Index;
            string markdown = Service.GetHover(analysis, at + 1)?.Markdown ?? string.Empty;
            return markdown.Split('\n').FirstOrDefault(l => l.Length > 0 && !l.StartsWith("```", StringComparison.Ordinal)) ?? string.Empty;
        }

        [Theory]
        // A typed graph keeps its node and edge types through a function's return, and its edges and routes know them.
        [InlineData("routes/main.kscript", "roads", 0, "let $roads: graph(of: string, edge: Road)")]
        [InlineData("routes/main.kscript", "road", 0, "param $road: graph_edge")]
        [InlineData("routes/main.kscript", "quick", 0, "let $quick: graph_path")]
        [InlineData("routes/main.kscript", "towns", 0, "param $towns: string[]")]
        [InlineData("routes/rounds.kscript", "next", 0, "let $next: Drop")]
        [InlineData("routes/rounds.kscript", "stops", 0, "let $stops: Stop[]")]
        // A ```csv block's rows have its header's columns.
        [InlineData("routes/network.kscript", "row", 0, "loop $row: {")]
        // Records with operators, from a factory, a typed list and a match.
        [InlineData("warehouse/main.kscript", "floor", 0, "let $floor: Floor")]
        [InlineData("warehouse/main.kscript", "moves", 0, "let $moves: Move[]")]
        [InlineData("warehouse/main.kscript", "furthest", 0, "let $furthest: Robot")]
        [InlineData("warehouse/types/floor.kscript", "next", 0, "let $next: Point[]")]
        [InlineData("warehouse/types/robot.kscript", "order", 0, "let $order: Heading[]")]
        // The value of a map literal whose values are all text.
        [InlineData("warehouse/main.kscript", "script", 0, "loop $script: string")]
        // A map's keys are text.
        [InlineData("calculator/main.kscript", "name", 0, "loop $name: string")]
        [InlineData("calculator/main.kscript", "statements", 0, "let $statements: Node[]")]
        [InlineData("ledger/main.kscript", "payments", 0, "let $payments: Payment[]")]
        [InlineData("ledger/main.kscript", "category", 0, "loop $category: string")]
        [InlineData("library/main.kscript", "late", 0, "let $late: Loan[]")]
        [InlineData("library/main.kscript", "book", 0, "loop $book: Book")]
        [InlineData("spreadsheet/main.kscript", "sheet", 0, "let $sheet: Sheet")]
        public void The_editor_knows_each_values_type(string file, string name, int occurrence, string expected)
        {
            Assert.Equal(expected, Hover(file, name, occurrence));
        }
    }
}
