namespace KScript.Language.Tests.Editor
{
    /// <summary>Runs <see cref="TypeNameScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class TypeNameScenarioTests
    {
        public static IEnumerable<object[]> Ids() => TypeNameScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUniqueAcrossAllScenarios() =>
            Assert.Empty(TypeNameScenarios.All().Select(s => s.Id).Intersect(EditorScenarios.All.Select(s => s.Id))
                .Concat(TypeNameScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key)));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = TypeNameScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
