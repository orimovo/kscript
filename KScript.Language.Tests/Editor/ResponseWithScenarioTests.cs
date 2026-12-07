namespace KScript.Language.Tests.Editor
{
    /// <summary>Runs <see cref="ResponseWithScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class ResponseWithScenarioTests
    {
        public static IEnumerable<object[]> Ids() => ResponseWithScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUniqueAcrossAllScenarios() =>
            Assert.Empty(ResponseWithScenarios.All().Select(s => s.Id).Intersect(EditorScenarios.All.Select(s => s.Id))
                .Concat(ResponseWithScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key)));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = ResponseWithScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
