using System.Text.RegularExpressions;
using KScript.Scaffolding;

namespace KScript.Tests;

/// <summary>
/// Everything kscript make writes passes kscript fmt --check, in the ordinary test run of every pull request. The
/// templates CI job checks the same projects but only runs when template files change, so a kit or stub edited
/// elsewhere (environments/docker.kscript from DockerMaker, say) could merge unformatted. Single-file generators are
/// covered by MakeGeneratorTests.EveryBuiltInTypeIsInTheDirectoryWithAnExampleThatWorks.
/// </summary>
public sealed class GeneratedCodeFormattingTests : IDisposable
{
    private readonly string userTemplates = Path.Combine(Path.GetTempPath(), "kscript-user-templates-" + Guid.NewGuid().ToString("N"));
    private readonly string previousUserTemplates = Environment.GetEnvironmentVariable("KSCRIPT_TEMPLATES");
    private readonly TempSite parent = new TempSite();

    public GeneratedCodeFormattingTests() => Environment.SetEnvironmentVariable("KSCRIPT_TEMPLATES", userTemplates);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("KSCRIPT_TEMPLATES", previousUserTemplates);
        parent.Dispose();
        try { if (Directory.Exists(userTemplates)) Directory.Delete(userTemplates, recursive: true); } catch (IOException) { }
    }

    /// <summary>The template and option mixes CI makes, read from check-templates.sh so the two lists can't drift.</summary>
    public static TheoryData<string, string> TemplateCases()
    {
        string script = File.ReadAllText(Path.Combine(Conventions.CliConventionTests.RepoRoot(), ".github", "scripts", "check-templates.sh"));
        var cases = new TheoryData<string, string>();
        foreach (Match match in Regex.Matches(script, @"^\s*""([a-z]+)\|([^""]*)""\s*$", RegexOptions.Multiline))
            cases.Add(match.Groups[1].Value, match.Groups[2].Value);
        return cases;
    }

    [Fact]
    public void EveryBuiltInTemplateHasACase()
    {
        var covered = TemplateCases().Select(row => (string)row[0]).ToHashSet();
        Assert.All(ProjectTemplate.BuiltInNames(), name => Assert.Contains(name, covered));
    }

    [Theory]
    [MemberData(nameof(TemplateCases))]
    public void ANewProjectIsFormatted(string template, string options)
    {
        string name = template + "-" + Math.Abs((template + options).GetHashCode() % 10000);
        string dir = Make(parent.Root, new[] { "project", name }.Concat(options.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray());
        AssertFormatted(Path.Combine(dir, name), $"make project {template} {options}");
    }

    [Theory]
    [InlineData("docker")]
    [InlineData("deploy")]
    [InlineData("auth")]
    public void AKitAddedToAProjectIsFormatted(string kit)
    {
        Make(parent.Root, "project", "app", "--template", "api", "--db", "postgres", "--no-auth");
        string app = Path.Combine(parent.Root, "app");
        Make(app, kit);
        AssertFormatted(app, "make " + kit);
    }

    private static string Make(string dir, params string[] args)
    {
        var o = new StringWriter { NewLine = "\n" };
        var e = new StringWriter { NewLine = "\n" };
        int code = MakeCommand.Run(args.Concat(new[] { "--dir", dir, "--no-interaction" }).ToArray(), o, e);
        Assert.True(code == 0, $"kscript make {string.Join(' ', args)}: {e}{o}");
        return dir;
    }

    private static void AssertFormatted(string dir, string what)
    {
        var fmt = new StringWriter { NewLine = "\n" };
        int code = KScript.LanguageServer.FormatCommand.Run(new[] { "--check", dir }, fmt);
        Assert.True(code == 0, $"kscript {what} wrote files kscript fmt would change. Format the stub, or write it through ScriptFormat.Tidy:\n{fmt}");
    }
}
