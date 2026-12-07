using KScript.Syntax.Markup;

namespace KScript.Projects;

/// <summary>One environment declared in the project's environments folder.</summary>
/// <param name="Name">The environment's name, as <c>--env</c> and <c>.env.&lt;name&gt;</c> spell it.</param>
/// <param name="Path">The file that declares it.</param>
/// <param name="IsDefault">True when it is written <c>environment local(default)</c>.</param>
/// <param name="Extends">The environment it builds on, or null.</param>
public sealed record DeclaredEnvironment(string Name, string Path, bool IsDefault, string Extends);

/// <summary>The environment a command runs in, and why it was picked, in words for <c>kscript env</c>.</summary>
/// <param name="Name">The environment, or null for none (today's behaviour: the host, no providers).</param>
/// <param name="Reason">Why: "from --env", "only .env.local is here", "marked default".</param>
/// <param name="Declared">The matching declaration, or null for a config-only environment (kscript.stage.json alone).</param>
public sealed record PickedEnvironment(string Name, string Reason, DeclaredEnvironment Declared);

/// <summary>A project's environments can't be told apart, or one is declared wrongly.</summary>
public sealed class RunEnvironmentException : Exception
{
    public RunEnvironmentException(string message) : base(message) { }
}

/// <summary>
/// Run environments (KScript.Run): <c>environment local(default) { fn build(setup: Setup) => ... }</c>, one per file in
/// the project's <c>environments</c> folder. This is the one place that says which environment a command runs in, so
/// <c>kscript</c>, <c>kscript run</c>, <c>kscript &lt;file&gt;</c>, <c>kscript env</c> and <c>kscript deploy</c> agree.
/// The first rule that answers wins:
/// <list type="number">
/// <item><c>--env</c>, which the command line also sets as <c>KSCRIPT_ENV</c>, or <c>KSCRIPT_ENV</c> itself;</item>
/// <item><c>KSCRIPT_ENV</c> in the project's <c>.env</c> file;</item>
/// <item>the one <c>.env.&lt;name&gt;</c> file beside kscript.json whose name is a declared environment;</item>
/// <item>with several, the one of them marked <c>default</c> (none marked is an error);</item>
/// <item>with none, the environment marked <c>default</c>;</item>
/// <item>otherwise no environment, as before environments existed.</item>
/// </list>
/// <c>test</c> is never picked from a file: only <c>kscript test</c> runs in it.
/// </summary>
public static class RunEnvironments
{
    /// <summary>The folder beside kscript.json that holds the environments.</summary>
    public const string Folder = "environments";

    /// <summary>The name that means "no environment": <c>--env none</c>.</summary>
    public const string None = "none";

    /// <summary>Set inside a container or service an environment started, so KScript there doesn't start it again.</summary>
    public const string InsideVariable = "KSCRIPT_ENVIRONMENT_INSIDE";

    /// <summary>The environment's own settings (providers' and <c>->config()</c>), as JSON, for the KScript it runs.</summary>
    public const string ConfigVariable = "KSCRIPT_ENVIRONMENT_CONFIG";

    /// <summary>The contract every provider extends: <c>type MySql extends Provider</c>.</summary>
    public const string ProviderContract = "Provider";

    /// <summary>
    /// The methods KScript.Run calls on a provider: provide (every provider), the ones a setup runs in (start,
    /// run_script, stop, status, logs) and the ones that deploy (deploy, rollback, upload, plan).
    /// </summary>
    public static readonly IReadOnlySet<string> ProviderMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "provide", "start", "run_script", "stop", "status", "logs", "deploy", "rollback", "upload", "plan",
    };

    /// <summary>True when this KScript was started by an environment, which has already done its work.</summary>
    public static bool Inside => System.Environment.GetEnvironmentVariable(InsideVariable) == "1";

    /// <summary>The environments the project declares, by name, read from their files (nothing runs).</summary>
    public static IReadOnlyList<DeclaredEnvironment> Declared(string projectRoot)
    {
        string folder = System.IO.Path.Combine(projectRoot, Folder);
        if (!Directory.Exists(folder)) return Array.Empty<DeclaredEnvironment>();
        var found = new List<DeclaredEnvironment>();
        foreach (string file in Directory.GetFiles(folder).Where(ScriptFiles.IsScript).OrderBy(f => f, StringComparer.Ordinal))
        {
            MarkupDocument doc = MarkupParser.Parse(new KScript.Syntax.Text.SourceText(File.ReadAllText(file)), DocumentKind.Script, file);
            foreach (MarkupElement e in doc.RootElements.SelectMany(r => r.Name == "kscript" ? r.ChildElements : new[] { r }).Where(x => x.Name == "environment"))
            {
                string name = e.GetAttributeValue("name")?.Trim();
                if (string.IsNullOrEmpty(name)) continue;
                bool isDefault = e.GetAttribute("default") is { } flag && (flag.Value == null || flag.ValueText.Trim() is "" or "true" or "yes");
                found.Add(new DeclaredEnvironment(name, file, isDefault, e.GetAttributeValue("extends")?.Trim()));
            }
        }
        return found;
    }

    /// <summary>
    /// Picks the environment for the project at <paramref name="projectRoot"/>. <paramref name="asked"/> is the name
    /// from <c>--env</c> or <c>KSCRIPT_ENV</c>, or null. Throws <see cref="RunEnvironmentException"/> when two
    /// environment files match and neither is marked default.
    /// </summary>
    public static PickedEnvironment Pick(string projectRoot, string asked)
    {
        IReadOnlyList<DeclaredEnvironment> declared = Declared(projectRoot);
        DeclaredEnvironment Find(string name) => declared.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(asked))
        {
            string name = asked.Trim();
            if (name == None) return new PickedEnvironment(null, "--env none", null);
            return new PickedEnvironment(name, "asked for with --env or KSCRIPT_ENV", Find(name));
        }
        if (declared.Count == 0) return new PickedEnvironment(null, "the project declares no environments", null);

        string dotenv = System.IO.Path.Combine(projectRoot, ".env");
        if (File.Exists(dotenv))
        {
            string fromFile = KScript.Runtime.DotEnv.Parse(File.ReadAllText(dotenv)).LastOrDefault(p => p.Key == "KSCRIPT_ENV").Value?.Trim();
            if (!string.IsNullOrEmpty(fromFile))
                return fromFile == None ? new PickedEnvironment(null, "KSCRIPT_ENV=none in .env", null) : new PickedEnvironment(fromFile, "KSCRIPT_ENV in .env", Find(fromFile));
        }

        List<DeclaredEnvironment> matching = declared.Where(d => d.Name != "test" && File.Exists(System.IO.Path.Combine(projectRoot, ".env." + d.Name))).ToList();
        if (matching.Count == 1) return new PickedEnvironment(matching[0].Name, $"only .env.{matching[0].Name} is here", matching[0]);
        if (matching.Count > 1)
        {
            List<DeclaredEnvironment> marked = matching.Where(d => d.IsDefault).ToList();
            if (marked.Count == 1) return new PickedEnvironment(marked[0].Name, $"marked default, of {Files(matching)}", marked[0]);
            throw new RunEnvironmentException(
                $"{Files(matching)} are all here, and {(marked.Count == 0 ? "no environment is" : "more than one is")} marked default. "
                + $"Run kscript --env {matching[0].Name}, set KSCRIPT_ENV, or write environment {matching[0].Name}(default) in {Relative(projectRoot, matching[0].Path)}.");
        }

        List<DeclaredEnvironment> defaults = declared.Where(d => d.IsDefault).ToList();
        if (defaults.Count > 1)
            throw new RunEnvironmentException($"{string.Join(" and ", defaults.Select(d => d.Name))} are both marked default. Keep default on one of them.");
        if (defaults.Count == 1) return new PickedEnvironment(defaults[0].Name, "marked default", defaults[0]);
        return new PickedEnvironment(null, "no .env.<name> file matches an environment and none is marked default", null);
    }

    /// <summary>The environment files that match, as a sentence: ".env.local and .env.stage".</summary>
    private static string Files(List<DeclaredEnvironment> matching)
    {
        List<string> names = matching.Select(d => ".env." + d.Name).ToList();
        return names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
    }

    private static string Relative(string root, string path) => System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');
}
