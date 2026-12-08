using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Syntax;

namespace KScript.Language.Tests
{
    /// <summary>
    /// A method a record's <c>type</c> doesn't declare: <c>$sum->add()</c> on a Sum fails when it runs, so the editor
    /// says the Sum has no ->add(), as the run does, not that ->add() works on dates. Its hover shows no date docs.
    /// </summary>
    public class RecordMethodTests
    {
        private static readonly LanguageService Service = new LanguageService();

        private const string Sum = "type Sum {\n  x: number\n  fn plus(other: Sum): Sum => Sum(x: .x + $other.x)\n}\n\n";

        private static List<Diagnostic> Problems(string text) =>
            Service.Analyze(text, "test.kscript").Diagnostics.Where(d => d.Code is not ("KS6003" or "KS6002")).ToList();

        [Fact]
        public void A_method_the_type_lacks_is_an_error_that_names_the_type()
        {
            Diagnostic wrong = Assert.Single(Problems(Sum + "$s = Sum(x: 1)\n$t = $s->add($s)\necho $t\n"));
            Assert.Equal(DiagnosticSeverity.Error, wrong.Severity);
            Assert.Equal(DiagnosticCodes.UnknownMethod, wrong.Code);
            Assert.Equal("A Sum has no method ->add(). Methods are added with fn inside the type.", wrong.Message);
        }

        [Fact]
        public void A_close_spelling_of_its_own_method_is_suggested()
        {
            Diagnostic wrong = Assert.Single(Problems(Sum + "$s = Sum(x: 1)\n$t = $s->plsu($s)\necho $t\n"));
            Assert.Contains("Did you mean ->plus()?", wrong.Message);
        }

        [Fact]
        public void A_record_from_a_function_of_that_type_is_checked_too()
        {
            Diagnostic wrong = Assert.Single(Problems(Sum + "fn find(): Sum => Sum(x: 1)\n$t = @find()->add(@find())\necho $t\n"));
            Assert.Equal("A Sum has no method ->add(). Methods are added with fn inside the type.", wrong.Message);
        }

        [Fact]
        public void A_type_from_an_imported_script_is_checked_too()
        {
            string folder = Path.Combine(Path.GetTempPath(), "kscript-record-methods");
            string script = Path.Combine(folder, "scripts", "solve.kscript");
            string source = "import \"../types/sum.kscript\"\n\nfn find(): Sum => Sum(x: 1)\n$t = @find()->add(@find())\necho $t\necho @find()->plus(@find())\n";
            var files = new MemoryFiles()
                .Add(Path.Combine(folder, "kscript.json"), "{}")
                .Add(Path.Combine(folder, "types", "sum.kscript"), Sum)
                .Add(script, source);
            var service = new LanguageService(files: files);
            Diagnostic wrong = Assert.Single(service.Analyze(source, script).Diagnostics, d => d.Code is not ("KS6003" or "KS6002"));
            Assert.Equal(DiagnosticSeverity.Error, wrong.Severity);
            Assert.Equal("A Sum has no method ->add(). Methods are added with fn inside the type.", wrong.Message);
        }

        [Fact]
        public void Methods_every_value_has_still_work()
        {
            Assert.Empty(Problems(Sum + "$s = Sum(x: 1)\necho $s->convert(to: json)\necho $s->plus($s)\n"));
        }

        [Fact]
        public void Hover_on_a_method_the_type_lacks_shows_no_other_types_docs()
        {
            (string text, int offset) = TestHelpers.WithCaret(Sum + "$s = Sum(x: 1)\n$t = $s->a‸dd($s)\necho $t\n");
            HoverResult hover = Service.GetHover(Service.Analyze(text, "test.kscript"), offset);
            Assert.True(hover == null || !hover.Markdown.Contains("date", StringComparison.Ordinal), hover?.Markdown);
        }
    }
}
