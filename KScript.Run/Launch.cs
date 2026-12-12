using KScript.Output;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Running
{
    /// <summary>
    /// What <c>kscript</c>, <c>kscript run</c> and <c>kscript &lt;file&gt;</c> do in a project with environments: pick
    /// one, build it, check its variables, then run the project the way it says. On this machine (Host) the caller
    /// runs the script or the site itself after <see cref="ApplyHere"/>; in a runtime provider (Docker) the provider
    /// does, through <see cref="RunElsewhere"/>.
    /// </summary>
    public sealed class EnvironmentLaunch
    {
        private readonly TextWriter output;
        private readonly TextWriter error;

        private EnvironmentLaunch(BuiltEnvironment built, TextWriter output, TextWriter error)
        {
            Built = built;
            this.output = output;
            this.error = error;
        }

        /// <summary>The environment, built.</summary>
        public BuiltEnvironment Built { get; }

        public string Name => Built.Name;

        /// <summary>script, site or service.</summary>
        public string RunsAs => Values.ToStr(Built["runs_as"] ?? "script");

        /// <summary>The port a site listens on, or null for the project's own (serve.port).</summary>
        public int? Port => Built["port"] is double d ? (int)d : null;

        /// <summary>True to start again when a file changes.</summary>
        public bool Reload => Built["reload"] is true;

        /// <summary>The script the environment names instead of the project's entry, as a full path, or null.</summary>
        public string Entry => Built["entry"] is string entry && entry.Length > 0 ? Path.GetFullPath(Path.Combine(Built.Root, entry)) : null;

        /// <summary>The arguments the entry script gets.</summary>
        public string[] Args => (Built["args"] as List<object> ?? new List<object>()).Select(Values.ToStr).ToArray();

        /// <summary>True when the project runs on this machine, so the caller runs it.</summary>
        public bool Here => Built.RunsIn == null;

        /// <summary>
        /// The environment for the project around <paramref name="folder"/>, built, or null when there is none to use:
        /// no project, no environments, <c>--env none</c>, a config-only environment (kscript.stage.json alone), or
        /// this KScript was started by an environment already. Picking sets KSCRIPT_ENV, so $config reads the
        /// environment's kscript.&lt;name&gt;.json either way. <paramref name="failed"/> is the exit code when it went wrong.
        /// </summary>
        public static EnvironmentLaunch Prepare(string folder, TextWriter output, TextWriter error, out int failed)
        {
            failed = 0;
            if (RunEnvironments.Inside) return null;
            string manifest = ProjectConfig.Find(folder);
            if (manifest == null) return null;
            string root = Path.GetDirectoryName(manifest);
            if (!Directory.Exists(Path.Combine(root, RunEnvironments.Folder))) return null;

            PickedEnvironment picked;
            try
            {
                picked = RunEnvironments.Pick(root, System.Environment.GetEnvironmentVariable("KSCRIPT_ENV"));
            }
            catch (RunEnvironmentException ex)
            {
                new CliOutput(error).Error(ex.Message);
                failed = ExitCodes.Usage;
                return null;
            }
            if (picked.Name == null) return null;
            System.Environment.SetEnvironmentVariable("KSCRIPT_ENV", picked.Name);
            if (picked.Declared == null) return null;
            return Load(root, picked, output, error, out failed);
        }

        /// <summary>Builds the picked environment and checks its variables: null, with <paramref name="failed"/> set, when either goes wrong.</summary>
        private static EnvironmentLaunch Load(string root, PickedEnvironment picked, TextWriter output, TextWriter error, out int failed)
        {
            failed = 0;
            try
            {
                var host = KScriptHost.Console();
                host.WorkingDirectory = root;
                BuiltEnvironment built = Environments.Build(host, root, picked);
                var launch = new EnvironmentLaunch(built, output, error);
                if (launch.MissingVariables() is { Count: > 0 } missing)
                {
                    new CliOutput(error).Error($"{picked.Name} needs {(missing.Count == 1 ? "a variable that isn't" : missing.Count + " variables that aren't")} set: {string.Join(", ", missing)}. "
                        + $"Add {(missing.Count == 1 ? "it" : "them")} to {launch.EnvFileName} or this machine's environment.");
                    failed = ExitCodes.Usage;
                    return null;
                }
                return launch;
            }
            catch (KScriptException ex)
            {
                new CliOutput(error).Error(ex.File != null ? $"{Path.GetRelativePath(root, ex.File).Replace('\\', '/')}: {ex.Message}" : ex.Message);
                failed = 1;
                return null;
            }
        }

        /// <summary>
        /// The environment <c>kscript deploy</c> deploys, built: the one named (or picked by --env), else the one
        /// environment with a deploy provider (->deploy(to:)). Null, with <paramref name="failed"/> set and the reason
        /// written, when there is none, more than one, or it has no deploy provider.
        /// </summary>
        public static EnvironmentLaunch PrepareDeploy(string folder, string named, TextWriter output, TextWriter error, out int failed)
        {
            failed = ExitCodes.Usage;
            var cli = new CliOutput(error);
            string manifest = ProjectConfig.Find(folder);
            if (manifest == null)
            {
                cli.Error("There is no kscript.json here or above, so there is nothing to deploy. kscript deploy runs in a project.");
                return null;
            }
            string root = Path.GetDirectoryName(manifest);
            IReadOnlyList<DeclaredEnvironment> declared = RunEnvironments.Declared(root);
            const string Example = "->deploy(to: Server(host: 'example.com', folder: '/opt/shop'))";
            if (declared.Count == 0)
            {
                cli.Error($"The project has no environments, so kscript deploy doesn't know where it goes. Write one in {RunEnvironments.Folder}/production.kscript whose build says {Example}.");
                return null;
            }

            string asked = !string.IsNullOrWhiteSpace(named) ? named.Trim() : System.Environment.GetEnvironmentVariable("KSCRIPT_ENV");
            PickedEnvironment picked;
            if (!string.IsNullOrWhiteSpace(asked) && asked.Trim() != RunEnvironments.None)
            {
                picked = RunEnvironments.Pick(root, asked);
                if (picked.Declared == null)
                {
                    cli.Error($"There is no {picked.Name} environment in {RunEnvironments.Folder}/. Declared: {string.Join(", ", declared.Select(d => d.Name))}.");
                    return null;
                }
                if (named != null) picked = picked with { Reason = "named on the command line" };
            }
            else
            {
                // The environments that say where they go. Building one runs only its file, so this reads each.
                var deploying = new List<DeclaredEnvironment>();
                foreach (DeclaredEnvironment candidate in declared.Where(d => d.Name != "test"))
                {
                    try
                    {
                        var host = KScriptHost.Console();
                        host.WorkingDirectory = root;
                        if (Environments.Build(host, root, new PickedEnvironment(candidate.Name, "", candidate)).DeploysTo != null) deploying.Add(candidate);
                    }
                    catch (KScriptException)
                    {
                        // A broken environment is reported when it is the one deployed.
                    }
                }
                if (deploying.Count == 0)
                {
                    cli.Error($"No environment says where the project goes. Add {Example} to the build of the one to deploy, such as {RunEnvironments.Folder}/production.kscript.");
                    return null;
                }
                if (deploying.Count > 1)
                {
                    cli.Error($"{string.Join(" and ", deploying.Select(d => d.Name))} each have a deploy provider. Name the one to deploy: kscript deploy {deploying[0].Name}.");
                    return null;
                }
                picked = new PickedEnvironment(deploying[0].Name, "the only environment with a deploy provider", deploying[0]);
            }

            System.Environment.SetEnvironmentVariable("KSCRIPT_ENV", picked.Name);
            EnvironmentLaunch launch = Load(root, picked, output, error, out failed);
            if (launch == null) return null;
            if (launch.Built.DeploysTo == null)
            {
                cli.Error($"{picked.Name} doesn't say where it goes. Add {Example} to its build in {Path.GetRelativePath(root, picked.Declared.Path).Replace('\\', '/')}.");
                failed = ExitCodes.Usage;
                return null;
            }
            return launch;
        }

        /// <summary>
        /// kscript deploy: calls the deploy provider's <paramref name="method"/> (deploy, rollback or upload) with the
        /// setup and <paramref name="args"/>, and returns its exit code. A provider without the method is an error.
        /// </summary>
        public int Deploy(string method, params object[] args)
        {
            Record target = Built.DeploysTo;
            if (method == "deploy")
            {
                // Providers with a deploying(setup) hook get the setup first, to add what the deploy needs (a port,
                // a folder that outlives the deploy) or stop it with an error that says what is missing.
                foreach (Record provider in Built.With("deploying").Where(p => !ReferenceEquals(p, target)))
                {
                    try
                    {
                        Built.Call(provider, "deploying");
                    }
                    catch (KScriptException ex)
                    {
                        new CliOutput(error).Error($"{provider.Type.Name}: {ex.Message}");
                        return ExitCodes.ScriptError;
                    }
                }
            }
            if (!Environments.HasMethod(target, method))
            {
                string signature = method == "upload" ? "fn upload(setup: Setup, from: string, to: string): int" : $"fn {method}(setup: Setup): int";
                new CliOutput(error).Error($"{target.Type.Name} can't {(method == "deploy" ? "deploy" : method == "rollback" ? "roll back" : "upload files")}: it has no {signature}.");
                return ExitCodes.Usage;
            }
            object result = Built.Call(target, method, args);
            return result is double code ? (int)code : 0;
        }

        /// <summary>True when a provider has a serving(setup) hook, run while the site is up.</summary>
        public bool HasServingHooks => Built.With("serving").Any();

        /// <summary>How often the serving hooks run again while the site is up.</summary>
        public static TimeSpan ServingEvery { get; set; } = TimeSpan.FromDays(1);

        /// <summary>
        /// Runs each provider's serving(setup) hook, once the site answers and then every day it stays up: where a
        /// provider looks after the running site, such as getting and renewing its HTTPS certificate. A hook that
        /// fails is written to <paramref name="log"/>; the site keeps running. <paramref name="after"/> runs after
        /// each round (kscript serve looks at the certificate files again).
        /// </summary>
        public async Task RunServingHooksAsync(Func<Task> ready, Action after, TextWriter log, CancellationToken cancel)
        {
            try
            {
                await ready().ConfigureAwait(false);
                while (!cancel.IsCancellationRequested)
                {
                    foreach (Record provider in Built.With("serving"))
                    {
                        try
                        {
                            lock (Built) Built.Call(provider, "serving");
                        }
                        catch (Exception ex) when (ex is KScriptException or IOException)
                        {
                            log.WriteLine($"{provider.Type.Name}->serving() failed: {ex.Message} The site keeps running; it is tried again in {Durations(ServingEvery)}.");
                        }
                    }
                    after?.Invoke();
                    await Task.Delay(ServingEvery, cancel).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The site stopped.
            }
        }

        private static string Durations(TimeSpan every) => every >= TimeSpan.FromDays(1) && every.TotalDays % 1 == 0
            ? $"{every.TotalDays:0} day{(every.TotalDays == 1 ? "" : "s")}" : $"{every.TotalSeconds:0} seconds";

        /// <summary>The first line kscript deploy prints: the environment, why it was picked, and where it goes.</summary>
        public void WriteDeployHeader()
        {
            new CliOutput(error).Label("ENV", CliOutput.InfoCode, $"{Name} · {Built.Reason} → {Built.DeploysTo.Type.Name}");
        }

        /// <summary>kscript deploy --plan: the run plan, then the steps the deploy provider lists with plan(setup).</summary>
        public void WriteDeployPlan(TextWriter writer)
        {
            WritePlan(writer, deploying: true);
        }

        /// <summary>The .env file the environment reads: env(file:) or .env.&lt;name&gt;.</summary>
        public string EnvFileName => Built["env_file"] as string ?? ".env." + Name;

        /// <summary>The variables the environment sets, by name, as text.</summary>
        public Dictionary<string, string> Variables =>
            (Built["variables"] as ScriptMap ?? new ScriptMap()).ToDictionary(v => v.Key, v => Values.ToStr(v.Value), StringComparer.Ordinal);

        /// <summary>The required variables that nothing sets: not the machine, .env, its .env file, or ->env(set:).</summary>
        public List<string> MissingVariables()
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in new[] { ".env", EnvFileName }.Distinct())
            {
                string path = Path.Combine(Built.Root, file);
                if (File.Exists(path)) foreach (var pair in DotEnv.Parse(File.ReadAllText(path))) known.Add(pair.Key);
            }
            known.UnionWith(Variables.Keys);
            return (Built["required"] as List<object> ?? new List<object>()).Select(Values.ToStr)
                .Where(name => !known.Contains(name) && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(name))).ToList();
        }

        /// <summary>The settings providers and ->config() gave, as the JSON the config loader lays over kscript.&lt;name&gt;.json.</summary>
        public string SettingsJson => Values.ToJson(Built["settings"] ?? new ScriptMap());

        /// <summary>The first line kscript prints, on stderr so a script's own output stays clean: which environment, and why.</summary>
        public void WriteHeader()
        {
            var cli = new CliOutput(error);
            cli.Label("ENV", CliOutput.InfoCode, $"{Name} · {Built.Reason}");
        }

        /// <summary>What running would do, step by step, without doing any of it: kscript run --plan.</summary>
        public void WritePlan(TextWriter writer, bool deploying = false)
        {
            var cli = new CliOutput(writer);
            cli.Label("ENV", CliOutput.InfoCode, $"{Name} · {Built.Reason}");
            cli.Line();
            int step = 0;
            void Step(string what, string detail) => cli.Line($"  {++step,2}  {what,-10} {detail}");
            List<object> required = Built["required"] as List<object> ?? new List<object>();
            if (required.Count > 0) Step("Check", "variables " + string.Join(", ", required.Select(Values.ToStr)));
            string runtime = Built.RunsIn?.Type.Name ?? "Host";
            Step("Runs in", runtime == "Host" ? "this machine" : runtime);
            foreach (Record provider in Built.Providers) Step("Provider", provider.Type.Name);
            foreach (object service in Built["services"] as List<object> ?? new List<object>())
            {
                if (service is not ScriptMap s) continue;
                string what = s.GetValueOrDefault("image") is string image ? image : s.GetValueOrDefault("package") is string package ? "package " + package : "a process";
                string ports = s.GetValueOrDefault("ports") is List<object> { Count: > 0 } list ? " · port " + string.Join(", ", list.Select(Values.ToStr)) + (s.GetValueOrDefault("public") is true ? ", public" : string.Empty) : string.Empty;
                Step("Service", $"{Values.ToStr(s.GetValueOrDefault("name"))} ({what}){ports}{(Here ? " · expected to be running already" : string.Empty)}");
            }
            foreach (object before in Built["before"] as List<object> ?? new List<object>()) Step("Before", Values.Unwrap(before) is ICallable ? "a function" : Values.ToStr(before));
            string start = RunsAs switch
            {
                "site" => "kscript serve" + (Port is int port ? $" on port {port}" : string.Empty) + (Reload ? ", reloading on save" : string.Empty),
                "service" => $"service {Values.ToStr(Built["service_name"] ?? Name)} (restart: {Values.ToStr(Built["restart"])})",
                _ => (Entry != null ? Path.GetRelativePath(Built.Root, Entry).Replace('\\', '/') : "the entry script") + (Args.Length > 0 ? " " + string.Join(' ', Args) : string.Empty),
            };
            Step("Start", start);
            foreach (object after in Built["after"] as List<object> ?? new List<object>()) Step("After", Values.Unwrap(after) is ICallable ? "a function" : Values.ToStr(after));
            if (Built["health"] is ScriptMap health)
                Step("Check", $"GET {Values.ToStr(health.GetValueOrDefault("path"))} every {Values.ToStr(health.GetValueOrDefault("every"))}");
            if (Built["settings"] is ScriptMap { Count: > 0 } settings)
                Step("Settings", string.Join(", ", settings.Keys) + " (laid over kscript." + Name + ".json)");
            if (deploying)
            {
                DescribeDeployment();
                return;
            }
            cli.Line();
            cli.Line($"  Run it with kscript run{(System.Environment.GetEnvironmentVariable("KSCRIPT_ENV") == Name && Built.Reason.StartsWith("asked", StringComparison.Ordinal) ? " --env " + Name : string.Empty)}.");

            void DescribeDeployment()
            {
                Record target = Built.DeploysTo;
                if (Environments.HasMethod(target, "plan") && Built.Call(target, "plan") is List<object> steps)
                    foreach (object deployStep in steps) Step("Deploy", Values.ToStr(deployStep));
                else Step("Deploy", target.Type.Name);
                cli.Line();
                cli.Line($"  Deploy it with kscript deploy {Name}.");
            }
        }

        /// <summary>Sets this process up as the environment says, for a script or site run here.</summary>
        public void ApplyHere()
        {
            System.Environment.SetEnvironmentVariable("KSCRIPT_ENV", Name);
            System.Environment.SetEnvironmentVariable(RunEnvironments.ConfigVariable, SettingsJson);
            foreach (var v in Variables) System.Environment.SetEnvironmentVariable(v.Key, v.Value);
        }

        /// <summary>Runs the environment's before or after steps here. Returns 0, or the exit code of the step that failed.</summary>
        public int RunSteps(string which)
        {
            foreach (object step in Built[which] as List<object> ?? new List<object>())
            {
                object value = Values.Unwrap(step);
                if (value is ICallable fn)
                {
                    Built.Interpreter.Call(fn, Array.Empty<object>(), null, null, Built.Module);
                    continue;
                }
                string line = Values.ToStr(value);
                ProgramResult result = Programs.RunLine(line, Built.Root, Variables, output, error);
                if (result.Code != 0)
                {
                    new CliOutput(error).Error($"The {which} step '{line}' failed with exit code {result.Code}.");
                    return result.Code;
                }
            }
            return 0;
        }

        /// <summary>
        /// Runs the project in the environment's runtime provider (->run(in: Docker)): <paramref name="script"/> as a
        /// one-off with run_script, or, with no script, the project itself with start. Returns the exit code.
        /// </summary>
        public int RunElsewhere(string script, string[] args)
        {
            Record runtime = Built.RunsIn;
            string method = script == null ? "start" : "run_script";
            if (!Environments.HasMethod(runtime, method))
            {
                new CliOutput(error).Error(script == null
                    ? $"{runtime.Type.Name} can't start the project: it has no fn start(setup: Setup)."
                    : $"{runtime.Type.Name} can't run {Path.GetFileName(script)}: it has no fn run_script(setup: Setup, script: string, args: list).");
                return ExitCodes.Usage;
            }
            object result = script == null
                ? Built.Call(runtime, method)
                : Built.Call(runtime, method, Path.GetRelativePath(Built.Root, script).Replace('\\', '/'), args.Cast<object>().ToList());
            return result is double code ? (int)code : 0;
        }
    }
}
