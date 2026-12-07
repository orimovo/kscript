namespace KScript.Projects;

/// <summary>
/// The folders that editors and kscript make in a project for this machine alone: FlowIDE's <c>.flowide</c>,
/// kscript's own <see cref="ProjectConfig.GeneratedFolder"/> (agent docs, caches) and VS Code's <c>.vscode</c>.
/// A new project lists them in its .gitignore, and so does a project the first time kscript makes its
/// <c>.kscript</c> folder, so they stay out of git and out of editors that hide ignored files.
/// </summary>
public static class ProjectIgnore
{
    /// <summary>The .gitignore lines, in the order they are added.</summary>
    public static readonly IReadOnlyList<string> Lines = new[] { ".flowide/", ProjectConfig.GeneratedFolder + "/", ".vscode/" };

    private const string Heading = "# Editor and kscript files, made on each machine";

    /// <summary>
    /// Adds the <see cref="Lines"/> that the .gitignore at <paramref name="root"/> doesn't have yet, making the file
    /// when there is none. Lines already there (as <c>.kscript</c>, <c>/.kscript/</c> or <c>.kscript/*</c>) are left
    /// alone, and so is the rest of the file. Returns whether the file changed; one that can't be written is left as it is.
    /// </summary>
    public static bool Ensure(string root)
    {
        string path = Path.Combine(root, ".gitignore");
        try
        {
            string text = File.Exists(path) ? File.ReadAllText(path) : "";
            var have = text.Split('\n').Select(Name).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
            var missing = Lines.Where(l => !have.Contains(Name(l))).ToList();
            if (missing.Count == 0) return false;
            string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var sb = new System.Text.StringBuilder(text);
            if (text.Length > 0 && !text.EndsWith('\n')) sb.Append(nl);
            if (text.Trim().Length > 0) sb.Append(nl);
            sb.Append(Heading).Append(nl);
            foreach (string line in missing) sb.Append(line).Append(nl);
            Directory.CreateDirectory(root);
            File.WriteAllText(path, sb.ToString());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Call before making a file in the project's <see cref="ProjectConfig.GeneratedFolder"/>: the first time it is
    /// made, the project's .gitignore gets the <see cref="Lines"/>. After that the .gitignore is the user's own, so a
    /// line they take out stays out. Only a folder with a kscript.json counts. Returns whether the .gitignore changed.
    /// </summary>
    public static bool BeforeGeneratedFolder(string root)
    {
        if (string.IsNullOrEmpty(root) || Directory.Exists(Path.Combine(root, ProjectConfig.GeneratedFolder))) return false;
        return File.Exists(Path.Combine(root, ProjectConfig.FileName)) && Ensure(root);
    }

    /// <summary>
    /// Whether the .gitignore at <paramref name="root"/> leaves out the top-level folder <paramref name="folder"/>
    /// (such as <c>.kscript</c>), so what kscript writes there is this machine's and not the project's.
    /// </summary>
    public static bool Lists(string root, string folder)
    {
        try
        {
            string path = Path.Combine(root, ".gitignore");
            return File.Exists(path) && File.ReadAllLines(path).Any(l => Name(l) == folder.Trim('/'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A .gitignore line as the folder name it ignores ("/.kscript/*" is ".kscript"), or "" for others.</summary>
    private static string Name(string line)
    {
        string s = line.Trim();
        if (s.Length == 0 || s[0] == '#' || s[0] == '!') return "";
        if (s.EndsWith("/**", StringComparison.Ordinal)) s = s[..^3];
        else if (s.EndsWith("/*", StringComparison.Ordinal)) s = s[..^2];
        return s.Trim('/');
    }
}
