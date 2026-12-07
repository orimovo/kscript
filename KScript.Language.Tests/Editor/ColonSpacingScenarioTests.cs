namespace KScript.Language.Tests.Editor
{
    /// <summary>Runs <see cref="ColonSpacingScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class ColonSpacingScenarioTests
    {
        public static IEnumerable<object[]> Ids() => ColonSpacingScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUniqueAcrossAllScenarios() =>
            Assert.Empty(ColonSpacingScenarios.All().Select(s => s.Id).Intersect(EditorScenarios.All.Select(s => s.Id))
                .Concat(ColonSpacingScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key)));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = ColonSpacingScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
