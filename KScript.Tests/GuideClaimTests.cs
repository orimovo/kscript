using System.Text.RegularExpressions;

namespace KScript.Tests;

/// <summary>
/// Guides whose examples say what each line gives, as the method guides do (<c>echo $err.type // 'NotFound'</c>): every
/// runnable example (a <c>```kscript try</c> fence) runs, and each line whose comment opens with a value has to give
/// that value. Add a guide here once its examples are written that way, so its claims can't drift from what KScript does.
/// </summary>
public class GuideClaimTests
{
    /// <summary>The guides in docs/ whose claims are checked.</summary>
    public static readonly string[] Checked = { "handling-errors.md" };

    public static IEnumerable<object[]> Guides() => Checked.Select(g => new object[] { g });

    private static readonly Regex RunnableFence = new Regex(@"^(`{3,})kscript[ \t]+([^\n]*\btry\b[^\n]*)\n(.*?)^\1[ \t]*$", RegexOptions.Multiline | RegexOptions.Singleline);

    [Theory]
    [MemberData(nameof(Guides))]
    public void Every_runnable_example_gives_what_its_comments_say(string file)
    {
        string markdown = File.ReadAllText(Path.Combine(KScript.Tests.Conventions.CliConventionTests.RepoRoot(), "docs", file)).Replace("\r\n", "\n");
        var problems = new List<string>();
        int claims = 0;
        foreach (Match fence in RunnableFence.Matches(markdown))
        {
            int line = markdown.Take(fence.Index).Count(c => c == '\n') + 1;
            (string code, List<string> lines) = MethodGuideTests.Claims(fence.Groups[3].Value);
            string output;
            try
            {
                output = MethodGuideTests.RunExample(code, new List<(string, string)>());
            }
            catch (KScript.Runtime.KScriptException e)
            {
                problems.Add($"{file}:{line}: the example stops with {e.Message}");
                continue;
            }
            foreach (Match m in MethodGuideTests.Result.Matches(output))
            {
                claims++;
                if (m.Groups[2].Value != m.Groups[3].Value)
                    problems.Add($"{file}:{line}: {lines[int.Parse(m.Groups[1].Value) - 1]}\n    gives {m.Groups[2].Value}");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(claims > 20, $"docs/{file} has only {claims} checked results.");
    }
}
