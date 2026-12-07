using System.Text.RegularExpressions;

using KScript.Docs;
using KScript.Docs.Mcp;
using KScript.Language.Agents;

using Xunit;

namespace KScript.Tests;

/// <summary>
/// The KScript docs where a coding agent looks for them: Markdown files in .kscript/agents/docs, written with the
/// agent docs, and <c>kscript docs ... --print</c>.
/// </summary>
public sealed class KScriptDocsFolderTests : IDisposable
{
    private static readonly Lazy<DocsMarkdown> Docs = new Lazy<DocsMarkdown>(() => new DocsMarkdown(DocsSite.Build()));

    private static readonly Lazy<IReadOnlyDictionary<string, string>> KScriptFiles = new Lazy<IReadOnlyDictionary<string, string>>(() => KScriptDocsFolder.Files(Docs.Value, "kscript"));

    private readonly string dir = Path.Combine(Path.GetTempPath(), "kscript-docs-folder-" + Guid.NewGuid().ToString("N"));

    public KScriptDocsFolderTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Fact]
    public void Every_guide_and_reference_page_is_a_markdown_file_listed_in_the_readme()
    {
        IReadOnlyDictionary<string, string> files = KScriptFiles.Value;
        string readme = files["README.md"];
        Assert.StartsWith($"# KScript docs (kscript {Docs.Value.Site.Version})", readme);
        foreach (DocsSite.Guide guide in DocsSite.Guides)
        {
            Assert.True(files.ContainsKey($"guide/{guide.Slug}.md"), guide.Slug);
            Assert.Contains($"](guide/{guide.Slug}.md)", readme);
        }
        Assert.Contains("reference/io.md", files.Keys);
        Assert.Contains("reference/methods/string.md", files.Keys);
        Assert.Contains("cli.md", files.Keys);
        // A guide is one file with its topics in it, not a file per topic as well.
        Assert.DoesNotContain(files.Keys, f => f.StartsWith("guide/http/", StringComparison.Ordinal));
        Assert.DoesNotContain(files.Keys, f => f is "playground.md" or "404.md" or ".md");
        Assert.Contains("# Routes, controllers and middleware", files["guide/http.md"]);
    }

    [Fact]
    public void Links_between_pages_point_at_the_files()
    {
        IReadOnlyDictionary<string, string> files = KScriptFiles.Value;
        var broken = new List<string>();
        foreach ((string file, string text) in files)
        {
            Assert.DoesNotContain("](" + DocsMarkdown.UriPrefix, text);
            string folder = Path.GetDirectoryName(file)!.Replace('\\', '/');
            foreach (Match m in Regex.Matches(text, @"\]\(([^)#\s]+\.md)(#[^)\s]*)?\)"))
            {
                string target = m.Groups[1].Value;
                if (target.Contains("://", StringComparison.Ordinal)) continue;
                string resolved = Path.GetRelativePath(".", Path.Combine(folder.Length == 0 ? "." : folder, target)).Replace('\\', '/');
                if (!files.ContainsKey(resolved)) broken.Add($"{file}: {target}");
            }
        }
        Assert.Empty(broken);
        // A guide's own links (http.md, and sets.md to methods/set.md) and the reference's site paths both reach their files.
        Assert.Contains("](components.md", files["guide/http.md"]);
        Assert.Matches(@"\]\(\.\./reference/methods/set\.md", files["guide/sets.md"]);
        // Files of the repository that aren't docs still go to GitHub.
        Assert.Contains("](" + DocsSite.Repository + "/blob/master/", files["guide/testing.md"]);
    }

    [Fact]
    public void Examples_are_in_the_projects_syntax()
    {
        IReadOnlyDictionary<string, string> xml = KScriptDocsFolder.Files(Docs.Value, "xml");
        Assert.Contains("```xml", xml["guide/getting-started.md"]);
        Assert.Contains("```kscript", KScriptFiles.Value["guide/getting-started.md"]);
    }

    [Fact]
    public void The_folder_is_written_once_per_kscript_and_syntax_and_ignored_by_git()
    {
        Assert.Equal(new[] { KScriptDocsFolder.Folder + "/" }, KScriptDocsFolder.Write(dir, "kscript"));
        string folder = Path.Combine(dir, ".kscript", "agents", "docs");
        Assert.Equal("*", File.ReadAllLines(Path.Combine(folder, ".gitignore")).Last());
        Assert.True(File.Exists(Path.Combine(folder, "guide", "language.md")));
        Assert.Equal(KScriptDocsFolder.Stamp("kscript"), File.ReadAllText(Path.Combine(folder, KScriptDocsFolder.StampFile)));

        // The same kscript and syntax: nothing to do.
        Assert.Empty(KScriptDocsFolder.Write(dir, "kscript"));

        // Another syntax (or another kscript) writes the folder again, and drops what that kscript no longer has.
        File.WriteAllText(Path.Combine(folder, "guide", "gone.md"), "old");
        Assert.Single(KScriptDocsFolder.Write(dir, "xml"));
        Assert.False(File.Exists(Path.Combine(folder, "guide", "gone.md")));
        Assert.Contains("```xml", File.ReadAllText(Path.Combine(folder, "guide", "getting-started.md")));
    }

    [Fact]
    public void A_folder_that_cant_be_written_leaves_the_agent_docs_alone()
    {
        // A file where the folder should be.
        Directory.CreateDirectory(Path.Combine(dir, ".kscript", "agents"));
        File.WriteAllText(Path.Combine(dir, ".kscript", "agents", "docs"), "in the way");
        Assert.Empty(KScriptDocsFolder.Write(dir, "kscript"));
    }

    [Fact]
    public void Kscript_agents_writes_them_in_a_project()
    {
        File.WriteAllText(Path.Combine(dir, "kscript.json"), "{ \"name\": \"demo\" }");
        File.WriteAllText(Path.Combine(dir, "main.kscript"), "echo 'hi'\n");
        var before = AgentDocs.KScriptDocs;
        AgentDocs.KScriptDocs = KScriptDocsFolder.Write;
        try
        {
            IReadOnlyList<string> written = AgentDocs.Write(dir);
            Assert.Contains(KScriptDocsFolder.Folder + "/", written);
            Assert.True(File.Exists(Path.Combine(dir, ".kscript", "agents", "docs", "README.md")));
            Assert.Contains("(.kscript/agents/docs/README.md)", File.ReadAllText(Path.Combine(dir, "AGENTS.md")));
        }
        finally
        {
            AgentDocs.KScriptDocs = before;
        }
    }

    private static (int Code, string Output, string Error) RunDocs(bool piped, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = DocsCommand.Run(args, output, error, open: _ => throw new InvalidOperationException("No browser for --print."), piped: piped);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public void Print_shows_a_page_a_name_or_the_best_matches()
    {
        var page = RunDocs(false, "http", "--print");
        Assert.Equal(0, page.Code);
        Assert.StartsWith("# Routes, controllers and middleware", page.Output);
        Assert.DoesNotContain(DocsMarkdown.UriPrefix, page.Output);

        var method = RunDocs(false, "list->map", "--print");
        Assert.Equal(0, method.Code);
        Assert.Contains("->map(", method.Output);

        var command = RunDocs(false, "@read_json", "--print");
        Assert.Equal(0, command.Code);
        Assert.Contains("read_json", command.Output);

        var search = RunDocs(false, "read", "a", "json", "file", "--print");
        Assert.Equal(0, search.Code);
        Assert.StartsWith("No page or name is called 'read a json file'.", search.Output);
        Assert.Contains("kscript docs @read_json --print", search.Output);
        // A name with > in it is quoted, so it can be pasted into a shell.
        Assert.Contains("kscript docs 'file->read_json' --print", search.Output);

        var nothing = RunDocs(false, "zzzqqqxx", "--print");
        Assert.Equal(1, nothing.Code);
        Assert.Contains("Nothing in the KScript docs matches 'zzzqqqxx'", nothing.Error);

        var contents = RunDocs(false, "--print");
        Assert.Equal(0, contents.Code);
        Assert.Contains("- Routes, controllers and middleware: KScript.Http: /guide/http\n", contents.Output);
        Assert.DoesNotContain("/playground", contents.Output);
    }

    [Fact]
    public void Print_is_on_when_the_output_goes_to_another_program()
    {
        // A coding agent's shell: printing, not a server that runs until Ctrl+C.
        var piped = RunDocs(true, "http");
        Assert.Equal(0, piped.Code);
        Assert.StartsWith("# Routes, controllers and middleware", piped.Output);

        var serve = RunDocs(false, "http", "--print", "--port", "4999");
        Assert.Equal(2, serve.Code);
        Assert.Contains("--print prints the docs here", serve.Error);
    }
}
