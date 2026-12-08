namespace KScript.Tests.Conventions;

/// <summary>
/// library-sources.json is the one place that says which repositories hold KScript's libraries and providers. These
/// tests keep it that way: the CLI ships the file as it is, and no other file in the repository names a source
/// repository, so moving a library means changing one line.
/// </summary>
public sealed class LibrarySourcesTests
{
    private static readonly string Root = CliConventionTests.RepoRoot();

    [Fact]
    public void TheBuiltInListIsTheFileAtTheRepositoryRoot()
    {
        string file = File.ReadAllText(Path.Combine(Root, LibrarySources.FileName));
        Assert.Equal(LibrarySources.Parse(file), LibrarySources.Repositories);
        Assert.Equal(GitHubProject.Repository, LibrarySources.Repositories[0]);
        Assert.Equal(GitHubProject.RawUrl + "/" + LibrarySources.FileName, LibrarySources.LiveUrl);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{ \"repositories\": \"orimovo/kscript\" }")]
    [InlineData("{ \"repositories\": [] }")]
    [InlineData("{ \"repositories\": [\"orimovo\"] }")]
    [InlineData("{ \"repositories\": [\"orimovo/kscript/libraries\"] }")]
    [InlineData("{ \"repositories\": [\"https://github.com/orimovo/kscript\"] }")]
    [InlineData("{ \"repositories\": [\"orimovo/..\"] }")]
    [InlineData("{ \"repositories\": [42] }")]
    [InlineData("{ unfinished")]
    public void AListThatIsNotOwnerRepoNamesIsRejected(string json) =>
        Assert.Throws<InvalidDataException>(() => LibrarySources.Parse(json));

    [Fact]
    public void RepeatedRepositoriesAreSearchedOnce() =>
        Assert.Equal(new[] { "acme/libs", "orimovo/kscript" },
            LibrarySources.Parse("{ \"repositories\": [\"acme/libs\", \"orimovo/kscript\", \"ACME/libs\"] }"));

    [Fact]
    public void NoOtherFileNamesALibrarySourceRepository()
    {
        // KScript's own repository is named everywhere for other reasons; every other source belongs to the list alone.
        var sources = LibrarySources.Repositories.Where(r => !r.Equals(GitHubProject.Repository, StringComparison.OrdinalIgnoreCase)).ToArray();
        string[] skippedFolders = { ".git", "bin", "obj", "node_modules", ".kscript" };
        string[] textFiles = { ".cs", ".md", ".json", ".kscript", ".xml", ".html", ".yml", ".yaml", ".sh", ".ps1", ".js", ".ts", ".txt", ".csproj", ".props" };
        var offenders = new List<string>();
        var pending = new Stack<string>(new[] { Root });
        while (pending.Count > 0)
        {
            string folder = pending.Pop();
            foreach (string child in Directory.EnumerateDirectories(folder))
                if (!skippedFolders.Contains(Path.GetFileName(child))) pending.Push(child);
            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
                if (relative == LibrarySources.FileName || !textFiles.Contains(Path.GetExtension(file))) continue;
                // What kscript lib add records about a library it installed (its .kscript-lib.json, and the "source" of
                // each entry in a project's kscript.json) says where that copy came from: a record, not a name to keep.
                if (Path.GetFileName(file) == ".kscript-lib.json") continue;
                // Past release notes quote the pull request titles of their day, as published: a record too.
                if (relative.StartsWith(".github/release-notes/", StringComparison.Ordinal)) continue;
                string text = File.ReadAllText(file);
                if (Path.GetFileName(file) == "kscript.json")
                    text = System.Text.RegularExpressions.Regex.Replace(text, "\"source\"\\s*:\\s*\"[^\"]*\"", "");
                foreach (string source in sources)
                    if (text.Contains(source, StringComparison.OrdinalIgnoreCase)) offenders.Add($"{relative} names {source}");
            }
        }
        Assert.True(offenders.Count == 0, "Name the library and let " + LibrarySources.FileName
            + " say where it lives (kscript lib add <name>, or a link to the list):\n" + string.Join("\n", offenders));
    }
}
