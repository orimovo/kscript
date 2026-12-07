namespace KScript.Language.Tests.Editor
{
    /// <summary>Runs <see cref="ReadWriteScenarios"/> as <see cref="EditorScenarioTests"/> runs the others.</summary>
    public class ReadWriteScenarioTests
    {
        public static IEnumerable<object[]> Ids() => ReadWriteScenarios.All().Select(s => new object[] { s.Id });

        [Fact]
        public void IdsAreUniqueAcrossAllScenarios() =>
            Assert.Empty(ReadWriteScenarios.All().Select(s => s.Id).Intersect(EditorScenarios.All.Select(s => s.Id))
                .Concat(ReadWriteScenarios.All().GroupBy(s => s.Id).Where(g => g.Count() > 1).Select(g => g.Key)));

        [Theory]
        [MemberData(nameof(Ids))]
        public void Scenario(string id)
        {
            EditorScenario scenario = ReadWriteScenarios.All().Single(s => s.Id == id);
            string failure = scenario.Check(new EditorContext(scenario));
            Assert.True(failure == null, $"{id} ({scenario.File}): {failure}");
        }
    }
}
