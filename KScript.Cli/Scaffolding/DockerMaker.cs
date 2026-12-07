using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;

using KScript.Cli;
using KScript.Projects;

namespace KScript.Scaffolding;

/// <summary>
/// <c>kscript make docker</c> and <c>kscript make project --docker</c>: an environment that runs the project in Docker
/// (environments/docker.kscript, run with <c>kscript run --env docker</c>), beside the database its kscript.json connects
/// to, with the providers it names installed from orimovo/kscript-libs by <c>kscript lib add</c>. Docker writes its own
/// Dockerfile and compose.yaml from the environment, so there are none to keep in the project.
/// </summary>
internal static class DockerMaker
{
    internal const string Help = "kscript make docker [--dir <project>] [--dry-run] [--force]";
    internal const string Description = "Add environments/docker.kscript, which runs the project in Docker beside its database, and install the providers it uses.";
    internal const string File = "environments/docker.kscript";
    internal const string Run = "kscript run --env docker";

    /// <summary>Where the official providers are published.</summary>
    internal const string ProvidersRepository = "orimovo/kscript-libs";

    /// <summary>Tests answer for GitHub here; null asks GitHub itself.</summary>
    internal static Func<HttpMessageHandler> Handler { get; set; }

    /// <summary>The environment's text and the providers it uses (docker, then postgres or mysql).</summary>
    internal static (string Text, IReadOnlyList<string> Providers) Render(string title, string projectJson, int port)
    {
        var providers = new List<string> { "docker" };
        string database = null;
        string provide = null;
        if (MainConnection(projectJson) is { } main && main.Driver is "postgres" or "mysql")
        {
            string type = main.Driver == "postgres" ? "Postgres" : "MySql";
            database = main.Driver == "postgres" ? "PostgreSQL" : "MySQL";
            providers.Add(main.Driver);
            var options = new List<string>();
            if (main.Database != null) options.Add($"database: '{main.Database}'");
            if (main.User != null && main.User != "app") options.Add($"user: '{main.User}'");
            if (main.Password != null && main.Password != "secret") options.Add($"password: '{main.Password}'");
            provide = options.Count == 0 ? type : $"{type}({string.Join(", ", options)})";
        }

        var text = new StringBuilder();
        text.Append("import KScript.Run\n\n");
        text.Append($"/// {title} in Docker{(database != null ? ", beside " + database : string.Empty)}.\n");
        text.Append($"/// Run it with {Run}.\n");
        text.Append("/// The project folder is mounted, so a saved change shows at once.\n");
        text.Append("environment docker {\n");
        text.Append("  fn build(setup: Setup) => $setup\n");
        text.Append($"    ->run(in: Docker(mount), as: site, port: {port.ToString(CultureInfo.InvariantCulture)}, reload)\n");
        if (provide != null) text.Append($"    ->provide([{provide}])\n");
        text.Append("}\n");
        return (text.ToString(), providers);
    }

    private sealed record Connection(string Driver, string Database, string User, string Password);

    /// <summary>config.database.connections.main from a kscript.json's text, or null.</summary>
    private static Connection MainConnection(string projectJson)
    {
        if (string.IsNullOrEmpty(projectJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(projectJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            JsonElement e = doc.RootElement;
            foreach (string key in new[] { "config", "database", "connections", "main" })
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out e)) return null;
            string Text(string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return new Connection(Text("driver"), Text("database"), Text("username"), Text("password"));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The environment for the project in <paramref name="folder"/>; throws when it is there already and not <paramref name="force"/>.</summary>
    internal static (string Root, string Text, IReadOnlyList<string> Providers) Make(string folder, bool force, bool dryRun)
    {
        ProjectConfig project = ProjectConfig.FindAndLoad(folder);
        string root = project?.Directory ?? Path.GetFullPath(folder);
        string config = Path.Combine(root, ProjectConfig.FileName);
        string title = StubNames.Title(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)));
        var (text, providers) = Render(title, System.IO.File.Exists(config) ? System.IO.File.ReadAllText(config) : null, project?.Serve.Port ?? 8080);
        string path = Path.Combine(root, File);
        if (System.IO.File.Exists(path) && !force)
            throw new StubException($"Cannot create {File}: the file already exists. Move it first, or use --force to replace it.");
        if (!dryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, text);
        }
        return (root, text, providers);
    }

    /// <summary>
    /// Runs kscript lib add for each provider in the project, and returns the ones that couldn't be installed (no
    /// network, GitHub unreachable), each with the command that installs it.
    /// </summary>
    internal static List<string> Install(string root, IEnumerable<string> providers)
    {
        var missing = new List<string>();
        foreach (string provider in providers)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            string[] args = { "add", ProvidersRepository + "@" + provider };
            int code = Handler is { } handler
                ? LibCommand.Run(args, output, error, root, handler())
                : LibCommand.Run(args, output, error, root, new HttpClientHandler { AllowAutoRedirect = false });
            if (code != ExitCodes.Ok) missing.Add($"kscript lib add {provider}");
        }
        return missing;
    }
}
