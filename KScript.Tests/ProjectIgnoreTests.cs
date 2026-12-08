using KScript.Language.Agents;
using KScript.Projects;
using KScript.Scaffolding;

using Xunit;

namespace KScript.Tests;

/// <summary>
/// The editor and kscript folders (.flowide, .kscript, .vscode) go in a project's .gitignore: in a new project, and
/// in an existing one the first time kscript makes .kscript.
/// </summary>
public sealed class ProjectIgnoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "kscript-ignore-" + Guid.NewGuid().ToString("N"));

    public ProjectIgnoreTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private string Ignore => File.ReadAllText(Path.Combine(dir, ".gitignore"));

    [Fact]
    public void A_project_without_a_gitignore_gets_one()
    {
        Assert.True(ProjectIgnore.Ensure(dir));
        Assert.Equal("# Editor and kscript files, made on each machine\n.flowide/\n.kscript/\n.vscode/\n", Ignore);
        Assert.False(ProjectIgnore.Ensure(dir), "a second run changes nothing");
    }

    [Fact]
    public void Only_missing_lines_are_added_and_the_rest_is_kept()
    {
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "dist/\r\n/.vscode/*\r\n!.vscode/extensions.json");
        Assert.True(ProjectIgnore.Ensure(dir));
        Assert.Equal("dist/\r\n/.vscode/*\r\n!.vscode/extensions.json\r\n\r\n# Editor and kscript files, made on each machine\r\n.flowide/\r\n.kscript/\r\n", Ignore);
        Assert.True(ProjectIgnore.Lists(dir, ".kscript"));
        Assert.True(ProjectIgnore.Lists(dir, ".vscode"));
    }

    [Fact]
    public void The_first_kscript_folder_adds_the_lines_once()
    {
        Assert.False(ProjectIgnore.BeforeGeneratedFolder(dir), "a folder without kscript.json is not a project");
        File.WriteAllText(Path.Combine(dir, ProjectConfig.FileName), "{}");
        Assert.True(ProjectIgnore.BeforeGeneratedFolder(dir));
        Directory.CreateDirectory(Path.Combine(dir, ProjectConfig.GeneratedFolder));
        File.WriteAllText(Path.Combine(dir, ".gitignore"), "dist/\n");
        Assert.False(ProjectIgnore.BeforeGeneratedFolder(dir), "once .kscript exists, lines taken out stay out");
        Assert.Equal("dist/\n", Ignore);
    }

    [Fact]
    public void Agent_docs_add_the_lines_and_check_skips_the_local_folder()
    {
        File.WriteAllText(Path.Combine(dir, ProjectConfig.FileName), "{}");
        File.WriteAllText(Path.Combine(dir, "main.kscript"), "fn hello() { return 1 }\n");
        IReadOnlyList<string> changed = AgentDocs.Write(dir);
        Assert.Contains(".gitignore", changed);
        Assert.Contains(".kscript/", Ignore);

        // A fresh clone has AGENTS.md but no .kscript: --check is happy, and the editor still keeps the docs up to date.
        Directory.Delete(Path.Combine(dir, ProjectConfig.GeneratedFolder), recursive: true);
        Assert.Empty(AgentDocs.Write(dir, check: true));
        Assert.True(AgentDocs.IsEnabled(dir));
    }

    [Fact]
    public void A_new_bare_project_ignores_the_folders()
    {
        ProjectResult result = ProjectScaffolder.Create(dir, "app", new Dictionary<string, string> { ["bare"] = "true" });
        Assert.Contains(".gitignore", result.Files);
        string text = File.ReadAllText(Path.Combine(result.Directory, ".gitignore"));
        foreach (string line in ProjectIgnore.Lines) Assert.Contains(line + "\n", text);
    }

    [Fact]
    public void A_new_web_project_keeps_its_own_lines()
    {
        ProjectResult result = ProjectScaffolder.Create(dir, "site");
        string text = File.ReadAllText(Path.Combine(result.Directory, ".gitignore"));
        Assert.StartsWith("# Programs built by kscript compile\ndist/\n", text);
        Assert.EndsWith(".flowide/\n.kscript/\n.vscode/\n", text);
    }
}
