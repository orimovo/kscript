using KScript.Language.Features;

namespace KScript.Language.Tests
{
    /// <summary>Completion after extend: the types methods can be added to.</summary>
    public class ExtendCompletionTests
    {
        private static readonly LanguageService Service = new LanguageService();

        private static List<CompletionItem> Complete(string textWithCaret, string trigger = null)
        {
            string root = Directory.CreateTempSubdirectory().FullName;
            File.WriteAllText(Path.Combine(root, "kscript.json"), "{}");
            Directory.CreateDirectory(Path.Combine(root, "types"));
            Directory.CreateDirectory(Path.Combine(root, "extensions"));
            File.WriteAllText(Path.Combine(root, "types", "weekday.kscript"), "enum Weekday { monday, tuesday }\n");
            File.WriteAllText(Path.Combine(root, "types", "slot.kscript"), "type Slot { at: string }\n");
            (string text, int offset) = TestHelpers.WithCaret(textWithCaret);
            return Service.GetCompletions(Service.Analyze(text, Path.Combine(root, "extensions", "day.kscript")), offset, trigger);
        }

        [Theory]
        [InlineData("extend ‸")]
        [InlineData("extend S‸ {\n}")]
        public void Extend_offers_built_in_and_project_types_with_their_import(string source)
        {
            List<CompletionItem> items = Complete(source);

            Assert.Contains(items, i => i.Label == "date" && i.AdditionalEdits == null);
            CompletionItem slot = Assert.Single(items, i => i.Label == "Slot");
            Assert.Contains("types/slot.kscript", Assert.Single(slot.AdditionalEdits).NewText);
            // An enum can't be extended, and no method goes where the type's name does. (fn is a type: functions can be extended.)
            Assert.DoesNotContain(items, i => i.Label is "Weekday" or "override fn" or "any");
        }

        [Fact]
        public void A_space_after_extend_asks_for_the_type()
        {
            Assert.Contains(Complete("extend ‸", " "), i => i.Label == "string");
        }

        [Fact]
        public void A_type_declared_here_needs_no_import()
        {
            List<CompletionItem> items = Complete("type Range { from: int }\nextend R‸");

            Assert.Null(Assert.Single(items, i => i.Label == "Range").AdditionalEdits);
        }
    }
}
