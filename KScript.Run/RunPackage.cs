using System.Diagnostics;

using KScript.Metadata;
using KScript.Runtime;

using A = KScript.Metadata.AttributeInfo;
using K = KScript.Metadata.AttributeKind;

namespace KScript.Running
{
    /// <summary>
    /// KScript.Run: run environments (<c>environment local(default) { fn build(setup: Setup) => ... }</c>), the Setup
    /// they fill in, the Provider contract and Host, and <c>@run()</c> for running other programs. The environments,
    /// providers and Setup are KScript; this package declares them and runs them.
    /// </summary>
    public sealed class RunPackage : KScriptPackage
    {
        public override string Name => "KScript.Run";

        public override string Description => "Run environments: where and how a project runs (here, in Docker, as a service), the providers that come with it, deploying, and @run() for other programs.";

        protected override void Register(PackageBuilder p)
        {
            p.Element(new ElementInfo("environment", "Says how the project runs in one place: on this machine or in a container, as a script, a site or a service, with which providers (web servers, databases, mail) and settings. Its `fn build(setup: Setup)` fills in the setup: `environment local(default) { fn build(setup: Setup) => $setup->run(as: site, port: 8080)->provide([MySql]) }`. Keep one per file in the project's environments folder, named for it: kscript, kscript run and kscript <file> pick one by --env, KSCRIPT_ENV or the .env.<name> file that's there.",
                ContentKind.Statements,
                new A("name", K.Text, "The environment's name, as --env and .env.<name> spell it: local, stage, production.", true) { IsName = true },
                new A("extends", K.Text, "An environment this one builds on: its build runs first, on the same setup.") { IsName = true },
                new A("default", K.Bool, "Picked when no --env, KSCRIPT_ENV or .env.<name> file says otherwise."),
                new A("description", K.Text, "What the environment is for, shown on hover."))
            {
                Context = ElementContext.Script,
                Example = "<import package=\"KScript.Run\" />\n<environment name=\"local\" default=\"true\">\n  <fn name=\"build\" params=\"setup: Setup\" value=\"$setup->run(as: site, port: 8080)\" />\n</environment>",
            }, run =>
            {
                Environments.Declare(run);
                return null;
            });

            p.Command("run", "program: string, args?: list, folder?: file_path, variables?: map, input?: string, capture?: bool, allow_failure?: bool",
                "Runs another program and waits for it: @run('git', args: ['status']). Its output goes to the terminal as it runs; capture keeps it instead, in .output (and .errors). "
                + "A program that fails (exit code not 0) stops the script with its output, unless allow_failure. folder: is where it runs (the script's folder by default), variables: adds environment variables, and input: is written to it. "
                + "Returns { code, output, errors }. Not allowed in pages, which can't run programs.",
                KType.Map, Run,
                "<let name=\"result\" value=\"@run('git', args: ['rev-parse', '--short', 'HEAD'], capture)\" />\n<echo>{ $result.output->trim() }</echo>");

            // Setup first: Provider's signature names it. Host extends Provider. A project's copy (kscript publish) replaces
            // Host; Setup and Provider are the package's contract. A Setup is a handle: builds and providers fill in the
            // one they are passed, whether kscript run made it or a script did (Setup(name: 'local', root: ...) in a test).
            p.Source("setup.kscript", Embedded("setup.kscript"), handles: new[] { "Setup" });
            p.Source("provider.kscript", Embedded("provider.kscript"));
            p.Source("host.kscript", Embedded("host.kscript"), replaceable: true);
        }

        /// <summary>A script KScript.Run ships, from its embedded resources.</summary>
        private static string Embedded(string name)
        {
            using Stream stream = typeof(RunPackage).Assembly.GetManifestResourceStream("KScript.Run.Sources." + name)
                ?? throw new InvalidOperationException($"KScript.Run is missing its script {name}.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        /// <summary>@run(program, args:, folder:, variables:, input:, capture, allow_failure).</summary>
        private static object Run(CallContext c)
        {
            c.Host.CheckWrite("@run()");
            string program = c.Str(0);
            if (string.IsNullOrWhiteSpace(program)) throw c.Error("@run() needs the program to run, such as @run('git', args: ['status']).", ErrorTypes.Argument);
            List<string> args = c.Has(1) && c.Arg(1) != null ? c.List(1).Select(Values.ToStr).ToList() : new List<string>();
            string folder = c.Has(2) && c.Arg(2) != null ? c.Host.ResolvePath(c.Str(2), c.Module?.Directory) : c.Module?.Directory ?? c.Host.WorkingDirectory;
            ScriptMap variables = c.Has(3) && c.Arg(3) != null ? c.Map(3) : null;
            string input = c.Has(4) && c.Arg(4) != null ? c.Str(4) : null;
            bool capture = c.Bool(5), allowFailure = c.Bool(6);

            ProgramResult result = Programs.Run(program, args, folder, variables?.ToDictionary(v => v.Key, v => Values.ToStr(v.Value)), input, capture, c.Host.Out, c.Host.Error);
            if (result.Code != 0 && !allowFailure)
            {
                string said = (result.Errors ?? string.Empty).Trim();
                if (said.Length == 0) said = (result.Output ?? string.Empty).Trim();
                throw c.Error($"{program} {string.Join(' ', args)} failed with exit code {result.Code}." + (said.Length > 0 ? "\n" + said : string.Empty)
                    + " Add allow_failure to carry on and read .code instead.", ErrorTypes.IO);
            }
            return new ScriptMap
            {
                ["code"] = (double)result.Code,
                ["output"] = result.Output ?? string.Empty,
                ["errors"] = result.Errors ?? string.Empty,
            };
        }
    }

    /// <summary>What a program said and how it ended.</summary>
    public sealed record ProgramResult(int Code, string Output, string Errors);

    /// <summary>Runs other programs: @run() and the steps and services of environments.</summary>
    public static class Programs
    {
        /// <summary>
        /// Runs <paramref name="program"/> and waits. With <paramref name="capture"/> its output is kept and returned;
        /// without, it goes to <paramref name="output"/> and <paramref name="error"/> as it comes.
        /// </summary>
        public static ProgramResult Run(string program, IEnumerable<string> args, string folder, IReadOnlyDictionary<string, string> variables,
            string input, bool capture, TextWriter output, TextWriter error)
        {
            var start = new ProcessStartInfo(program)
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input != null,
            };
            foreach (string a in args) start.ArgumentList.Add(a);
            if (variables != null)
            {
                foreach (var v in variables) start.Environment[v.Key] = v.Value;
            }
            Process process;
            try
            {
                process = Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new KScriptException($"There is no program '{program}' on this machine. Install it, or check it is on the PATH.", ErrorTypes.FileNotFound);
            }
            using (process)
            {
                var kept = new System.Text.StringBuilder();
                var keptErrors = new System.Text.StringBuilder();
                object gate = new object();
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    lock (gate)
                    {
                        kept.Append(e.Data).Append('\n');
                        if (!capture) output?.WriteLine(e.Data);
                    }
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    lock (gate)
                    {
                        keptErrors.Append(e.Data).Append('\n');
                        if (!capture) error?.WriteLine(e.Data);
                    }
                };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (input != null)
                {
                    process.StandardInput.Write(input);
                    process.StandardInput.Close();
                }
                process.WaitForExit();
                output?.Flush();
                return new ProgramResult(process.ExitCode, kept.ToString(), keptErrors.ToString());
            }
        }

        /// <summary>A command written as one line of text ('kscript db migrate --force'), run by the system's shell.</summary>
        public static ProgramResult RunLine(string line, string folder, IReadOnlyDictionary<string, string> variables, TextWriter output, TextWriter error) =>
            OperatingSystem.IsWindows()
                ? Run("cmd.exe", new[] { "/c", line }, folder, variables, null, capture: false, output, error)
                : Run("/bin/sh", new[] { "-c", line }, folder, variables, null, capture: false, output, error);
    }
}
