using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Syntax.Text;
using static KScript.Language.Tests.TestHelpers;

namespace KScript.Language.Tests
{
    public class TypeDefinitionTests
    {
        private static int TypeDefinitionAt(string marked)
        {
            (string text, int offset) = WithCaret(marked);
            LanguageService service = new LanguageService(files: EmptyFileSystem.Instance);
            DocumentAnalysis analysis = service.Analyze(text, "/tmp/type-definition.kscript");
            List<SourceLocation> found = service.GetTypeDefinition(analysis, offset);
            return found.Count == 0 ? -1 : found[0].Span.Start;
        }

        private const string Point = "type Point {\n  x: int\n  y: int\n}\n";

        [Theory]
        [InlineData("$point: Point = { x: 1, y: 2 }\necho $po‸int.x")]
        [InlineData("fn origin(): Point => { x: 0, y: 0 }\n$p = @orig‸in()")]
        [InlineData("$points: Point[] = []\necho $poi‸nts")]
        [InlineData("type Line {\n  from: Point\n}\n$line: Line = { from: { x: 0, y: 0 } }\necho $line.fr‸om")]
        public void TheValuesTypeIsWhereItsTypeIsDeclared(string code)
        {
            string text = Point + code;
            Assert.Equal(text.IndexOf("Point", StringComparison.Ordinal), TypeDefinitionAt(Point + code));
        }

        [Fact]
        public void ATypeNameGoesToItself()
        {
            Assert.Equal(Point.IndexOf("Point", StringComparison.Ordinal), TypeDefinitionAt(Point + "$p = {} as Po‸int"));
        }

        [Theory]
        [InlineData("$name = 'LOST'\necho $na‸me")]
        [InlineData("$n = 3\necho $‸n")]
        public void BuiltInTypesHaveNone(string code) => Assert.Equal(-1, TypeDefinitionAt(code));
    }
}
