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

        /// <summary>The .env file the environment reads: env(file:) or .env.&lt;name&gt;.</summary>
        public string EnvFileName => Built["env_file"] as string ?? ".env." + Name;

        /// <summary>The variables the environment sets, by name, as text.</summary>
        public Dictionary<string, string> Variables =>
            (Built["variables"] as Dictionary<string, object> ?? new Dictionary<string, object>()).ToDictionary(v => v.Key, v => Values.ToStr(v.Value), StringComparer.Ordinal);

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
        public string SettingsJson => Values.ToJson(Built["settings"] ?? new Dictionary<string, object>());

        /// <summary>The first line kscript prints, on stderr so a script's own output stays clean: which environment, and why.</summary>
        public void WriteHeader()
        {
            var cli = new CliOutput(error);
            cli.Label("ENV", CliOutput.InfoCode, $"{Name} · {Built.Reason}");
        }

        /// <summary>What running would do, step by step, without doing any of it: kscript run --plan.</summary>
        public void WritePlan(TextWriter writer)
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
                if (service is not Dictionary<string, object> s) continue;
                string what = s.GetValueOrDefault("image") is string image ? image : s.GetValueOrDefault("package") is string package ? "package " + package : "a process";
                string ports = s.GetValueOrDefault("ports") is List<object> { Count: > 0 } list ? " · port " + string.Join(", ", list.Select(Values.ToStr)) : string.Empty;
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
            if (Built["health"] is Dictionary<string, object> health)
                Step("Check", $"GET {Values.ToStr(health.GetValueOrDefault("path"))} every {Values.ToStr(health.GetValueOrDefault("every"))}");
            if (Built["settings"] is Dictionary<string, object> { Count: > 0 } settings)
                Step("Settings", string.Join(", ", settings.Keys) + " (laid over kscript." + Name + ".json)");
            cli.Line();
            cli.Line($"  Run it with kscript run{(System.Environment.GetEnvironmentVariable("KSCRIPT_ENV") == Name && Built.Reason.StartsWith("asked", StringComparison.Ordinal) ? " --env " + Name : string.Empty)}.");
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
