using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using KScript.Projects;

namespace KScript.Scaffolding
{
    public sealed class ProjectResult
    {
        /// <summary>The project folder.</summary>
        public string Directory { get; init; }
        /// <summary>The folder as the user gave it, for messages (e.g. "my-site" or ".").</summary>
        public string DisplayDirectory { get; init; }
        public string Name { get; init; }
        /// <summary>Files written (or that would be), relative to the project folder, with / separators.</summary>
        public IReadOnlyList<string> Files { get; init; }
        /// <summary>The rendered files by relative path (for --dry-run).</summary>
        public IReadOnlyDictionary<string, string> Contents { get; init; }
        /// <summary>Something worth telling the user, or null.</summary>
        public string Note { get; init; }
        /// <summary>The template the project was made from.</summary>
        public ProjectTemplate Template { get; init; }
        /// <summary>What to run next, from the template.</summary>
        public IReadOnlyList<string> Next { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// <c>kscript make project &lt;name&gt;</c>: creates a new KScript project folder from a project template (see
    /// <see cref="ProjectTemplate"/>). The built-in one is a web app with a kscript.json, a layout, a component, pages
    /// (one of them a live Tasks app), a script, tests, editor settings and, unless --no-desktop, the same Tasks app as a
    /// desktop window that kscript compile builds into a program. Every file comes from the template, so a project's
    /// _templates/project or ~/.kscript/templates/project (made by kscript make templates project) changes them.
    /// </summary>
    public static class ProjectScaffolder
    {
        /// <summary>"a, b or c".</summary>
        internal static string Either(IReadOnlyList<string> choices) =>
            choices.Count == 1 ? choices[0] : string.Join(", ", choices.Take(choices.Count - 1)) + " or " + choices[^1];

        public static ProjectResult Create(string parent, string name, IDictionary<string, string> options = null, bool force = false, bool dryRun = false)
        {
            string raw = (name ?? "").Trim().Replace('\\', '/').TrimEnd('/');
            if (raw.Length == 0)
                throw new StubException("Give the project a folder name, e.g. kscript make project my-site (or . for the current folder).");

            string baseDir = Path.GetFullPath(string.IsNullOrEmpty(parent) ? "." : parent);
            string dir = Path.GetFullPath(Path.Combine(baseDir, raw));
            string folderName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar));
            string kebab = StubNames.Kebab(folderName);
            if (kebab.Length == 0)
                throw new StubException($"'{name}' has no letters or digits to name the project after.");

            var template = ResolveTemplate(dir, options, out var given);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = "project",
                ["input"] = raw,
                ["name"] = folderName,
                ["kebab"] = kebab,
                ["snake"] = StubNames.Snake(folderName),
                ["pascal"] = StubNames.Pascal(folderName),
                ["camel"] = StubNames.Camel(folderName),
                ["title"] = StubNames.Title(folderName),
            };
            foreach (var o in template.Options)
                if (o.Default != null) values[o.Name.Replace('-', '_')] = o.Default;
            foreach (var kv in given) values[kv.Key] = kv.Value;

            // Scripts are .kscript unless --syntax xml, or the project this one is made inside says otherwise.
            string outerConfig = SetProjectFormat(dir, given, values);

            ValidateProjectOptions(given, template, values);

            // A mistyped option (--no-dekstop), or one another template has (--docker), is refused: made as asked or not at all.
            List<string> notes = DescribeProjectOptions(given, template);

            var rendered = template.Render(values);
            var kits = ProjectTemplate.RenderLines(template.Makes, values).Select(line => line.Trim()).ToList();
            // The environment kits: environments/docker.kscript (Docker) and environments/production.kscript (kscript
            // deploy), and the providers they use, installed once the files are written.
            var environmentProviders = new List<string>();
            var environmentFiles = new List<string>();
            bool docker = kits.RemoveAll(kit => string.Equals(kit, "docker", StringComparison.OrdinalIgnoreCase)) > 0;
            bool deploy = kits.RemoveAll(kit => string.Equals(kit, "deploy", StringComparison.OrdinalIgnoreCase)) > 0;
            ConfigureEnvironments(dir, values, rendered, environmentProviders, environmentFiles, docker, deploy);

            if (!force)
            {
                var existing = rendered.Keys.Where(r => File.Exists(Path.Combine(dir, r))).OrderBy(r => r, StringComparer.Ordinal).ToList();
                if (existing.Count > 0)
                    throw new StubException($"{Display(raw)} already has {string.Join(", ", existing)}. Use --force to replace {(existing.Count == 1 ? "it" : "them")}.");
            }
            if (!force && File.Exists(dir))
                throw new StubException($"{Display(raw)} is a file, not a folder.");

            string outer = outerConfig;
            if (outer != null) notes.Add($"Note: this project is inside another one ({outer}). Its own kscript.json applies to its files.");

            if (!dryRun)
            {
                foreach (var (rel, content) in rendered)
                {
                    string full = Path.Combine(dir, rel);
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllText(full, content);
                }
            }

            var files = rendered.Keys.ToList();
            // Editor and kscript folders (.flowide, .kscript, .vscode) stay out of git, added to the template's .gitignore or one of its own.
            if (!dryRun && ProjectIgnore.Ensure(dir) && !files.Contains(".gitignore")) files.Add(".gitignore");
            foreach (string line in template.Notes.Count > 0 ? ProjectTemplate.RenderLines(template.Notes, values) : Array.Empty<string>())
                notes.Add("Note: " + line.Trim());

            // Kits the template asks for ("make": ["{{#if auth}}auth{{/if}}"]), made in the new project.
            ApplyProjectKits(force, dryRun, dir, values, notes, kits, files);

            // The providers the environments use, installed by name and pinned in kscript.json.
            InstallProviders(dryRun, dir, notes, environmentProviders, environmentFiles, files);

            // A template with an AGENTS.md gets its agent docs filled in from the new project's code.
            if (!dryRun && rendered.ContainsKey(global::KScript.Language.Agents.AgentDocs.AgentsFile))
            {
                files.AddRange(global::KScript.Language.Agents.AgentDocs.Write(dir).Where(f => !files.Contains(f)));
            }

            return new ProjectResult
            {
                Directory = dir,
                DisplayDirectory = raw,
                Name = kebab,
                Files = files.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                Contents = rendered,
                Note = notes.Count == 0 ? null : string.Join("\n", notes),
                Template = template,
                Next = template.RenderNext(values),
            };
        }

        private static ProjectTemplate ResolveTemplate(string dir, IDictionary<string, string> options, out Dictionary<string, string> given)
        {
            given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in options ?? new Dictionary<string, string>()) given[kv.Key.Replace('-', '_')] = kv.Value;
            given.Remove("template", out string templateOption);
            // --bare is short for --template bare.
            if (given.Remove("bare", out string bare) && StubTemplate.IsSet(bare))
            {
                if (templateOption != null) throw new StubException("Use --bare or --template, not both.");
                templateOption = "bare";
            }
            return ProjectTemplate.Find(dir, templateOption);
        }

        private static void InstallProviders(bool dryRun, string dir, List<string> notes, List<string> environmentProviders, List<string> environmentFiles, List<string> files)
        {
            if (environmentProviders.Count > 0)
            {
                string uses = string.Join(" and ", environmentFiles);
                if (dryRun) notes.Add($"Note: --dry-run leaves out the providers {uses} {(environmentFiles.Count == 1 ? "uses" : "use")} (" + string.Join(", ", environmentProviders) + "), installed with kscript provider add once the project is made.");
                else
                {
                    foreach (string install in DockerMaker.Install(dir, environmentProviders))
                        notes.Add($"Note: couldn't install a provider {uses} {(environmentFiles.Count == 1 ? "uses" : "use")}. Run {install} in the project once GitHub can be reached.");
                    foreach (string provider in environmentProviders)
                    {
                        string folder = Path.Combine(dir, ProjectConfig.ProvidersFolder, provider);
                        if (!System.IO.Directory.Exists(folder)) continue;
                        files.AddRange(System.IO.Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).Where(f => !files.Contains(f)));
                    }
                    if (!files.Contains("kscript.json") && File.Exists(Path.Combine(dir, "kscript.json"))) files.Add("kscript.json");
                }
            }
        }

        private static void ApplyProjectKits(bool force, bool dryRun, string dir, Dictionary<string, string> values, List<string> notes, List<string> kits, List<string> files)
        {
            foreach (string kit in kits)
            {
                if (string.Equals(kit, "users", StringComparison.OrdinalIgnoreCase))
                {
                    if (!dryRun) files.AddRange(AuthMaker.UseUserModel(dir, values[ScriptFormat.Option]).Where(f => !files.Contains(f)));
                    continue;
                }
                if (!string.Equals(kit, "auth", StringComparison.OrdinalIgnoreCase))
                    throw new StubException($"The project template asks for 'make: {kit}', but only auth, users, docker and deploy can be made with a project.");
                if (dryRun)
                {
                    notes.Add("Note: --dry-run leaves out the sign-in files (kscript make auth), which are made once the project is.");
                    continue;
                }
                // A project without a database keeps its users in files.
                var authOptions = new Dictionary<string, string> { [ScriptFormat.Option] = values[ScriptFormat.Option] };
                if (values.TryGetValue("db", out string db) && db == "none") authOptions["users"] = "files";
                AuthResult auth = AuthMaker.Make(dir, authOptions, force, dryRun: false);
                foreach (var (_, path) in auth.Files) if (!files.Contains(path) && File.Exists(Path.Combine(dir, path))) files.Add(path);
            }
        }

        private static void ConfigureEnvironments(string dir, Dictionary<string, string> values, Dictionary<string, string> rendered, List<string> environmentProviders, List<string> environmentFiles, bool docker, bool deploy)
        {
            if (docker || deploy)
            {
                rendered.TryGetValue("kscript.json", out string config);
                var project = config != null ? ProjectConfig.Parse(config, Path.Combine(dir, "kscript.json")) : null;
                int servePort = project?.Serve.Port ?? 8080;
                void Add(string file, string kit, (string Text, IReadOnlyList<string> Providers) made)
                {
                    if (!rendered.TryAdd(file, made.Text)) throw new StubException($"The project template already makes the {kit} kit's {file}.");
                    environmentFiles.Add(file);
                    environmentProviders.AddRange(made.Providers.Where(p => !environmentProviders.Contains(p)));
                }
                if (docker) Add(DockerMaker.File, "Docker", DockerMaker.Render(values["title"], config, servePort));
                if (deploy)
                {
                    var environment = DeployMaker.Render(values["title"], values["kebab"], config, servePort);
                    Add(DeployMaker.File, "deploy", (environment.Text, environment.Providers));
                }
            }
        }

        private static string SetProjectFormat(string dir, Dictionary<string, string> given, Dictionary<string, string> values)
        {
            string outerConfig = ProjectConfig.Find(Path.GetDirectoryName(dir));
            ProjectConfig outerProject = null;
            if (outerConfig != null) { try { outerProject = ProjectConfig.Load(outerConfig); } catch (ProjectConfigException) { } }
            var formatOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (given.TryGetValue(ScriptFormat.Option, out string givenFormat)) formatOptions[ScriptFormat.Option] = givenFormat;
            else if (outerProject?.Make.Format == null && values.TryGetValue(ScriptFormat.Option, out string templateFormat)) formatOptions[ScriptFormat.Option] = templateFormat;
            ScriptFormat.AddValues(values, ScriptFormat.Resolve(formatOptions, outerProject));
            return outerConfig;
        }

        private static void ValidateProjectOptions(Dictionary<string, string> given, ProjectTemplate template, Dictionary<string, string> values)
        {
            if (given.TryGetValue("port", out string port) && !(int.TryParse(port, out int p) && p > 0 && p < 65536))
                throw new StubException($"--port should be a number from 1 to 65535, not '{port}'.");

            // An option with choices (--db) takes one of them.
            foreach (var o in template.Options.Where(o => o.Choices.Count > 0))
            {
                string key = o.Name.Replace('-', '_');
                if (!given.TryGetValue(key, out string chosen)) continue;
                string match = o.Choices.FirstOrDefault(c => string.Equals(c, chosen?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    throw new StubException($"--{o.Name} should be {Either(o.Choices)}, not '{chosen}'.");
                values[key] = match;
            }
        }

        private static List<string> DescribeProjectOptions(Dictionary<string, string> given, ProjectTemplate template)
        {
            var notes = new List<string>();
            if (template.Options.Count > 0)
            {
                var known = template.Options.Select(o => o.Name.Replace('-', '_')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string key in given.Keys.Where(k => !known.Contains(k)).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (key is "type" or "input" or "name" or "kebab" or "snake" or "pascal" or "camel" or "title" or ScriptFormat.Option) continue;
                    // A template may use a value it doesn't list as an option ("when: api", {{#if api}}).
                    var uses = new System.Text.RegularExpressions.Regex(@"(?:\{\{[^}]*|^(?:when|unless):.*)\b" + System.Text.RegularExpressions.Regex.Escape(key) + @"\b", System.Text.RegularExpressions.RegexOptions.Multiline);
                    if (template.Files.Any(f => uses.IsMatch(f.Source)) || template.Next.Concat(template.Makes).Concat(template.Notes).Any(uses.IsMatch)) continue;
                    string label = template.Name != null ? $"The {template.Name} project template" : "The project template";
                    throw new StubException($"{label} has no --{key.Replace('_', '-')} option. Its options: {string.Join(", ", template.Options.Select(o => "--" + o.Name))}.");
                }
            }

            return notes;
        }

        private static string Display(string raw) => raw == "." ? "This folder" : raw;
    }
}
