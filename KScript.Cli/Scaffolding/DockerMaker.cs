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
/// to, with the providers it names installed by name with <c>kscript provider add</c> (from the kscript namespace library-sources.json names). Docker writes its own
/// Dockerfile and compose.yaml from the environment, so there are none to keep in the project.
/// </summary>
internal static class DockerMaker
{
    internal const string Help = "kscript make docker [--dir <project>] [--dry-run] [--force]";
    internal const string Description = "Add environments/docker.kscript, which runs the project in Docker beside its database, and install the providers it uses.";
    internal const string File = "environments/docker.kscript";
    internal const string Run = "kscript run --env docker";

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

        // A bucket on a server of the project's own (MinIO or RustFS on this machine): RustFS runs beside it.
        string storage = null;
        if (Storage(projectJson) is { SelfHosted: true } bucket)
        {
            providers.Add("rustfs");
            storage = bucket.Bucket is null or "uploads" ? "RustFS" : $"RustFS(bucket: '{bucket.Bucket}')";
            provide = provide == null ? storage : provide + ", " + storage;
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

    internal sealed record Connection(string Driver, string Database, string User, string Password);

    /// <summary>
    /// config.storage.s3 from a kscript.json: the bucket, and whether the server is one the project runs itself (an
    /// endpoint on this machine, or named rustfs or minio), which the rustfs provider stands in for. False for AWS S3
    /// (no endpoint) and other hosted services. HasKey and HasSecret say whether the config holds them itself.
    /// </summary>
    internal sealed record BucketSettings(string Bucket, bool SelfHosted, bool HasKey, bool HasSecret);

    /// <summary>The project's bucket settings (config.storage.s3) from a kscript.json's text, or null.</summary>
    internal static BucketSettings Storage(string projectJson)
    {
        if (string.IsNullOrEmpty(projectJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(projectJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            JsonElement e = doc.RootElement;
            foreach (string key in new[] { "config", "storage", "s3" })
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out e)) return null;
            if (e.ValueKind != JsonValueKind.Object) return null;
            string Text(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string endpoint = Text("endpoint");
            string host = endpoint != null && Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri) ? uri.Host : null;
            bool self = host is "localhost" or "127.0.0.1" or "::1" or "[::1]" or "rustfs" or "minio";
            return new BucketSettings(Text("bucket"), self, Text("key") != null, Text("secret") != null);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>config.database.connections.main from a kscript.json's text, or null.</summary>
    internal static Connection MainConnection(string projectJson)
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
    /// Runs kscript provider add for each provider in the project, and returns the ones that couldn't be installed (no
    /// network, GitHub unreachable), each with the command that installs it.
    /// </summary>
    internal static List<string> Install(string root, IEnumerable<string> providers)
    {
        var missing = new List<string>();
        foreach (string provider in providers)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            string[] args = { "add", provider }; // kscript/<name>: library-sources.json says where that namespace lives
            int code = Handler is { } handler
                ? LibCommand.RunProviders(args, output, error, root, handler())
                : LibCommand.RunProviders(args, output, error, root, new HttpClientHandler { AllowAutoRedirect = false });
            if (code != ExitCodes.Ok) missing.Add($"kscript provider add {provider}");
        }
        return missing;
    }
}
