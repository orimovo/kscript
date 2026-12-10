using KScript.Language.Analysis;
using KScript.Language.Features;
using KScript.Syntax;

namespace KScript.Language.Tests
{
    /// <summary>
    /// KS2007: every variable holds its own copy of a list, map, record or graph, so a function whose last use of a
    /// parameter or local is a change through it loses that change. The warning says so, and stays quiet whenever
    /// something reads the value afterwards.
    /// </summary>
    public class LostChangeTests
    {
        private static readonly LanguageService Service = new LanguageService(files: EmptyFileSystem.Instance);

        private static List<Diagnostic> Lost(string text) =>
            Service.Analyze(text, Path.Combine(Path.GetTempPath(), "a.kscript")).Diagnostics.Where(d => d.Code == DiagnosticCodes.LostChange).ToList();

        public static IEnumerable<object[]> Spacings() => new[] { "", " ", "   ", "\t" }.Select(s => new object[] { s });

        [Theory]
        [MemberData(nameof(Spacings))]
        public void AParameterChangedLastIsReported(string space)
        {
            string text = $"fn bump(state: map) {{\n  $state.count{space}={space}$state.count{space}+{space}1\n  return true\n}}\necho @bump({{ count: 0 }})\n";
            Diagnostic d = Assert.Single(Lost(text));
            Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
            Assert.Equal("This change to $state is lost: nothing reads $state after it, and $state is this function's own copy of what the caller passed. Return $state to keep the change.", d.Message);
            Assert.Equal("state", text.Substring(d.Span.Start, d.Span.Length).TrimStart('$'));
        }

        [Theory]
        [InlineData("fn reset(items: list) {\n  $items[0] = 0\n}\n@reset([1])\n")]
        [InlineData("fn reset(items: list) {\n  $items[0] += 1\n}\n@reset([1])\n")]
        [InlineData("fn rename(settings: map) {\n  $settings.theme = 'dark'\n  echo 'done'\n}\n@rename({})\n")]
        [InlineData("fn rename(settings: map) {\n  $settings['theme'] = 'dark'\n}\n@rename({})\n")]
        public void AChangeNothingReadsIsReported(string text) => Assert.Single(Lost(text));

        [Fact]
        public void AChangedParameterIsNotAlsoCalledUnused()
        {
            const string text = "fn reset(items: list) {\n  $items[0] = 0\n}\n@reset([1])\n";
            Diagnostic[] all = Service.Analyze(text, Path.Combine(Path.GetTempPath(), "a.kscript")).Diagnostics.ToArray();
            Assert.DoesNotContain(all, d => d.Code == DiagnosticCodes.UnusedParameter);
        }

        [Fact]
        public void ALocalCopyChangedLastIsReported()
        {
            const string text = "fn first(): int {\n  $copy = [1, 2]\n  echo $copy[0]\n  $copy[0] = 5\n  return 1\n}\necho @first()\n";
            Diagnostic d = Assert.Single(Lost(text));
            Assert.EndsWith("and changing $copy doesn't change the value it was copied from.", d.Message);
        }

        [Theory]
        [InlineData("fn bump(state: map): map {\n  $state.count += 1\n  return $state\n}\necho @bump({ count: 0 })\n")]
        [InlineData("fn bump(state: map): int {\n  $state.count += 1\n  return $state.count\n}\necho @bump({ count: 0 })\n")]
        [InlineData("fn bump(state: map) {\n  $state.count += 1\n  echo $state\n}\n@bump({ count: 0 })\n")]
        [InlineData("fn fill(items: list) {\n  for i in 0..3 {\n    if $items[0] > 2 {\n      break\n    }\n    $items[0] = $i\n  }\n}\n@fill([0])\n")]
        [InlineData("fn swap(state: map) {\n  $state = { count: 1 }\n}\n@swap({})\n")]
        [InlineData("$state = { count: 0 }\n$state.count = 1\n")]
        [InlineData("fn bump(_state: map) {\n  $_state.count = 1\n}\n@bump({})\n")]
        [InlineData("type Board {\n  squares: list = []\n  fn clear() {\n    .squares[0] = 0\n  }\n}\nBoard()->clear()\n")]
        public void AChangeThatIsReadOrKeptIsFine(string text) => Assert.Empty(Lost(text));

        // A function inside another (fn clear() { }, or fn() { } kept in a variable) shares the outer function's
        // variables: its change stays, and a later call can read it, whatever order the text puts them in.
        [Theory]
        [InlineData("fn run() {\n  $flags = [false, false]\n  fn mark() { $flags[0] = true }\n  fn clear() { $flags[0] = false }\n  @mark()\n  @clear()\n  echo $flags\n}\n@run()\n")]
        [InlineData("fn run() {\n  $flags = [false, false]\n  fn show() { echo $flags }\n  fn clear() { $flags[0] = false }\n  @clear()\n  @show()\n}\n@run()\n")]
        [InlineData("fn run() {\n  $todos = [null]\n  fn get(): any { return $todos[0] }\n  fn clear() { $todos[0] = null }\n  @clear()\n  echo @get()\n}\n@run()\n")]
        [InlineData("fn run() {\n  $flags = [false]\n  fn show() { echo $flags }\n  $flags[0] = true\n  @show()\n}\n@run()\n")]
        [InlineData("fn run() {\n  $flags = [false]\n  $show = fn() { echo $flags }\n  $mark = fn() { $flags[0] = true }\n  $mark()\n  $show()\n}\n@run()\n")]
        [InlineData("fn run() {\n  $flags = [false]\n  $show = fn() => $flags\n  $flags[0] = true\n  echo $show()\n}\n@run()\n")]
        public void AChangeANestedFunctionSharesIsFine(string text) => Assert.Empty(Lost(text));

        // A variable the nested function declares itself is still its own copy.
        [Fact]
        public void ANestedFunctionsOwnLocalChangedLastIsReported()
        {
            const string text = "fn run() {\n  fn inner() {\n    $copy = [1]\n    echo $copy\n    $copy[0] = 2\n  }\n  @inner()\n}\n@run()\n";
            Assert.Single(Lost(text));
        }
    }
}
