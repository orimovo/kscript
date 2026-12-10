using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

using KScript.Projects;

namespace KScript.Scaffolding;

/// <summary>
/// <c>kscript make deploy</c> and <c>kscript make project --deploy</c>: environments/production.kscript, which
/// <c>kscript deploy</c> puts on a server that has Docker, through the Server deploy provider, beside the database its
/// kscript.json connects to, backed up before each deploy and every day. The providers it names (docker, server, and
/// postgres or mysql with backups) are installed with
/// <c>kscript provider add</c>, as the Docker kit's are, so there is no Dockerfile, compose file or deploy script to keep.
/// </summary>
internal static class DeployMaker
{
    internal const string Help = "kscript make deploy [--dir <project>] [--dry-run] [--force]";
    internal const string Description = "Add environments/production.kscript, which kscript deploy puts on a server that has Docker, beside its database, and install the providers it uses.";
    internal const string File = "environments/production.kscript";
    internal const string Run = "kscript deploy --plan";

    /// <summary>The variables the environment reads with @env(), which must be set where kscript deploy runs.</summary>
    internal static readonly string[] Variables = { "DEPLOY_IMAGE", "DEPLOY_HOST", "DEPLOY_SSH_KEY", "DEPLOY_KNOWN_HOSTS", "REGISTRY_USER", "REGISTRY_TOKEN" };

    /// <summary>The environment's text and the providers it uses (docker and server, then postgres or mysql and backups).</summary>
    internal static (string Text, IReadOnlyList<string> Providers) Render(string title, string slug, string projectJson, int port)
    {
        var providers = new List<string> { "docker", "server" };
        string database = null;
        string provide = null;
        var variables = new List<string>(Variables);
        if (DockerMaker.MainConnection(projectJson) is { } main && main.Driver is "postgres" or "mysql")
        {
            string type = main.Driver == "postgres" ? "Postgres" : "MySql";
            database = main.Driver == "postgres" ? "PostgreSQL" : "MySQL";
            providers.Add(main.Driver);
            var options = new List<string>();
            if (main.Database != null) options.Add($"database: '{main.Database}'");
            if (main.User != null && main.User != "app") options.Add($"user: '{main.User}'");
            options.Add("password: @env('DATABASE_PASSWORD')");
            variables.Add("DATABASE_PASSWORD");
            // Backed up before each deploy and every day, keeping the newest seven, in the deploy folder's backups/.
            providers.Add("backups");
            provide = $"{type}({string.Join(", ", options)}), Backups";
        }

        string Env(string name) => $"@env('{name}')";
        var text = new StringBuilder();
        text.Append("import KScript.Run\n\n");
        text.Append($"/// {title}, live on a server that has Docker{(database != null ? ", beside " + database : string.Empty)}.\n");
        text.Append("/// kscript deploy builds the image, pushes it, starts it on the server and\n");
        text.Append("/// waits for its health check; kscript deploy --rollback puts back the one\n");
        text.Append("/// before. The values come from environment variables (in CI, the\n");
        text.Append("/// workflow's secrets), so nothing secret is kept in the project.\n");
        if (database != null) text.Append($"/// {database} is backed up before each deploy and every day, and the newest\n/// seven backups are kept in the deploy folder's backups/.\n");
        text.Append("environment production {\n");
        text.Append("  fn build(setup: Setup) => $setup\n");
        text.Append("    ->run(\n");
        text.Append($"      in: Docker(image: {Env("DEPLOY_IMAGE")}, read_only, memory: '256m'),\n");
        text.Append("      as: site,\n");
        text.Append($"      name: '{slug}-web',\n");
        text.Append($"      port: {port.ToString(CultureInfo.InvariantCulture)},\n");
        text.Append("      restart: unless_stopped,\n");
        text.Append("    )\n");
        if (provide != null) text.Append($"    ->provide([{provide}])\n");
        text.Append($"    ->env(require: [{string.Join(", ", variables.ConvertAll(v => $"'{v}'"))}])\n");
        text.Append("    ->check(path: '/_health')\n");
        text.Append("    ->deploy(to: Server(\n");
        text.Append($"      host: {Env("DEPLOY_HOST")},\n");
        text.Append($"      key: {Env("DEPLOY_SSH_KEY")},\n");
        text.Append($"      known_hosts: {Env("DEPLOY_KNOWN_HOSTS")},\n");
        text.Append($"      folder: '/opt/{slug}',\n");
        text.Append($"      registry: {{ user: {Env("REGISTRY_USER")}, token: {Env("REGISTRY_TOKEN")} }},\n");
        text.Append("      // Made once on the server, at random: signs sessions and live blocks.\n");
        text.Append("      secrets: ['KSCRIPT_SECRET'],\n");
        text.Append("    ))\n");
        text.Append("}\n");
        // The formatter wraps the long calls (a database's options, the variable list) as kscript fmt would.
        return (ScriptFormat.Tidy(File, text.ToString()), providers);
    }

    /// <summary>The environment for the project in <paramref name="folder"/>; throws when it is there already and not <paramref name="force"/>.</summary>
    internal static (string Root, string Text, IReadOnlyList<string> Providers) Make(string folder, bool force, bool dryRun)
    {
        ProjectConfig project = ProjectConfig.FindAndLoad(folder);
        string root = project?.Directory ?? Path.GetFullPath(folder);
        string config = Path.Combine(root, ProjectConfig.FileName);
        string name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
        var (text, providers) = Render(StubNames.Title(name), StubNames.Kebab(name), System.IO.File.Exists(config) ? System.IO.File.ReadAllText(config) : null, project?.Serve.Port ?? 8080);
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
}
