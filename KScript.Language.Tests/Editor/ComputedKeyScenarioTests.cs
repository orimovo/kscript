namespace KScript.Language.Tests.Editor
{
    /// <summary>Runs <see cref="ComputedKeyScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class ComputedKeyScenarioTests
    {
        public static IEnumerable<object[]> Ids() => ComputedKeyScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUniqueAcrossAllScenarios() =>
            Assert.Empty(ComputedKeyScenarios.All().Select(s => s.Id).Intersect(EditorScenarios.All.Select(s => s.Id))
                .Concat(ComputedKeyScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key)));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = ComputedKeyScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
