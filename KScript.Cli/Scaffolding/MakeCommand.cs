using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using KScript.Output;

namespace KScript.Scaffolding
{
    /// <summary>
    /// The command line for <c>kscript make</c>:
    /// <code>
    /// kscript make                          list the templates
    /// kscript make component Hero --props title,image
    /// kscript make page "people/[id]"
    /// kscript make type Line,Row,Column     several names: one file each, all or none
    /// kscript make templates [type…]        copy the built-in templates to _templates/ to customise them
    /// kscript make templates project         copy the project template to _templates/project (or ~/.kscript/templates/project with --global)
    /// kscript make project my-app           a new web app (pages, a live page, tests) with a desktop app unless --no-desktop
    /// </code>
    /// Inside a project (a folder with kscript.json, or below one), files are made relative to the project's site root,
    /// wherever the command is run from.
    /// Options: --dir &lt;project&gt;, --force, --dry-run; any other --key value (or --key=value, or a bare --flag) is
    /// passed to the template as {{ key }}.
    /// </summary>
    public static class MakeCommand
    {
        /// <summary>
        /// Makes the prompts the project setup wizard asks with, for the output it writes to. Tests replace it to
        /// give answers; by default it asks at a terminal, and when input or output is redirected nothing is asked.
        /// </summary>
        public static Func<TextWriter, CliPrompt> Prompts { get; set; } = writer => new CliPrompt(new CliOutput(writer),
            interactive: ReferenceEquals(writer, Console.Out) && !Console.IsInputRedirected && !Console.IsOutputRedirected);

        /// <summary>What the command line said: its words, its options and the folder it is aimed at.</summary>
        private sealed class MakeArgs
        {
            public MakeArgs(string[] args) => Args = args;

            public string[] Args { get; }
            public List<string> Positional { get; } = new List<string>();
            public HashSet<int> PositionalAt { get; } = new HashSet<int>();
            public Dictionary<string, string> Options { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Root { get; set; }
            public bool Force { get; set; }
            public bool DryRun { get; set; }
            public bool Help { get; set; }
            public bool NoInteraction { get; set; }
            /// <summary>Whether the folder was found from the project, not named with --dir.</summary>
            public bool FromProject { get; set; }
            public string Type => Positional.Count > 0 ? Positional[0] : null;

            public bool IsType(string name) => string.Equals(Type, name, StringComparison.OrdinalIgnoreCase);
        }

        public static int Run(string[] args, TextWriter output, TextWriter error)
        {
            MakeArgs parsed = ParseArgs(args, out string failure);
            if (failure != null) return Fail(error, failure);

            try
            {
                return Dispatch(parsed, output, error);
            }
            catch (KScript.Projects.ProjectConfigException ex)
            {
                KScript.Runtime.ErrorReport.Write(error, ex);
                return ExitCodes.Usage;
            }
            catch (StubException ex)
            {
                // What was asked for can't be made: an unknown type, a name that won't do, a file that is already there.
                KScript.Runtime.ErrorReport.Write(error, ex);
                return ExitCodes.Usage;
            }
            catch (CliPromptException ex)
            {
                return Fail(error, ex.Message);
            }
            catch (IOException ex)
            {
                KScript.Runtime.ErrorReport.Write(error, ex);
                return 1;
            }
            catch (UnauthorizedAccessException ex)
            {
                KScript.Runtime.ErrorReport.Write(error, ex);
                return 1;
            }
        }

        /// <summary>Splits the command line into words and options. <paramref name="failure"/> is what to tell the user when it won't do.</summary>
        private static MakeArgs ParseArgs(string[] args, out string failure)
        {
            failure = null;
            var parsed = new MakeArgs(args);
            HashSet<string> flags = FlagsFor(args);
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "-h" || a == "--help") { parsed.Help = true; continue; }
                if (a == "-n" || a == "--no-interaction") { parsed.NoInteraction = true; continue; }
                if (!a.StartsWith("--", StringComparison.Ordinal) || a.Length == 2)
                {
                    parsed.Positional.Add(a);
                    parsed.PositionalAt.Add(i);
                    continue;
                }

                failure = ParseOption(parsed, args, ref i, flags);
                if (failure != null) return parsed;
            }
            return parsed;
        }

        /// <summary>
        /// kscript make project: a yes/no option (--docker) never takes the next word unless it is yes/no/true/false,
        /// so kscript make project --docker shop names the folder shop.
        /// kscript make deploy --redis is a flag the same way.
        /// </summary>
        private static HashSet<string> FlagsFor(string[] args)
        {
            string first = args.FirstOrDefault(x => !x.StartsWith("-", StringComparison.Ordinal));
            return string.Equals(first, "project", StringComparison.OrdinalIgnoreCase) ? ProjectFlags()
                : string.Equals(first, "deploy", StringComparison.OrdinalIgnoreCase) ? new HashSet<string>(DeployMaker.KeyValueServers, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>();
        }

        /// <summary>Reads the <c>--key</c> at <paramref name="i"/> (and its value, moving <paramref name="i"/> past it). Returns what to tell the user if it won't do.</summary>
        private static string ParseOption(MakeArgs parsed, string[] args, ref int i, HashSet<string> flags)
        {
            string a = args[i];
            if (CliFlags.Retired("make", a) is string renamed) return renamed;
            string key = a.Substring(2), value = null;
            int eq = key.IndexOf('=');
            if (eq >= 0) { value = key.Substring(eq + 1); key = key.Substring(0, eq); }

            switch (key.ToLowerInvariant())
            {
                case "force": parsed.Force = true; return null;
                case "dry-run": parsed.DryRun = true; return null;
                case "dir":
                    value ??= i + 1 < args.Length ? args[++i] : null;
                    if (string.IsNullOrEmpty(value)) return "--dir needs a folder, e.g. --dir \"Example Sites/team\"";
                    parsed.Root = value;
                    return null;
            }

            // --no-desktop turns an option off, and never takes the next word as its value.
            if (value == null && key.StartsWith("no-", StringComparison.OrdinalIgnoreCase) && key.Length > 3)
            {
                parsed.Options[key.Substring(3)] = "false";
                return null;
            }

            if (value == null)
            {
                // --flag on its own (or followed by another option) is true.
                bool takes = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && args[i + 1] is not ("-n" or "-h")
                    && (!flags.Contains(key) || KScript.Syntax.Text.FlagText.IsNo(args[i + 1]) || KScript.Syntax.Text.FlagText.IsYes(args[i + 1]));
                value = takes ? args[++i] : "true";
                if (flags.Contains(key) && KScript.Syntax.Text.FlagText.Read(value) is bool flag) value = flag ? "true" : "false";
            }
            parsed.Options[key] = value;
            return null;
        }

        /// <summary>Hands the command to the first kind of make that claims it; each returns null when the command isn't its own.</summary>
        private static int Dispatch(MakeArgs a, TextWriter output, TextWriter error)
        {
            if (a.IsType("project")) return RunProject(a, output, error);

            a.FromProject = a.Root == null;
            a.Root ??= ProjectRoot();
            if (!Directory.Exists(a.Root))
            {
                return Fail(error, $"The folder '{a.Root}' does not exist.");
            }

            return TryProviderKeys(a, output, error)
                ?? TryKit(a, output, error)
                ?? TryList(a, output, error)
                ?? TryTypeHelp(a, output)
                ?? TryTemplateList(a, output)
                ?? TryPublishProjectTemplate(a, output, error)
                ?? TryPublishTemplates(a, output)
                ?? TryAuth(a, output, error)
                ?? RunScaffold(a, output, error);
        }

        private static int RunProject(MakeArgs a, TextWriter output, TextWriter error)
        {
            if (a.Root != null && !Directory.Exists(a.Root)) return Fail(error, $"The folder '{a.Root}' does not exist.");
            if (a.Help) { PrintProjectHelp(a.Root ?? ".", a.Options, output); return 0; }
            if (a.Positional.Count > 2) return Fail(error, $"Unexpected '{a.Positional[2]}'. Put names with spaces in quotes.");
            string folder = a.Positional.Count > 1 ? a.Positional[1] : null;
            // No options at a terminal: the setup wizard asks for them. Any option (or -n) means no questions.
            if (a.Options.Count == 0 && !a.NoInteraction)
            {
                CliPrompt prompt = Prompts(output);
                if (prompt.Interactive)
                {
                    ProjectWizard.Answers answers = ProjectWizard.Ask(prompt, a.Root ?? ".", folder);
                    folder = answers.Name;
                    foreach (var kv in answers.Options) a.Options[kv.Key] = kv.Value;
                }
            }
            if (folder == null) return Fail(error, "Give the project a folder name, e.g. kscript make project my-site (or . for the current folder).");
            return MakeProject(a.Root ?? ".", folder, a.Options, a.Force, a.DryRun, output);
        }

        private static int? TryProviderKeys(MakeArgs a, TextWriter output, TextWriter error)
        {
            if (!a.IsType("provider-keys")) return null;
            const string usage = "kscript make provider-keys: prints a new signing key for http.auth.provider, a JWKS with one private EC P-256 key. Put it in the OIDC_KEYS environment variable (or the one keys_env names), never in a file in the project.";
            if (a.Help || a.Positional.Count != 1 || a.Options.Count != 0)
            {
                if (a.Help) { output.WriteLine(usage); return 0; }
                return Fail(error, usage);
            }
            output.WriteLine(KScript.Runtime.Jose.NewKeySet());
            return 0;
        }

        /// <summary>kscript make deploy and kscript make docker: one file that sets the project up to run somewhere.</summary>
        private static int? TryKit(MakeArgs a, TextWriter output, TextWriter error)
        {
            bool deploy = a.IsType("deploy");
            if (!deploy && !a.IsType("docker")) return null;
            var options = a.Options;
            string kitHelp = deploy ? DeployMaker.Help : DockerMaker.Help;
            if (a.Help)
            {
                output.WriteLine(kitHelp);
                output.WriteLine(deploy ? DeployMaker.Description : DockerMaker.Description);
                return 0;
            }
            string target = deploy && options.TryGetValue("to", out string to) ? to.Trim().ToLowerInvariant() : "server";
            // --redis or --valkey puts that server beside the project.
            string[] keyValues = deploy ? DeployMaker.KeyValueServers.Where(s => options.TryGetValue(s, out string on) && on == "true").ToArray() : Array.Empty<string>();
            int known = deploy ? (options.ContainsKey("to") ? 1 : 0) + DeployMaker.KeyValueServers.Count(options.ContainsKey) : 0;
            if (a.Positional.Count != 1 || options.Count != known) return Fail(error, kitHelp);
            if (keyValues.Length > 1) return Fail(error, "--redis and --valkey both add the server the cache, the queue and the sessions use: give one.");
            if (deploy && Array.IndexOf(DeployMaker.Targets, target) < 0)
                return Fail(error, $"--to is where kscript deploy puts the project: one of {string.Join(", ", DeployMaker.Targets)}, not '{target}'.");
            var cli = new CliOutput(output);
            IReadOnlyList<string> reads = null;
            (string Root, string Text, IReadOnlyList<string> Providers) made;
            if (deploy)
            {
                var environment = DeployMaker.Make(a.Root, a.Force, a.DryRun, target, keyValues.FirstOrDefault());
                made = (environment.Root, environment.Text, environment.Providers);
                reads = environment.Variables;
            }
            else made = DockerMaker.Make(a.Root, a.Force, a.DryRun);
            cli.Info($"{(a.DryRun ? "Would create" : "Created")} {cli.Style.Bold(deploy ? DeployMaker.File : DockerMaker.File)}");
            var missing = new List<string>();
            if (a.DryRun) cli.Info("Would install the providers it uses: " + string.Join(", ", made.Providers));
            else missing = DockerMaker.Install(made.Root, made.Providers);
            foreach (string install in missing)
                cli.Warn($"Couldn't install a provider it uses. Run {install} once GitHub can be reached.");
            if (deploy) cli.Info("It reads " + string.Join(", ", reads) + " with @env(): set them where kscript deploy runs (in CI, as secrets).");
            NextSteps(cli, missing.Append(deploy ? DeployMaker.Run : DockerMaker.Run).ToArray());
            return 0;
        }

        private static int? TryList(MakeArgs a, TextWriter output, TextWriter error)
        {
            if (!a.Options.ContainsKey("list") || a.Positional.Count != 0) return null;
            string how = (a.Options.TryGetValue("output", out string given) ? given : "text").Trim().ToLowerInvariant();
            if (how != "text" && how != "json") return Fail(error, $"--output should be text or json, not '{how}'.");
            if (how == "json") output.WriteLine(DirectoryJson(a.Root).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            else PrintDirectory(a.Root, output);
            return 0;
        }

        /// <summary>kscript make type --help.</summary>
        private static int? TryTypeHelp(MakeArgs a, TextWriter output)
        {
            if (!a.Help || a.Positional.Count != 1 || a.IsType("templates")) return null;
            if (a.IsType("auth"))
            {
                output.WriteLine("kscript make auth [--passkeys] [--origin URL] [--rp-id DOMAIN] [--api] [--syntax kscript|xml] [--force] [--dry-run]");
                output.WriteLine("--passkeys creates passwordless registration and sign-in. The origin defaults to localhost on the project's serve port. The RP ID defaults to its hostname.");
            }
            else PrintType(Scaffolder.FindTemplate(a.Root, a.Type), output);
            return 0;
        }

        /// <summary>kscript make, or kscript make --help: the templates there are.</summary>
        private static int? TryTemplateList(MakeArgs a, TextWriter output)
        {
            if (!a.Help && a.Positional.Count != 0) return null;
            PrintTemplates(a.Root, output);
            return 0;
        }

        private static int? TryPublishProjectTemplate(MakeArgs a, TextWriter output, TextWriter error)
        {
            var positional = a.Positional;
            if (!a.IsType("templates") || !positional.Skip(1).Any(p => string.Equals(p, "project", StringComparison.OrdinalIgnoreCase))) return null;
            var rest = positional.Skip(1).Where(p => !string.Equals(p, "project", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rest.Count > 1 || positional.Count(p => string.Equals(p, "project", StringComparison.OrdinalIgnoreCase)) > 1 || !string.Equals(positional[1], "project", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(error, $"Copy one project template at a time: kscript make templates project [{string.Join("|", ProjectTemplate.BuiltInNames())}]");
            }
            string which = rest.Count == 1 ? rest[0] : a.Options.ContainsKey("bare") ? "bare" : ProjectTemplate.DefaultName;
            return PublishProjectTemplate(a.FromProject ? null : a.Root, which, a.Options.ContainsKey("global"), a.Force, output);
        }

        private static int? TryPublishTemplates(MakeArgs a, TextWriter output)
        {
            if (!a.IsType("templates")) return null;
            var written = Scaffolder.PublishTemplates(a.Root, a.Force, a.Positional.Skip(1));
            var made = new CliOutput(output);
            if (written.Count == 0) made.Info($"Nothing to copy: {Scaffolder.TemplatesFolder}/ already has those templates. Use --force to replace them.");
            foreach (var w in written) made.Info($"Created {made.Style.Bold(w)}");
            if (written.Count > 0) made.Comment($"  Edit them to change what kscript make creates, or add new ones (e.g. {Scaffolder.TemplatesFolder}/card.html for kscript make card …).");
            return 0;
        }

        private static int? TryAuth(MakeArgs a, TextWriter output, TextWriter error)
        {
            if (!a.IsType("auth")) return null;
            if (a.Positional.Count > 1) return Fail(error, $"kscript make auth takes no name (unexpected '{a.Positional[1]}'). Options: --passkeys, --origin, --rp-id, --api, --syntax, --force, --dry-run.");
            AuthResult made = AuthMaker.Make(a.Root, a.Options, a.Force, a.DryRun);
            var cli = new CliOutput(output);
            foreach (var (action, path) in made.Files)
            {
                string where = ShownPath(a, path);
                cli.Info($"{(a.DryRun ? "Would: " + action.ToLowerInvariant() : action)} {cli.Style.Bold(where)}");
            }
            NextSteps(cli, made.Next);
            return 0;
        }

        /// <summary>A path the make reported, relative to the site root, shown relative to where the command was run when it found the project itself.</summary>
        private static string ShownPath(MakeArgs a, string path) =>
            a.FromProject && a.Root != "." ? Path.GetRelativePath(KScript.Runtime.WorkingFolder.Current, Path.Combine(Path.GetFullPath(a.Root), path)).Replace('\\', '/') : path;

        /// <summary>kscript make type name: one file (or set of files) from a template for each name.</summary>
        private static int RunScaffold(MakeArgs a, TextWriter output, TextWriter error)
        {
            var positional = a.Positional;
            string type = a.Type;
            if (positional.Count < 2)
            {
                // No name at a terminal: ask for it (and, when no options were given, for the type's options).
                var t = Scaffolder.FindTemplate(a.Root, type);
                CliPrompt prompt = a.NoInteraction ? null : Prompts(output);
                if (prompt == null || !prompt.Interactive)
                    return Fail(error, $"Give the {t.Type} a name, e.g. kscript make {t.Type} {Scaffolder.Example(t.Type)}.\nAt a terminal, kscript make {t.Type} asks for it.");
                positional.Add(MakeWizard.Ask(prompt, t, a.Options));
            }
            if (positional.Count > 2)
            {
                return Fail(error, TooManyNames(a.Root, positional, a.Args.Where((_, i) => !a.PositionalAt.Contains(i))));
            }

            // kscript make type Line,Row,Column: several names make one file each.
            IReadOnlyList<string> names = SplitNames(positional[1], type);

            if (string.Equals(Scaffolder.FindTemplate(a.Root, type).Type, "route", StringComparison.OrdinalIgnoreCase))
            {
                MakeRoutes(a, names, output);
                return 0;
            }

            // Several names: plan every file first. If any of them is already there (without --force), or two names
            // would make the same file, nothing is written and every problem is listed.
            if (names.Count > 1 && !a.DryRun)
            {
                Plan(names, name => Scaffolder.MakeAll(RequestFor(a, name, planOnly: true)), planned => ((IReadOnlyList<MakeResult>)planned).Select(r => r.FullPath));
            }

            var requests = new List<MakeRequest>();
            foreach (string name in names)
            {
                var request = RequestFor(a, name, planOnly: false);
                requests.Add(request);
                foreach (var result in Scaffolder.MakeAll(request))
                    ReportMade(a, result, output);
            }
            return Scaffolder.WantsMigration(requests[0]) ? MakeMigration(a, names, output, error) : 0;
        }

        private static MakeRequest RequestFor(MakeArgs a, string name, bool planOnly) =>
            new MakeRequest { Type = a.Type, Name = name, Root = a.Root, Options = a.Options, Force = a.Force, DryRun = a.DryRun || planOnly };

        private static void MakeRoutes(MakeArgs a, IReadOnlyList<string> names, TextWriter output)
        {
            MakeRequest RouteRequest(string name, bool dryRun) => new MakeRequest { Type = "route", Name = name, Root = a.Root, Options = a.Options, DryRun = dryRun };
            // Plan every route first, so one that can't be added stops them all before any file changes.
            if (names.Count > 1 && !a.DryRun) Plan(names, name => RouteMaker.Make(RouteRequest(name, true)), _ => Array.Empty<string>());
            var cli = new CliOutput(output);
            foreach (string name in names)
            {
                var route = RouteMaker.Make(RouteRequest(name, a.DryRun));
                foreach (var (action, path) in route.Files)
                {
                    cli.Info($"{(a.DryRun ? "Would " + (action == "Created" ? "create" : "add" + action.Substring("Added".Length)) : action)} {cli.Style.Bold(ShownPath(a, path))}");
                }
                cli.NewLine();
                cli.Line("  " + cli.Style.Cyan(route.Route.Replace("\n", "\n  ")));
                cli.NewLine();
                cli.Comment("  " + route.Hint);
            }
        }

        private static void ReportMade(MakeArgs a, MakeResult result, TextWriter output)
        {
            // In a project, files are made from its site root; show them relative to where the command was run.
            string shown = !a.FromProject || a.Root == "." ? result.RelativePath : Path.GetRelativePath(KScript.Runtime.WorkingFolder.Current, result.FullPath).Replace('\\', '/');

            var file = new CliOutput(output);
            if (a.DryRun)
            {
                file.Info($"Would create {file.Style.Bold(shown)}{(result.Overwrote ? " (replacing it)" : "")}:");
                output.WriteLine();
                output.Write(result.Content);
                if (!result.Content.EndsWith('\n')) output.WriteLine();
            }
            else
            {
                file.Info($"{(result.Overwrote ? "Replaced" : "Created")} {file.Style.Bold(shown)}{(result.Template.BuiltIn ? "" : $" (from {Scaffolder.TemplatesFolder}/{Path.GetFileName(result.Template.FilePath)})")}");
            }
            // A new page that uses the default _layout.html, in a folder without one, gets one too: otherwise the page
            // renders without <html>/<head>, kscript check warns, and editors don't see the folder as a site.
            var layout = Scaffolder.MakeDefaultLayoutIfMissing(a.Root, result, a.Options, a.DryRun);
            if (layout != null)
            {
                file.Info(a.DryRun ? $"Would also create {file.Style.Bold(layout.RelativePath)}, the layout pages use by default." : $"Created {file.Style.Bold(layout.RelativePath)}, the layout pages use by default");
            }
            if (!string.IsNullOrEmpty(result.Hint)) file.Comment("  " + result.Hint);
        }

        /// <summary>--migration: kscript db diff writes the migration that makes the new models' tables (one for them all).</summary>
        private static int MakeMigration(MakeArgs a, IReadOnlyList<string> names, TextWriter output, TextWriter error)
        {
            var tables = names.Select(n => KScript.Data.ModelInfo.TableName(StubNames.Pascal(n.Replace('\\', '/').Split('/').Last()))).ToList();
            string migration = "create_" + string.Join("_and_", tables);
            var diff = new List<string> { "diff", migration, "--project", a.Root };
            if (a.Options.TryGetValue(ScriptFormat.Option, out string syntax)) diff.AddRange(new[] { "--" + ScriptFormat.Option, syntax });
            if (a.DryRun)
            {
                new CliOutput(output).Info($"Would run kscript db diff {migration}, to write the migration that makes {(tables.Count == 1 ? "its table" : "their tables")}.");
                return 0;
            }
            return KScript.Databases.DbCommand.Run(diff.ToArray(), output, error, interactive: false);
        }

        /// <summary>
        /// The names in <c>kscript make type Line,Row,Column</c>: split on commas, each trimmed. An empty name
        /// (<c>Line,,Row</c>) or the same name twice is an error, so nothing is made by mistake.
        /// </summary>
        internal static IReadOnlyList<string> SplitNames(string given, string type)
        {
            if (!given.Contains(',')) return new[] { given };
            var names = given.Split(',').Select(n => n.Trim()).ToList();
            if (names.Any(n => n.Length == 0))
                throw new StubException($"'{given}' has an empty name. Separate names with single commas, e.g. kscript make {type} Line,Row,Column.");
            var twice = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (twice != null)
                throw new StubException($"'{twice.Key}' is given twice in '{given}'. Give each name once.");
            return names;
        }

        /// <summary>
        /// Plans every name of a several-name make without writing anything (each <paramref name="plan"/> is a dry run).
        /// Every problem is collected, and two names that would make the same file are one too; if there are any, they
        /// are thrown together so no file is made.
        /// </summary>
        private static void Plan(IReadOnlyList<string> names, Func<string, object> plan, Func<object, IEnumerable<string>> paths)
        {
            var problems = new List<string>();
            var owners = new Dictionary<string, string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
            {
                try
                {
                    foreach (string path in paths(plan(name)))
                    {
                        if (owners.TryGetValue(path, out string other)) problems.Add($"'{other}' and '{name}' would both make {Path.GetFileName(path)}.");
                        else owners[path] = name;
                    }
                }
                catch (StubException ex) { problems.Add(ex.Message); }
            }
            if (problems.Count == 1) throw new StubException(problems[0].TrimEnd('.') + ". Nothing was made.");
            if (problems.Count > 1) throw new StubException("Nothing was made:\n" + string.Join("\n", problems.Select(p => "  - " + p)));
        }

        /// <summary>
        /// Explains a second name, e.g. <c>kscript make markdown page about</c>: a template type given twice is dropped from
        /// the suggested command, and other words are suggested in quotes.
        /// </summary>
        private static string TooManyNames(string root, List<string> positional, IEnumerable<string> options)
        {
            string type = positional[0];
            var names = positional.Skip(1).ToList();
            var known = Scaffolder.ListTemplates(root).Select(t => t.Type).Concat(new[] { "md", "c" }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var notTypes = names.Where(n => !known.Contains(n)).ToList();

            string suggestedName = notTypes.Count == 1 ? notTypes[0] : string.Join(" ", names);
            var rest = options.Select(o => o.StartsWith("--", StringComparison.Ordinal) ? o : Quote(o));
            string suggestion = string.Join(" ", new[] { "kscript make", type, Quote(suggestedName) }.Concat(rest));

            string given = string.Join(" and ", names.Select(n => $"'{n}'"));
            string why = notTypes.Count == 1 && names.Count == 2
                ? $"'{names.First(known.Contains)}' is a type too, but only one type can be given."
                : "Put a name with spaces in quotes.";
            return $"kscript make {type} takes one name, but got {given}. {why}\nDid you mean: {suggestion}";
        }

        private static string Quote(string arg) =>
            arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"' || c == '\'' || c == '[' || c == ']' || c == '*') ? arg : $"\"{arg.Replace("\"", "\\\"")}\"";

        /// <summary>The site root of the project the current folder is in, or "." outside a project.</summary>
        private static string ProjectRoot()
        {
            var project = KScript.Projects.ProjectConfig.FindAndLoad(KScript.Runtime.WorkingFolder.Current);
            if (project == null) return ".";
            string root = project.SiteRoot;
            return Path.GetFullPath(".") == root ? "." : root;
        }

        private static int MakeProject(string parent, string name, Dictionary<string, string> options, bool force, bool dryRun, TextWriter output)
        {
            var result = ProjectScaffolder.Create(parent, name, options, force, dryRun);
            string where = result.DisplayDirectory == "." ? "this folder" : result.DisplayDirectory + "/";

            var cli = new CliOutput(output);
            if (dryRun)
            {
                cli.Info($"Would create a KScript project in {cli.Style.Bold(where)}:");
                cli.Bullets(result.Files);
                cli.NewLine();
                cli.Heading("  kscript.json:");
                output.Write(result.Contents["kscript.json"]);
                if (result.Note != null)
                {
                    cli.NewLine();
                    cli.Comment("  " + result.Note);
                }
                return 0;
            }

            cli.Success($"Created a KScript project in {cli.Style.Bold(where)}{(result.Template.BuiltIn ? "" : $", from the template in {cli.Style.Bold(Shown(result.Template.Folder))}")}:");
            cli.Bullets(result.Files);
            if (result.Note != null)
            {
                cli.NewLine();
                cli.Comment("  " + result.Note);
            }
            var next = new List<string>();
            if (result.DisplayDirectory != ".") next.Add($"cd {(result.DisplayDirectory.Contains(' ') ? "\"" + result.DisplayDirectory + "\"" : result.DisplayDirectory)}");
            next.AddRange(result.Next);
            NextSteps(cli, next);
            return 0;
        }

        /// <summary>"Next:" and the commands to run, after making files.</summary>
        private static void NextSteps(CliOutput cli, IEnumerable<string> lines)
        {
            cli.NewLine();
            cli.Heading("  Next:");
            foreach (string line in lines) cli.Line("    " + Command(cli.Style, line));
        }

        /// <summary>An error from kscript make, after the ERROR label.</summary>
        private static int Fail(TextWriter error, string message) => CliFail.Usage(error, message);

        /// <summary>
        /// A command line in help and next steps, coloured: kscript and its command in green, &lt;names&gt; in yellow,
        /// --options in cyan, and [optional parts] in gray. Text after two spaces (a note) is gray.
        /// </summary>
        internal static string Command(CliStyle style, string line)
        {
            if (!style.Enabled || string.IsNullOrEmpty(line)) return line;
            int note = line.IndexOf("  ", StringComparison.Ordinal);
            if (note > 0) return Command(style, line.Substring(0, note)) + style.Gray(line.Substring(note));
            return System.Text.RegularExpressions.Regex.Replace(line, @"^(kscript(?: [a-z][\w:-]*(?=\s|$))?)|<[^<>]+>|(?<![\w-])--?[a-zA-Z][\w-]*|[\[\]]", m =>
                m.Groups[1].Success ? style.Green(m.Value)
                : m.Value[0] == '<' ? style.Yellow(m.Value)
                : m.Value[0] == '-' ? style.Cyan(m.Value)
                : style.Gray(m.Value));
        }

        /// <summary>A path for messages: relative to the current folder when it is inside it, with ~ for the home folder.</summary>
        private static string Shown(string path)
        {
            string full = Path.GetFullPath(path);
            string rel = Path.GetRelativePath(KScript.Runtime.WorkingFolder.Current, full);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel)) return rel.Replace('\\', '/');
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (home.Length > 0 && full.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return "~/" + full.Substring(home.Length + 1).Replace('\\', '/');
            return full;
        }

        /// <summary>
        /// kscript make templates project: copies the built-in project template to _templates/project in the current
        /// project (or the --dir one), or, outside a project or with --global, to ~/.kscript/templates/project, where
        /// kscript make project finds it for every new project.
        /// </summary>
        private static int PublishProjectTemplate(string dir, string name, bool global, bool force, TextWriter output)
        {
            string folderName = ProjectTemplate.FolderFor(name);
            string folder;
            if (!global && (dir != null || KScript.Projects.ProjectConfig.FindAndLoad(KScript.Runtime.WorkingFolder.Current) != null))
            {
                string root = dir ?? ProjectRoot();
                folder = Path.Combine(Path.GetFullPath(root), Scaffolder.TemplatesFolder, folderName);
            }
            else
            {
                folder = Path.Combine(ProjectTemplate.UserTemplatesFolder(), folderName);
            }

            var written = ProjectTemplate.Publish(folder, force, name);
            string shown = Shown(folder);
            string what = name == ProjectTemplate.DefaultName ? "the project template" : $"the {name} project template";
            var cli = new CliOutput(output);
            if (written.Count == 0)
            {
                cli.Info($"Nothing to copy: {cli.Style.Bold(shown + "/")} already has {what}. Use --force to replace it.");
                return 0;
            }
            cli.Success($"Copied {what} to {cli.Style.Bold(shown + "/")}:");
            cli.Bullets(written);
            cli.NewLine();
            bool inProject = folder.Contains(Path.DirectorySeparatorChar + Scaffolder.TemplatesFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            string command = name == ProjectTemplate.DefaultName ? "kscript make project" : $"kscript make project --template {name}";
            cli.Comment(inProject
                ? $"  {command} now uses it for projects made inside this one. Edit, add or remove files to change what it makes."
                : $"  {command} now uses it for every new project. Edit, add or remove files to change what it makes.");
            cli.Comment($"  {ProjectTemplate.ManifestName} lists its options (such as --no-desktop) and the 'Next:' lines; a '--- make' header with 'when: desktop' copies a file only when that option is on.");
            return 0;
        }

        /// <summary>The yes/no options of the built-in project templates, and --bare.</summary>
        private static HashSet<string> ProjectFlags()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bare" };
            foreach (string name in ProjectTemplate.BuiltInNames())
                foreach (var o in ProjectTemplate.BuiltInTemplate(name).Options.Where(o => o.IsFlag)) names.Add(o.Name);
            return names;
        }

        private static void PrintProjectHelp(string parent, Dictionary<string, string> options, TextWriter output)
        {
            options.TryGetValue("template", out string templateOption);
            if (templateOption == null && options.TryGetValue("bare", out string bare) && StubTemplate.IsSet(bare)) templateOption = "bare";
            var template = ProjectTemplate.Find(Path.Combine(Path.GetFullPath(parent), "new-project"), templateOption);
            var o = new CliOutput(output);
            o.Heading("Usage:");
            o.Line("  " + Command(o.Style, "kscript make project <folder> [--bare] [--template <name or folder>] [options] [--force] [--dry-run]"));
            o.Line("  " + Command(o.Style, "kscript make project") + o.Style.Gray("   (at a terminal, with no options: asks for each one)"));
            o.NewLine();
            o.Heading("Templates:");
            o.Line($"  Built-in templates: {string.Join(", ", ProjectTemplate.BuiltInNames())} (web is the default; --bare is --template bare).");
            o.Definitions(ProjectTemplate.BuiltInNames().Select(n => (n, ProjectTemplate.BuiltInTemplate(n).Description ?? "")));
            o.NewLine();
            string templateLabel = template.Name ?? "folder";
            o.Heading(template.BuiltIn ? $"Template: {templateLabel} (built in)" : $"Template: {templateLabel}, from {Shown(template.Folder)}");
            if (template.Description != null) o.Line("  " + template.Description);
            if (template.Options.Count > 0)
            {
                o.NewLine();
                o.Heading("Options:");
                o.Definitions(template.Options.Select(opt =>
                {
                    bool flag = opt.Default is "true" or "false";
                    string label = flag && opt.Default == "true" ? "--no-" + opt.Name : "--" + opt.Name;
                    string def = opt.Default == null || flag ? "" : o.Style.Gray($" (default {opt.Default})");
                    return (label, (opt.Description ?? "") + def);
                }).Concat(new[]
                {
                    ("--force", "Make the project even when the folder isn't empty"),
                    ("--dry-run", "Show what would be made, without writing anything"),
                    ("-n, --no-interaction", "Ask nothing: what isn't given takes its default"),
                }));
            }
            o.NewLine();
            o.Comment("  kscript make templates project [bare] copies a template to change it: to _templates/project[-bare] in a");
            o.Comment("  project, or to ~/.kscript/templates/project[-bare] (outside a project, or with --global) for every new project.");
        }

        private static void PrintTemplates(string root, TextWriter output)
        {
            var o = new CliOutput(output);
            o.Heading("Usage:");
            o.Line("  " + Command(o.Style, "kscript make <type> <name> [--key value …] [--dir <project>] [--force] [--dry-run]"));
            o.Line("  " + Command(o.Style, "kscript make <type> <name>,<name>,…") + o.Style.Gray("   (one file for each name; nothing is made if any is already there)"));
            o.Line("  " + Command(o.Style, "kscript make <type>") + o.Style.Gray("   (at a terminal: asks for the name and options)"));
            o.NewLine();
            o.Heading("Options:");
            var general = new (string, string)[]
            {
                ("--dir <project>", "Make the file in that project (default: the project of the current folder)"),
                ("--force", "Replace a file that already exists"),
                ("--dry-run", "Show what would be made, without writing anything"),
                ("-n, --no-interaction", "Ask nothing; a missing name is an error"),
                ("--list", "Every type's options and examples"),
                ("--list --output json", "The same, as JSON for editors"),
                ("-h, --help", "This list, or one type's help with kscript make <type> --help"),
            };
            var projects = new (string, string)[]
            {
                ("project <folder>", "Start a new web app, with a desktop app unless --no-desktop (--bare for a bare project)"),
                ("auth", "Sign-in pages built from components, routes and a controller. Use --passkeys for passwordless accounts or --api for token routes"),
                ("docker", "Run an existing KScript project in Docker, beside its database"),
                ("deploy", "Deploy an existing KScript project to a server with kscript deploy, beside its database"),
                ("templates [type…]", "Copy the built-in templates to _templates/ to customise them"),
                ("templates project", "Copy the project template to customise new projects (--global for all)"),
            };
            var all = Scaffolder.ListTemplates(root);
            int width = Math.Max(Math.Max(general.Max(g => g.Item1.Length), projects.Max(g => g.Item1.Length)), all.Max(t => t.Type.Length));
            o.Definitions(general, nameWidth: width);
            o.NewLine();
            o.Heading("Projects:");
            o.Definitions(projects, nameWidth: width);
            foreach (var (category, types) in Grouped(all))
            {
                o.NewLine();
                o.Heading(category + ":");
                o.Definitions(types.Select(t =>
                {
                    string source = t.BuiltIn ? "" : t.OverridesBuiltIn ? $"  [{Scaffolder.TemplatesFolder}/{Path.GetFileName(t.FilePath)}, replaces built-in]" : $"  [{Scaffolder.TemplatesFolder}/{Path.GetFileName(t.FilePath)}]";
                    return (t.Type, (t.Description ?? "") + o.Style.Gray(source));
                }), nameWidth: width);
            }
            o.NewLine();
            o.Heading("Examples:");
            foreach (string e in new[]
            {
                "kscript make project my-app --port 3000",
                "kscript make project my-site --no-desktop",
                "kscript make project my-tool --bare",
                "kscript make route users --api",
                "kscript make type Line,Row,Column",
                "kscript make controller people --resource",
                "kscript make component Hero --props title,subtitle",
                "kscript make page about --title \"About us\"",
                "kscript make page \"people/[id]\"",
                "kscript make markdown blog/first-post --layout _layouts/blog.html",
            }) o.Line("  " + o.Style.Gray("$ ") + Command(o.Style, e));
            o.NewLine();
            o.Comment("  kscript make --list shows every type's options and examples; kscript make <type> --help shows one.");
        }
    
        /// <summary>The templates by the command directory's sections; a project's own types go under "Your templates".</summary>
        public static List<(string Category, List<StubInfo> Types)> Grouped(IReadOnlyList<StubInfo> all)
        {
            var groups = new List<(string, List<StubInfo>)>();
            foreach (var t in all)
            {
                string category = t.Category ?? Scaffolder.Categories.FirstOrDefault(c => c.Types.Contains(t.Type, StringComparer.OrdinalIgnoreCase)).Name ?? "Your templates";
                int at = groups.FindIndex(g => g.Item1 == category);
                if (at < 0) groups.Add((category, new List<StubInfo> { t }));
                else groups[at].Item2.Add(t);
            }
            var order = Scaffolder.Categories.Select(c => c.Name).ToList();
            return groups.OrderBy(g => order.IndexOf(g.Item1) is int i && i >= 0 ? i : int.MaxValue).ToList();
        }

        /// <summary>
        /// kscript make --list --output json: every type, in the order and sections --list shows, for an editor's maker
        /// (the VS Code extension's Make view): its name, section, description, usage, examples and options, each
        /// option with whether it is a yes/no flag, as the questions kscript make asks at a terminal decide.
        /// </summary>
        public static System.Text.Json.Nodes.JsonArray DirectoryJson(string root)
        {
            var types = new System.Text.Json.Nodes.JsonArray();
            foreach (var (category, group) in Grouped(Scaffolder.ListTemplates(root)))
            {
                foreach (StubInfo t in group)
                {
                    var options = new System.Text.Json.Nodes.JsonArray();
                    foreach (StubOption option in t.Options)
                    {
                        string key = option.Name.TrimStart('-');
                        // As a JsonNode, so the trim-safe Add is the one called (Native AOT builds refuse the generic one).
                        options.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["name"] = key, ["description"] = option.Description, ["flag"] = MakeWizard.IsFlag(t, key) });
                    }
                    types.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                    {
                        ["type"] = t.Type,
                        ["section"] = category,
                        ["description"] = t.Description,
                        ["usage"] = $"kscript make {t.Type} {t.Usage ?? "<name>"}",
                        ["builtIn"] = t.BuiltIn,
                        ["options"] = options,
                        ["examples"] = new System.Text.Json.Nodes.JsonArray(t.Examples.Select(e => (System.Text.Json.Nodes.JsonNode)e).ToArray()),
                    });
                }
            }
            return types;
        }

        /// <summary>kscript make --list: every type, by section, with its usage, options and examples.</summary>
        private static void PrintDirectory(string root, TextWriter output)
        {
            var o = new CliOutput(output);
            o.Comment("kscript make: every type of file it can make. kscript make <type> --help shows one; kscript make templates");
            o.Comment("copies them to _templates/ to change what they make.");
            foreach (var (category, types) in Grouped(Scaffolder.ListTemplates(root)))
            {
                o.NewLine();
                o.Heading(category);
                o.Line(o.Style.Gray(new string('-', category.Length)));
                foreach (var t in types)
                {
                    o.NewLine();
                    PrintType(t, output, indent: "  ");
                }
            }
        }

        private static void PrintType(StubInfo t, TextWriter output, string indent = "")
        {
            var o = new CliOutput(output);
            if (indent.Length == 0)
            {
                // kscript make <type> --help: laid out like kscript help <command>.
                if (t.Description != null)
                {
                    o.Heading("Description:");
                    o.Line("  " + t.Description);
                    if (!t.BuiltIn) o.Comment($"  From {Scaffolder.TemplatesFolder}/{Path.GetFileName(t.FilePath)}{(t.OverridesBuiltIn ? ", which replaces the built-in template" : "")}.");
                    o.NewLine();
                }
                o.Heading("Usage:");
                o.Line("  " + Command(o.Style, $"kscript make {t.Type} {t.Usage ?? "<name>"}"));
                o.Line("  " + Command(o.Style, $"kscript make {t.Type} <name>,<name>,…") + o.Style.Gray("   (one for each name, with the same options)"));
                o.Line("  " + Command(o.Style, $"kscript make {t.Type}") + o.Style.Gray("   (at a terminal: asks for the name and options)"));
                o.NewLine();
                o.Heading("Options:");
                o.Definitions(t.Options.Select(opt => (opt.Name, opt.Description ?? "")).Concat(new[]
                {
                    ("--dir <project>", "Make the file in that project"),
                    ("--force", "Replace the file if it exists"),
                    ("--dry-run", "Show the file, without writing it"),
                    ("-n, --no-interaction", "Ask nothing; a missing name is an error"),
                }));
                if (t.Examples.Count > 0)
                {
                    o.NewLine();
                    o.Heading("Examples:");
                    foreach (string e in t.Examples) o.Line($"  {o.Style.Gray("$")} {Command(o.Style, e)}");
                }
                return;
            }
            o.Line(indent + Command(o.Style, $"kscript make {t.Type} {t.Usage ?? "<name>"}"));
            if (t.Description != null) o.Line($"{indent}  {t.Description}");
            if (!t.BuiltIn) o.Comment($"{indent}  From {Scaffolder.TemplatesFolder}/{Path.GetFileName(t.FilePath)}{(t.OverridesBuiltIn ? ", which replaces the built-in template" : "")}.");
            if (t.Options.Count > 0)
            {
                int width = t.Options.Max(opt => opt.Name.Length) + 2;
                foreach (var opt in t.Options) o.Line($"{indent}    {o.Style.Cyan(opt.Name)}{new string(' ', width - opt.Name.Length)}{opt.Description}");
            }
            foreach (string e in t.Examples) o.Line($"{indent}  {o.Style.Gray("$")} {Command(o.Style, e)}");
        }
}
}
