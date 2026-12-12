using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

using KScript.Projects;

namespace KScript.Scaffolding;

/// <summary>
/// <c>kscript make deploy</c> and <c>kscript make project --deploy</c>: environments/production.kscript, which
/// <c>kscript deploy</c> puts where <c>--to</c> says (a server that has Docker, behind Caddy for HTTPS, Fly.io, a Kubernetes
/// cluster or a Linux machine as a systemd service), beside the database its kscript.json connects to. The providers it names (docker, the deploy provider, caddy on a server, and postgres or mysql, backed up with backups on a server) are
/// installed with
/// <c>kscript provider add</c>, as the Docker kit's are, so there is no Dockerfile, compose file or deploy script to keep.
/// </summary>
internal static class DeployMaker
{
    internal const string Help = "kscript make deploy [--to server|fly|kubernetes|systemd] [--redis|--valkey] [--dir <project>] [--dry-run] [--force]";
    internal const string Description = "Add environments/production.kscript, which kscript deploy puts where --to says (server, the default: a server that has Docker, behind Caddy for HTTPS; fly: Fly.io; kubernetes: a cluster; systemd: a Linux machine without Docker), and install the providers it uses. --redis or --valkey adds a Redis or Valkey server beside it, for the cache, the queue and the sessions.";
    internal const string File = "environments/production.kscript";
    internal const string Run = "kscript deploy --plan";

    /// <summary>Where <c>--to</c> can deploy: the deploy provider of each.</summary>
    internal static readonly string[] Targets = { "server", "fly", "kubernetes", "systemd" };

    /// <summary>The key-value servers <c>--redis</c> and <c>--valkey</c> put beside the project: the provider and its type.</summary>
    internal static readonly string[] KeyValueServers = { "redis", "valkey" };

    /// <summary>
    /// The environment's text, the providers it uses (the runtime, the deploy provider, then postgres or mysql (with backups on a server),
    /// redis or valkey when <paramref name="keyValue"/> names one, then rustfs) and the variables it reads with @env().
    /// </summary>
    internal static (string Text, IReadOnlyList<string> Providers, IReadOnlyList<string> Variables) Render(string title, string slug, string projectJson, int port, string target = "server", string keyValue = null)
    {
        if (System.Array.IndexOf(Targets, target) < 0)
            throw new StubException($"--to is one of {string.Join(", ", Targets)}, not '{target}'.");
        if (keyValue != null && System.Array.IndexOf(KeyValueServers, keyValue) < 0)
            throw new StubException($"The server beside the project is one of {string.Join(", ", KeyValueServers)}, not '{keyValue}'.");
        // Fly runs the project only, so a Redis there is one of Fly's own.
        if (keyValue != null && target == "fly")
            throw new StubException($"--{keyValue} puts a server beside the project, and Fly runs the project only. Make a Redis of Fly's own (fly redis create) and put its url in the config's redis connection instead.");
        var providers = new List<string>();
        var variables = new List<string>();
        string Env(string name)
        {
            if (!variables.Contains(name)) variables.Add(name);
            return $"@env('{name}')";
        }

        // On a server, Caddy answers 80 and 443 and gets the certificate: its variables come first.
        var provide = new List<string>();
        if (target == "server") provide.Add($"Caddy(domains: [{Env("DEPLOY_DOMAIN")}], email: {Env("DEPLOY_EMAIL")})");

        string where = target switch
        {
            "fly" => "on Fly.io",
            "kubernetes" => "on a Kubernetes cluster",
            "systemd" => "on a Linux machine, as a systemd service",
            _ => "on a server that has Docker",
        };
        string runtime = target switch
        {
            "fly" => "Docker",
            "systemd" => "Host",
            _ => $"Docker(image: {Env("DEPLOY_IMAGE")}, read_only, memory: '256m')",
        };
        if (target != "systemd") providers.Add("docker");
        providers.Add(target);
        if (target == "server") providers.Add("caddy");

        List<string> deploy = DeploymentOptions();
        // Fly runs the project only: a database beside it is one of Fly's own, reached through ->config().
        string database = ConfigureDatabase();
        // Redis or Valkey beside it: the provider points the cache, the queue and the sessions at it.
        string keyValueName = keyValue == "valkey" ? "Valkey" : keyValue == "redis" ? "Redis" : null;
        if (keyValueName != null)
        {
            providers.Add(keyValue);
            provide.Add($"{keyValueName}(password: {Env(keyValue == "valkey" ? "VALKEY_PASSWORD" : "REDIS_PASSWORD")})");
        }
        var beside = new List<string>();
        if (database != null) beside.Add(database);
        if (keyValueName != null) beside.Add(keyValueName);

        // The project's bucket: RustFS beside it when the server is one of its own, else the key and secret of a
        // hosted service (AWS S3, R2...) from the deploy's environment, unless the config holds them itself. Fly runs
        // the project only and systemd only the machine's packages, so there a bucket on the project's own server
        // becomes a hosted one, its address from the environment too.
        string bucketConfig = ConfigureStorage();

        StringBuilder text = WriteEnvironment();
        // The formatter wraps the long calls (a database's options, the variable list) as kscript fmt would.
        return (ScriptFormat.Tidy(File, text.ToString()), providers, variables);

        string ConfigureStorage()
        {
            string bucketConfig = null;
            if (DockerMaker.Storage(projectJson) is { } bucket)
            {
                if (bucket.SelfHosted && target is "server" or "kubernetes")
                {
                    providers.Add("rustfs");
                    var options = new List<string>();
                    if (bucket.Bucket is not null and not "uploads") options.Add($"bucket: '{bucket.Bucket}'");
                    options.Add($"secret: {Env("S3_SECRET")}");
                    provide.Add($"RustFS({string.Join(", ", options)})");
                }
                else
                {
                    var keys = new List<string>();
                    if (bucket.SelfHosted) keys.Add($"endpoint: {Env("AWS_ENDPOINT_URL_S3")}");
                    if (!bucket.HasKey)
                    {
                        keys.Add($"key: {Env("AWS_ACCESS_KEY_ID")}");
                    }
                    if (!bucket.HasSecret)
                    {
                        keys.Add($"secret: {Env("AWS_SECRET_ACCESS_KEY")}");
                    }
                    if (keys.Count > 0) bucketConfig = $"{{ storage: {{ s3: {{ {string.Join(", ", keys)} }} }} }}";
                }
            }

            return bucketConfig;
        }

        string ConfigureDatabase()
        {
            string database = null;
            if (target != "fly" && DockerMaker.MainConnection(projectJson) is { } main && main.Driver is "postgres" or "mysql")
            {
                string type = main.Driver == "postgres" ? "Postgres" : "MySql";
                database = main.Driver == "postgres" ? "PostgreSQL" : "MySQL";
                providers.Add(main.Driver);
                var options = new List<string>();
                if (main.Database != null) options.Add($"database: '{main.Database}'");
                if (main.User != null && main.User != "app") options.Add($"user: '{main.User}'");
                options.Add($"password: {Env("DATABASE_PASSWORD")}");
                provide.Add($"{type}({string.Join(", ", options)})");
                if (target == "server")
                {
                    // Backed up before each deploy and every day, keeping the newest seven, in the deploy folder's backups/.
                    providers.Add("backups");
                    provide.Add("Backups");
                }
            }

            return database;
        }

        List<string> DeploymentOptions()
        {
            var deploy = new List<string>();
            switch (target)
            {
                case "fly":
                    deploy.Add($"app: '{slug}'");
                    deploy.Add("region: 'lhr'");
                    deploy.Add($"token: {Env("FLY_API_TOKEN")}");
                    deploy.Add($"volume: '{slug.Replace('-', '_')}_data'");
                    break;
                case "kubernetes":
                    deploy.Add($"kubeconfig: {Env("KUBECONFIG_TEXT")}");
                    deploy.Add($"namespace: '{slug}'");
                    deploy.Add($"host: {Env("DEPLOY_DOMAIN")}");
                    deploy.Add($"registry: {{ user: {Env("REGISTRY_USER")}, token: {Env("REGISTRY_TOKEN")} }}");
                    break;
                case "systemd":
                    deploy.Add($"host: {Env("DEPLOY_HOST")}");
                    deploy.Add($"key: {Env("DEPLOY_SSH_KEY")}");
                    deploy.Add($"known_hosts: {Env("DEPLOY_KNOWN_HOSTS")}");
                    deploy.Add($"folder: '/srv/{slug}'");
                    break;
                default:
                    deploy.Add($"host: {Env("DEPLOY_HOST")}");
                    deploy.Add($"key: {Env("DEPLOY_SSH_KEY")}");
                    deploy.Add($"known_hosts: {Env("DEPLOY_KNOWN_HOSTS")}");
                    deploy.Add($"folder: '/opt/{slug}'");
                    deploy.Add($"registry: {{ user: {Env("REGISTRY_USER")}, token: {Env("REGISTRY_TOKEN")} }}");
                    break;
            }

            return deploy;
        }

        StringBuilder WriteEnvironment()
        {
            string provider = target switch { "fly" => "Fly", "kubernetes" => "Kubernetes", "systemd" => "Systemd", _ => "Server" };
            string secretsHome = target switch { "fly" => "on Fly", "kubernetes" => "in the cluster", "systemd" => "on the machine", _ => "on the server" };
            var text = new StringBuilder();
            text.Append("import KScript.Run\n\n");
            text.Append($"/// {title}, live {where}{(beside.Count > 0 ? ", beside " + string.Join(" and ", beside) : string.Empty)}{(target == "server" ? ", behind" : ".")}\n");
            if (target == "server") text.Append("/// Caddy, which answers HTTPS on its domain and renews the certificate.\n");
            text.Append(target switch
            {
                "fly" => "/// kscript deploy builds the image on Fly, rolls it out and waits for its\n/// health check; kscript deploy --rollback puts back the one before. Fly runs\n/// the project only: give it a database of Fly's own in ->config(). The\n/// token comes from an environment variable (in CI, the workflow's secret),\n/// so nothing secret is kept in the project.\n",
                "kubernetes" => "/// kscript deploy builds the image, pushes it, rolls it out to the cluster\n/// and waits for its health check; kscript deploy --rollback undoes the\n/// rollout. The values come from environment variables (in CI, the\n/// workflow's secrets), so nothing secret is kept in the project.\n",
                "systemd" => "/// kscript deploy copies the project to the machine, starts it there and\n/// waits for its health check; kscript deploy --rollback switches back to\n/// the release before. The values come from environment variables (in CI,\n/// the workflow's secrets), so nothing secret is kept in the project.\n",
                _ => "/// kscript deploy builds the image, pushes it, starts it on the server and\n/// waits for its health check; kscript deploy --rollback puts back the one\n/// before. The values come from environment variables (in CI, the\n/// workflow's secrets), so nothing secret is kept in the project.\n",
            });
            if (target == "server" && database != null) text.Append($"/// {database} is backed up before each deploy and every day, and the newest\n/// seven backups are kept in the deploy folder's backups/.\n");
            text.Append("environment production {\n");
            text.Append("  fn build(setup: Setup) => $setup\n");
            text.Append("    ->run(\n");
            text.Append($"      in: {runtime},\n");
            text.Append("      as: site,\n");
            if (target == "server") text.Append($"      name: '{slug}-web',\n");
            text.Append($"      port: {port.ToString(CultureInfo.InvariantCulture)},\n");
            text.Append(target == "server" ? "      restart: unless_stopped,\n" : target == "systemd" ? "      restart: always,\n" : string.Empty);
            text.Append("    )\n");
            if (provide.Count > 0) text.Append($"    ->provide([{string.Join(", ", provide)}])\n");
            if (bucketConfig != null) text.Append($"    ->config({bucketConfig})\n");
            text.Append($"    ->env(require: [{string.Join(", ", variables.ConvertAll(v => $"'{v}'"))}])\n");
            text.Append("    ->check(path: '/_health')\n");
            text.Append($"    ->deploy(to: {provider}(\n");
            foreach (string option in deploy) text.Append($"      {option},\n");
            text.Append($"      // Made once {secretsHome}, at random: signs sessions and live blocks.\n");
            text.Append("      secrets: ['KSCRIPT_SECRET'],\n");
            text.Append("    ))\n");
            text.Append("}\n");
            return text;
        }
    }

    /// <summary>The environment for the project in <paramref name="folder"/>; throws when it is there already and not <paramref name="force"/>.</summary>
    internal static (string Root, string Text, IReadOnlyList<string> Providers, IReadOnlyList<string> Variables) Make(string folder, bool force, bool dryRun, string target = "server", string keyValue = null)
    {
        ProjectConfig project = ProjectConfig.FindAndLoad(folder);
        string root = project?.Directory ?? Path.GetFullPath(folder);
        string config = Path.Combine(root, ProjectConfig.FileName);
        string name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
        var (text, providers, variables) = Render(StubNames.Title(name), StubNames.Kebab(name), System.IO.File.Exists(config) ? System.IO.File.ReadAllText(config) : null, project?.Serve.Port ?? 8080, target, keyValue);
        string path = Path.Combine(root, File);
        if (System.IO.File.Exists(path) && !force)
            throw new StubException($"Cannot create {File}: the file already exists. Move it first, or use --force to replace it.");
        if (!dryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, text);
        }
        return (root, text, providers, variables);
    }
}
