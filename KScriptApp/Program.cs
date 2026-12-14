using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using KScript.Projects;
using KScript.Runtime;

namespace KScript
{
    class Program
    {
        internal static void ReportUnhandled(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex) ErrorReport.Write(Console.Error, ex);
            // Ends here, with kscript's internal-error code, so the runtime doesn't print its own report after this one
            // (and a supervised site is started again).
            Console.Out.Flush();
            Console.Error.Flush();
            if (EndOnUnhandled) Environment.Exit(ExitCodes.Internal);
        }

        /// <summary>False in tests, which call <see cref="ReportUnhandled"/> directly.</summary>
        internal static bool EndOnUnhandled = true;

        static int Main(string[] args)
        {
            WorkingFolder.Remember();
            // The small process that keeps a production site up: it starts the site and does nothing else.
            if (ServeSupervisor.IsSupervisor(Environment.GetEnvironmentVariable) && ServeSupervisor.Launcher() is var (binary, before))
                return ServeSupervisor.Run(binary, before.Concat(args).ToArray(), Console.Error);
            // An error on a thread of its own (a timer, a background task) ends the process: say why the KScript way.
            AppDomain.CurrentDomain.UnhandledException += ReportUnhandled;
            // A program built by kscript compile runs its own script and nothing else. This check comes first, and
            // Run is never reached, because a compiled program leaves out the assemblies Run uses (the command line,
            // the language server and the packages the script doesn't import).
            var commandLine = new CommandLine();
            if (CompiledApp.IsCompiled) return commandLine.RunCompiledSafely(CompiledApp.FindManifest(), args);
            // A project's kscript.json, KSCRIPT_USE or kscript version use can ask for another version of KScript:
            // that version's kscript runs the command instead.
            if (SwitchVersion(args) is int switched) return switched;
            InstallStrictChecker();
            return commandLine.Run(args);
        }

        /// <summary>
        /// Strict scripts are held to the editor's type checks before they run. Its own method, so a compiled program
        /// never loads KScript.Language.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void InstallStrictChecker() => KScript.Language.Analysis.StrictChecker.Install();

        /// <summary>
        /// Runs the command with another version of KScript when one is asked for. Its own method, so a compiled program,
        /// which leaves KScript.Cli out and returns before this, never loads it when Main is compiled.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int? SwitchVersion(string[] args) => KScript.Updates.VersionSwitch.Run(args, Console.Error);
    }

    /// <summary>The kscript command: runs scripts and dispatches check, fmt, lsp, test, css, serve, docs, app, update, ide and make.</summary>
    internal sealed class CommandLine
    {
        private readonly TextWriter output, error;

        // Read Console.Out and Console.Error when they're used, not when this is made: setting Console.OutputEncoding
        // (Run does) replaces both writers, and colour is only on for the real console writer (CliStyle.Supports).
        public TextWriter Out { get => output ?? Console.Out; init => output = value; }
        public TextWriter Error { get => error ?? Console.Error; init => error = value; }

        /// <summary>Where kscript --debug reads its commands.</summary>
        public TextReader In { get => input ?? Console.In; init => input = value; }
        private readonly TextReader input;

        /// <summary>Where kscript lsp reads and writes the protocol.</summary>
        public Func<Stream> StandardInput { get; init; } = Console.OpenStandardInput;
        public Func<Stream> StandardOutput { get; init; } = Console.OpenStandardOutput;

        /// <summary>Stops kscript serve and running scripts, as Ctrl+C does.</summary>
        public System.Threading.CancellationToken Cancellation { get; init; }

        /// <summary>Shows why a packaged app's script failed, in a window.</summary>
        /// A lambda, not a method group, so KScript.UI only loads when an error is shown (compiled terminal programs leave it out).
        public Action<string, string> ShowError { get; init; } = (title, message) => KScript.UI.DesktopHost.ShowError(title, message);

        /// <summary>The first Ctrl+C stops the work cleanly (finally blocks run); a second one ends the process.</summary>
        /// <summary>
        /// True inside a Docker or Podman container (such as the one the Docker provider starts), where a site serves on
        /// 0.0.0.0 so the host can reach it, and the host, not the container, watches the files.
        /// </summary>
        internal static bool InContainer() => File.Exists("/.dockerenv") || File.Exists("/run/.containerenv");

        internal static bool StopOnFirstCtrlC(System.Threading.CancellationTokenSource cancel)
        {
            if (cancel.IsCancellationRequested) return false;
            cancel.Cancel();
            return true;
        }

        void PrintUsage(TextWriter output) => CliReference.PrintUsage(output, KScript.Updates.SelfUpdater.CurrentVersion);

        /// <summary>
        /// While kscript serve runs, keeps what the project makes from its code (the agent docs and the other
        /// <see cref="KScript.Language.Outputs.ProjectOutputs"/>) up to date as files change. Does nothing when the
        /// project has none turned on. Its own method, so compiled sites (which leave KScript.Language out) never load it.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal void WatchOutputs(string root, System.Threading.CancellationToken stop)
        {
            if (!Directory.Exists(root) || KScript.Language.Outputs.ProjectOutputs.Enabled(root).Count == 0) return;
            var watcher = new KScript.Language.Outputs.ProjectWatcher(root, null, line => Out.WriteLine($"Watch: {line}"));
            _ = watcher.RunAsync(stop);
        }

        /// <summary>The whole command line, for handing it over to the JIT runtime. Null in a compiled program.</summary>
        string[] handoverArgs;

        /// <summary>--jit (true) or --no-jit (false), else null.</summary>
        bool? JitFlag;

        /// <summary>
        /// Runs the whole command on the JIT runtime when this kscript has no JIT compiler and the command should (see
        /// <see cref="KScript.Updates.JitHandover"/>): its exit code, or null to run it here. Its own method, so a
        /// compiled program, which leaves KScript.Cli out and never calls it, never loads it.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        int? HandOver(bool serve, string folder) =>
            KScript.Updates.JitHandover.Run(serve ? KScript.Updates.JitWork.Serve : KScript.Updates.JitWork.Script, JitFlag, folder, handoverArgs, Error);

        /// <summary>
        /// kscript serve [folder] [--port N] [--host H] [--with-docs]: serves KScript pages from a folder. In a project, the
        /// nearest kscript.json gives the defaults (serve.root, serve.port, serve.host, serve.docs); options on the
        /// command line win. --with-docs also serves the docs, with a page about the project, on localhost; compiled
        /// sites (<paramref name="allowDocs"/> false) and the production environment never do.
        /// </summary>
        /// <summary>
        /// The command the supervisor starts the site with: kscript serve with the same options and environment (and
        /// --jit, --no-jit or --stack-trace when given), or a compiled site's own options.
        /// </summary>
        internal string[] ServeChildArgs(string[] serveArgs, bool compiled, string environment)
        {
            var child = new List<string>();
            if (!compiled)
            {
                if (ErrorReport.StackTrace) child.Add("--stack-trace");
                if (JitFlag is bool jit) child.Add(jit ? "--jit" : "--no-jit");
                child.Add("serve");
                child.AddRange(serveArgs);
            }
            else
            {
                // A compiled site's first option is its main page, which the program adds itself.
                child.AddRange(serveArgs.Skip(1));
            }
            if (environment != null) child.AddRange(new[] { "--env", environment });
            return child.ToArray();
        }

        /// <summary>
        /// serve.https with --https, --no-https and --https-port over it: null for plain HTTP only. Without a cert file
        /// HTTPS uses kscript's development certificate for localhost, which production refuses.
        /// </summary>
        /// <summary>
        /// The serving(setup) hooks of the environment being served, when one of its providers has one: kscript serve
        /// runs them once the site answers, and every day after, and waits for certificate files a provider is to
        /// write. A delegate rather than the EnvironmentLaunch, so that serving never loads KScript.Run, which a
        /// compiled site doesn't carry.
        /// </summary>
        Func<Func<System.Threading.Tasks.Task>, Action, TextWriter, System.Threading.CancellationToken, System.Threading.Tasks.Task> servingHooks;

        KScript.Pages.ServeHttps ServeHttpsFor(KScript.Projects.ProjectConfig project, bool? withHttps, int? httpsPort, int plainPort, bool production)
        {
            var settings = project?.Serve.Https ?? new KScript.Projects.HttpsServeSettings();
            if (!(withHttps ?? settings.Enabled)) return null;
            int securePort = httpsPort ?? settings.Port;
            if (securePort != 0 && securePort == plainPort)
                throw new KScript.Pages.HttpsCertificateException($"HTTPS and plain HTTP can't share port {securePort}. Set serve.https.port (or --https-port) to another, such as {KScript.Projects.HttpsServeSettings.DefaultPort}.");
            if (settings.Cert == null)
            {
                if (production)
                    throw new KScript.Pages.HttpsCertificateException("HTTPS in production needs a real certificate: set serve.https.cert and serve.https.key in kscript.json, such as \"cert\": \"/etc/letsencrypt/live/example.com/fullchain.pem\".");
                return new KScript.Pages.ServeHttps(securePort, KScript.Pages.HttpsCertificates.ForDevelopment(
                    Path.Combine(KScript.Runtime.AppFolders.Folder("kscript", "data"), "https"), Out), settings.Redirect);
            }
            string baseFolder = project?.Directory ?? Directory.GetCurrentDirectory();
            string password = null;
            if (settings.PasswordEnv != null)
            {
                password = Environment.GetEnvironmentVariable(settings.PasswordEnv);
                if (password == null)
                    throw new KScript.Pages.HttpsCertificateException($"serve.https.password_env names {settings.PasswordEnv}, but that environment variable isn't set.");
            }
            string certFile = Path.GetFullPath(settings.Cert, baseFolder), keyFile = settings.Key == null ? null : Path.GetFullPath(settings.Key, baseFolder);
            // A provider that looks after the running site (serving hook) may be the one that writes the files, such
            // as one that gets the certificate from Let's Encrypt: until it has, a stand-in answers.
            if (servingHooks != null && password == null)
                return new KScript.Pages.ServeHttps(securePort, KScript.Pages.HttpsCertificates.WhenWritten(certFile, keyFile, Out), settings.Redirect);
            return new KScript.Pages.ServeHttps(securePort, KScript.Pages.HttpsCertificates.FromFiles(certFile, keyFile, password, Out), settings.Redirect);
        }

        /// <summary>Waits until something takes connections on the port on this machine (the site, once it is up).</summary>
        static async System.Threading.Tasks.Task UntilAnswering(int port, System.Threading.CancellationToken cancel)
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    using var client = new System.Net.Sockets.TcpClient();
                    await client.ConnectAsync(System.Net.IPAddress.Loopback, port, cancel).ConfigureAwait(false);
                    return;
                }
                catch (System.Net.Sockets.SocketException)
                {
                    await System.Threading.Tasks.Task.Delay(200, cancel).ConfigureAwait(false);
                }
            }
        }

        /// <summary>What kscript serve works out from its arguments, the project and the environment, and carries from one step to the next.</summary>
        private sealed class ServeRun
        {
            public string Folder;
            public int? Port;
            public string Host;
            public bool? WithDocs;
            public int? DocsPort;
            public bool WithWorker;
            public bool WithScheduler;
            public bool? WithHttps;
            public int? HttpsPort;
            public bool Migrate;
            public bool LiveReload;
            public KScript.Projects.ProjectConfig Project;
            public string Root;
            public string Env;
            public bool InDocker;
            public bool Production;
            public KScript.Pages.ServeHttps Https;
        }

        /// <summary>The docs, worker and scheduler that run beside the site, and the way to stop them.</summary>
        private sealed class ServeCompanions : IDisposable
        {
            public System.Threading.Tasks.Task Docs = System.Threading.Tasks.Task.CompletedTask;
            public System.Threading.Tasks.Task Worker = System.Threading.Tasks.Task.CompletedTask;
            public System.Threading.Tasks.Task Scheduler = System.Threading.Tasks.Task.CompletedTask;
            public System.Threading.CancellationTokenSource StopDocs;
            public System.Threading.CancellationTokenSource StopWorker;

            public void Stop()
            {
                StopDocs.Cancel();
                Docs.GetAwaiter().GetResult();
                StopWorker.Cancel();
                Worker.GetAwaiter().GetResult();
                Scheduler.GetAwaiter().GetResult();
            }

            public void Dispose()
            {
                StopWorker.Dispose();
                StopDocs.Dispose();
            }
        }

        int Serve(string[] args, bool allowDocs = true, bool watch = true)
        {
            var o = new ServeRun
            {
                Migrate = watch && Environment.GetEnvironmentVariable(KScript.Runtime.EnvironmentVariables.ServeMigrate) == "1",
                LiveReload = Environment.GetEnvironmentVariable(KScript.Runtime.EnvironmentVariables.LiveReload) != "0",
            };
            if (ParseServeArgs(args, o, watch) is int badArgs) return badArgs;
            if (LoadServeProject(o) is int badProject) return badProject;

            o.Root = o.Project?.Directory ?? Path.GetFullPath(o.Folder ?? ".");
            o.Env = o.Project?.ConfigOptions(EnvironmentName).Environment ?? EnvironmentName ?? Environment.GetEnvironmentVariable("KSCRIPT_ENV");
            o.InDocker = InContainer();

            // In production the site runs in a child process that is started again if it crashes (serve.restart).
            o.Production = string.Equals(o.Env, "production", StringComparison.OrdinalIgnoreCase);
            if (ServeSupervisor.Wanted(o.Project?.Serve.Restart, o.Production, Environment.GetEnvironmentVariable)
                && ServeSupervisor.Launcher() is { } launcher)
            {
                WriteProjectWarnings(o.Project);
                return ServeSupervisor.Become(launcher, ServeChildArgs(args, compiled: !watch, o.Env), Error);
            }
            if (ServeSupervisor.IsRestart(Environment.GetEnvironmentVariable)) o.Migrate = false;

            // The release kscript has no JIT compiler, so it hands the server to the JIT runtime, which says the rest.
            if (watch && handoverArgs != null && HandOver(serve: true, o.Root) is int handedOver) return handedOver;

            WriteProjectWarnings(o.Project);
            ApplyProjectServeSettings(o);
            if (CheckServeAddress(o) is int badAddress) return badAddress;

            foreach (string warning in ServeWarnings.For(o.Host, o.Env, o.InDocker, Environment.GetEnvironmentVariable)) Error.WriteLine(warning);

            if (o.Migrate)
            {
                int code = RunStartupMigrations(o.Root, o.Env);
                if (code != ExitCodes.Ok) return code;
            }

            using ServeCompanions companions = StartServeCompanions(o, allowDocs);
            if (TryServeHttps(o) is int badHttps) return badHttps;
            using var certificates = o.Https?.Certificates;

            using var watching = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            if (servingHooks != null)
            {
                int answersOn = o.Port ?? 8080;
                _ = servingHooks(() => UntilAnswering(answersOn, watching.Token), () => certificates?.Recheck(), Out, watching.Token);
            }
            return RunServer(o, watch, companions, watching);
        }

        private void WriteProjectWarnings(KScript.Projects.ProjectConfig project)
        {
            if (project != null)
                foreach (string warning in project.Warnings) Error.WriteLine($"{project.FilePath}: {warning}");
        }

        /// <summary>Reads the options of kscript serve into <paramref name="o"/>. Returns the exit code when one won't do.</summary>
        private int? ParseServeArgs(string[] args, ServeRun o, bool watch)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (ParseServeArg(args, ref i, o, watch) is int bad) return bad;
            }
            return null;
        }

        private int? ParseServeArg(string[] args, ref int i, ServeRun o, bool watch)
        {
            if (TryServeSwitch(args[i], o, watch, out int? failure)) return failure;
            switch (args[i])
            {
                case "--port":
                case "-p":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out int p))
                    {
                        Error.WriteLine("--port needs a number, e.g. --port 8080");
                        return ExitCodes.Usage;
                    }
                    o.Port = p;
                    return null;
                case "--host":
                    if (i + 1 >= args.Length)
                    {
                        Error.WriteLine("--host needs a value, e.g. --host 0.0.0.0");
                        return ExitCodes.Usage;
                    }
                    o.Host = args[++i];
                    return null;
                case "--https-port":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out int hp) || hp < 0 || hp > 65535)
                    {
                        Error.WriteLine("--https-port needs a number, e.g. --https-port 8443");
                        return ExitCodes.Usage;
                    }
                    o.HttpsPort = hp;
                    o.WithHttps ??= true;
                    return null;
                case "--docs-port":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out int dp) || dp < 1 || dp > 65535)
                    {
                        Error.WriteLine("--docs-port needs a number, e.g. --docs-port 4180");
                        return ExitCodes.Usage;
                    }
                    o.DocsPort = dp;
                    o.WithDocs ??= true;
                    return null;
                default:
                    if (args[i].StartsWith("-", StringComparison.Ordinal) && args[i].Length > 1)
                    {
                        Error.WriteLine(CliReference.UnknownOption("serve", args[i]));
                        return ExitCodes.Usage;
                    }
                    o.Folder = args[i];
                    return null;
            }
        }

        /// <summary>The options that take no value. True when <paramref name="arg"/> is one; <paramref name="failure"/> is then the exit code if it won't do.</summary>
        private bool TryServeSwitch(string arg, ServeRun o, bool watch, out int? failure)
        {
            failure = null;
            switch (arg)
            {
                case "--with-docs": o.WithDocs = true; return true;
                case "--no-docs": o.WithDocs = false; return true;
                case "--https":
                case "--no-https":
                    o.WithHttps = arg == "--https";
                    return true;
                case "--with-worker": o.WithWorker = true; return true;
                case "--with-scheduler": o.WithScheduler = true; return true;
                case "--no-reload": o.LiveReload = false; return true;
                case "--migrate":
                    if (!watch)
                    {
                        Error.WriteLine("Apply migrations with kscript db migrate before starting a compiled site.");
                        failure = ExitCodes.Usage;
                        return true;
                    }
                    o.Migrate = true;
                    return true;
                case "--docker":
                case "--no-docker":
                    // Retired with serve.docker: Docker is a run environment's runtime, not a way to serve.
                    Error.WriteLine($"kscript serve {arg} was retired. Run the project in Docker with kscript run --env docker (kscript make docker adds environments/docker.kscript); kscript serve always serves here.");
                    failure = ExitCodes.Usage;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Finds the project around the folder. Returns the exit code when its kscript.json is wrong in a way that matters.</summary>
        private int? LoadServeProject(ServeRun o)
        {
            try
            {
                o.Project = KScript.Projects.ProjectConfig.FindAndLoad(o.Folder ?? ".");
            }
            catch (KScript.Projects.ProjectConfigException ex)
            {
                ErrorReport.Write(Error, ex);
                return ExitCodes.Usage;
            }

            // A setting that is wrong in a way that matters (an unknown time zone, cookies for every site) stops the
            // server, as it fails kscript check, instead of serving with it.
            var project = o.Project;
            if (project != null && project.Errors.Count > 0)
            {
                foreach (string warning in project.Warnings) Error.WriteLine($"{project.FilePath}: {warning}");
                foreach (string problem in project.Errors) Error.WriteLine($"{project.FilePath}: {problem}");
                return ExitCodes.Usage;
            }
            return null;
        }

        /// <summary>`kscript serve` (or `kscript serve &lt;project folder&gt;`) serves the project's site root, with its port, host and docs settings.</summary>
        private static void ApplyProjectServeSettings(ServeRun o)
        {
            var project = o.Project;
            if (project == null) return;
            // A folder inside the project is served as given, with the project's port and host.
            string given = o.Folder == null ? null : Path.GetFullPath(o.Folder);
            if (given == null || string.Equals(given.TrimEnd(Path.DirectorySeparatorChar), project.Directory, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                o.Folder = project.SiteRoot;
            o.Port ??= project.Serve.Port;
            o.Host ??= project.Serve.Host;
            o.DocsPort ??= project.Serve.DocsPort;
            o.WithDocs ??= project.Serve.Docs;
        }

        /// <summary>
        /// Checked here, for --port/--host and kscript.json alike, so a wrong value is explained before anything starts.
        /// (--port 0 is allowed: the system picks a free port.)
        /// </summary>
        private int? CheckServeAddress(ServeRun o)
        {
            if (o.Port is int wrongPort && (wrongPort < 0 || wrongPort > 65535))
            {
                Error.WriteLine($"{wrongPort} isn't a port. Use a number from 1 to 65535, e.g. --port 8080");
                return ExitCodes.Usage;
            }
            string host = o.Host;
            if (host != null && host != "localhost" && host != "*" && !System.Net.IPAddress.TryParse(host, out _))
            {
                Error.WriteLine($"'{host}' isn't an address this computer can listen on. Use localhost, an IP address such as 127.0.0.1, or 0.0.0.0 for every network, e.g. --host 0.0.0.0");
                return ExitCodes.Usage;
            }
            return null;
        }

        /// <summary>Starts the docs, worker and scheduler that were asked for.</summary>
        private ServeCompanions StartServeCompanions(ServeRun o, bool allowDocs)
        {
            var companions = new ServeCompanions
            {
                StopDocs = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation),
                StopWorker = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation),
            };
            // The docs (which run examples) are for working on the site: never for a compiled program or in production.
            if (o.WithDocs == true)
            {
                if (!allowDocs)
                    o.WithDocs = false;
                else if (o.Production)
                    Error.WriteLine("Docs: not served in the production environment.");
                else if (Directory.Exists(o.Folder ?? "."))
                    companions.Docs = ServeDocs(o.Folder ?? ".", o.Project, o.DocsPort, o.Port ?? 8080, companions.StopDocs.Token);
            }

            // A worker in the server's process runs the jobs routes dispatch, even on the memory connection.
            if (o.WithWorker && allowDocs)
                companions.Worker = StartWorker(o.Project?.Directory ?? Path.GetFullPath(o.Folder ?? "."), companions.StopWorker.Token);

            // The scheduler runs the schedule file's due tasks at the start of every minute while the server runs.
            if (o.WithScheduler && allowDocs)
                companions.Scheduler = StartScheduler(o.Project?.Directory ?? Path.GetFullPath(o.Folder ?? "."), companions.StopWorker.Token);
            return companions;
        }

        /// <summary>Works out the HTTPS to serve. Returns the exit code when its certificate won't do.</summary>
        private int? TryServeHttps(ServeRun o)
        {
            try
            {
                o.Https = ServeHttpsFor(o.Project, o.WithHttps, o.HttpsPort, o.Port ?? 8080, o.Production);
                return null;
            }
            catch (KScript.Pages.HttpsCertificateException ex)
            {
                Error.WriteLine(ex.Message);
                return ExitCodes.Usage;
            }
        }

        private int RunServer(ServeRun o, bool watch, ServeCompanions companions, System.Threading.CancellationTokenSource watching)
        {
            // Asynchronous servers run best with the runtime's CPU-aware minimum.
            // Only allow extra workers while scripts are actually blocking on I/O.
            using var workers = o.Production && Environment.Is64BitProcess ? ServeLoad.AllowBlockingWorkers(48) : null;
            try
            {
                // A production site serves a release that is never edited where it runs (and is often read-only
                // to the site's own user), so it keeps no agent docs or other outputs up to date.
                if (watch && !o.InDocker && !o.Production) WatchOutputs(o.Root, watching.Token);
                return KScript.Http.HttpServer.RunAsync(o.Folder ?? ".", o.Project, o.Port ?? 8080, o.Host ?? "localhost", Out, Cancellation,
                    liveReload: watch && o.LiveReload && !o.Production, production: o.Production, environment: o.Env, https: o.Https).GetAwaiter().GetResult();
            }
            catch (DirectoryNotFoundException ex)
            {
                ErrorReport.Write(Error, ex);
                return ExitCodes.Usage;
            }
            catch (FileNotFoundException ex)
            {
                ErrorReport.Write(Error, ex);
                return ExitCodes.Usage;
            }
            catch (IOException ex)
            {
                ErrorReport.Write(Error, "Could not start the server.", ex);
                return 1;
            }
            finally
            {
                companions.Stop();
                watching.Cancel();
            }
        }

        /// <summary>The worker for kscript serve --with-worker, on its own thread until the server stops.</summary>
        System.Threading.Tasks.Task StartWorker(string directory, System.Threading.CancellationToken stop) =>
            System.Threading.Tasks.Task.Factory.StartNew(() =>
            {
                int code = KScript.Queueing.QueueCommand.RunWorker(Array.Empty<string>(), Out, Error, stop, directory, EnvironmentName);
                if (code != 0) Error.WriteLine("Worker: stopped.");
            }, System.Threading.Tasks.TaskCreationOptions.LongRunning);

        /// <summary>The scheduler for kscript serve --with-scheduler, on its own thread until the server stops.</summary>
        System.Threading.Tasks.Task StartScheduler(string directory, System.Threading.CancellationToken stop) =>
            System.Threading.Tasks.Task.Factory.StartNew(
                () => KScript.Queueing.ScheduleCommand.RunBeside(directory, EnvironmentName, Out, Error, stop),
                System.Threading.Tasks.TaskCreationOptions.LongRunning);

        /// <summary>
        /// Starts the docs for kscript serve --with-docs. A method of its own, so serving a compiled site (whose program
        /// leaves KScript.Docs out) never loads that assembly.
        /// </summary>
        // Compiled sites do not bundle KScript.Cli. The server can run without resolving it.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        int RunStartupMigrations(string root, string environment) =>
            KScript.Databases.DbCommand.Run(new[] { "migrate", "--force" }, Out, Error,
                workingDirectory: root, environment: environment, startup: true);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        System.Threading.Tasks.Task ServeDocs(string folder, KScript.Projects.ProjectConfig project, int? docsPort, int sitePort, System.Threading.CancellationToken stop) =>
            KScript.Docs.DocsCommand.ServeProjectAsync(folder, project, docsPort, sitePort, Out, Error, stop);

        /// <summary>The environment from --env, also set as KSCRIPT_ENV so pages and child scripts see it.</summary>
        string EnvironmentName;

        /// <summary>The options every command takes, read from the command line in one pass.</summary>
        /// <param name="Breaks">--break values, for kscript --debug: lines of the script, or file:line.</param>
        /// <param name="Timings">--timings: time the command and show where the time went.</param>
        /// <param name="TimingsFile">--timings file.json: also save the timings to this file.</param>
        /// <param name="Jit">--jit (true) or --no-jit (false), for kscript serve and scripts; null when neither is given.</param>
        internal sealed record GlobalOptions(string[] Rest, bool StackTrace, bool? Ansi, string Environment, bool Debug = false, IReadOnlyList<string> Breaks = null, bool Timings = false, string TimingsFile = null, bool? Jit = null);

        /// <summary>
        /// Takes --env name, --ansi, --no-ansi, --stack-trace, --timings [file.json], --debug, --break line, --jit and --no-jit out of the arguments. After one
        /// of kscript's own commands they are read anywhere; for a script (kscript app.kscript, or kscript run
        /// app.kscript) only before the script, because what follows it is the script's own arguments. --debug and
        /// --break run a script in the debugger, so they go with a script only.
        /// </summary>
        internal static GlobalOptions TakeGlobalOptions(string[] args)
        {
            var rest = new List<string>(args.Length);
            var breaks = new List<string>();
            bool stackTrace = false, debug = false, timings = false;
            string timingsFile = null;
            bool? ansi = null, jit = null;
            string environment = null;
            string ownCommand = null;
            bool open = true, command = false, run = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (open)
                {
                    if (TryReadDebugOptions(a, ref i)) continue;
                    if (a == "--ansi" || a == "--no-ansi") { ansi = a == "--ansi"; continue; }
                    if (a == "--jit" || a == "--no-jit") { jit = a == "--jit"; continue; }
                    if (TryReadRunOptions(a, ref i)) continue;
                    TrackCommand(ref ownCommand, ref open, ref command, ref run, a);
                }
                rest.Add(a);
            }
            if (debug && ownCommand != null)
            {
                // --debug used to show the stack trace behind an error; it now runs a script in the debugger.
                throw new ArgumentException($"--debug runs a script in the debugger, so it goes with kscript run or a script, not kscript {ownCommand}. "
                    + "For every call behind an error, --debug was renamed to --stack-trace.");
            }
            if (jit != null && ownCommand != null && ownCommand != "serve")
                throw new ArgumentException($"--{(jit == true ? "" : "no-")}jit goes with kscript serve or a script, not kscript {ownCommand}.");
            return new GlobalOptions(rest.ToArray(), stackTrace, ansi, environment, debug, breaks, timings, timingsFile, jit);

            bool TryReadRunOptions(string a, ref int i)
            {
                if (a == "--env" || a.StartsWith("--env=", StringComparison.Ordinal))
                {
                    string value = a == "--env" ? (i + 1 < args.Length ? args[++i] : null) : a.Substring(6);
                    if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("--env needs a name, e.g. --env staging");
                    environment = value;
                    return true;
                }
                if (!command && (a is "-r" or "--run" or "-"))
                {
                    // kscript -r 'code' and kscript - (code on stdin): what follows is the code and its arguments.
                    rest.Add(a);
                    if (a != "-" && i + 1 < args.Length) rest.Add(args[++i]);
                    open = false;
                    return true;
                }

                return false;
            }

            bool TryReadDebugOptions(string a, ref int i)
            {
                if (a == "--stack-trace") { stackTrace = true; return true; }
                if (a == "--debug") { debug = true; return true; }
                if (a == "--timings" || a.StartsWith("--timings=", StringComparison.Ordinal))
                {
                    // The file is optional: the next word is it only when it is a .json file (a script never is).
                    string value = a != "--timings" ? a.Substring(10)
                        : i + 1 < args.Length && args[i + 1].EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? args[++i] : null;
                    if (value != null && KScript.Runtime.Timing.TimingReport.FormatOf(value, out string problem) == null) throw new ArgumentException(problem);
                    timings = true;
                    timingsFile = value;
                    return true;
                }
                if (a == "--break" || a.StartsWith("--break=", StringComparison.Ordinal))
                {
                    string value = a == "--break" ? (i + 1 < args.Length ? args[++i] : null) : a.Substring(8);
                    if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("--break needs a line, e.g. --break 12, or file:line, e.g. --break lib/cart.kscript:4");
                    breaks.Add(value);
                    debug = true;
                    return true;
                }

                return false;
            }
        }

        private static void TrackCommand(ref string ownCommand, ref bool open, ref bool command, ref bool run, string a)
        {
            if (!a.StartsWith("-", StringComparison.Ordinal))
            {
                if (run) open = false;
                else if (!command)
                {
                    command = true;
                    if (a == "run") run = true;
                    else if (a is "help" or "lsp" or "debug" or "mcp" || a.StartsWith("make:", StringComparison.Ordinal)) ownCommand = a;
                    // Script paths start the script's own arguments without loading the help catalog.
                    else if (KScript.Syntax.Markup.ScriptFiles.IsScript(a) || CliReference.Find(a) == null) open = false;
                    else ownCommand = a;
                }
            }
        }

        /// <summary>kscript openapi [folder] [--output json|yaml] [--out file]: the OpenAPI document made from a site's routes.</summary>
        int OpenApi(string[] args)
        {
            string output = null, folder = null;
            bool? yaml = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (CliFlags.Retired("openapi", args[i]) is string renamed)
                {
                    Error.WriteLine(renamed);
                    return ExitCodes.Usage;
                }
                switch (args[i])
                {
                    case "--output":
                        if (i + 1 >= args.Length || args[i + 1] is not ("json" or "yaml"))
                        {
                            Error.WriteLine("--output needs json or yaml, e.g. --output yaml");
                            return ExitCodes.Usage;
                        }
                        yaml = args[++i] == "yaml";
                        break;
                    case "--out":
                    case "-o":
                        if (i + 1 >= args.Length)
                        {
                            Error.WriteLine("--out needs a file name.");
                            return ExitCodes.Usage;
                        }
                        output = args[++i];
                        break;
                    default:
                        if (args[i].StartsWith("-", StringComparison.Ordinal))
                        {
                            Error.WriteLine(CliReference.UnknownOption("openapi", args[i]));
                            return ExitCodes.Usage;
                        }
                        folder = args[i];
                        break;
                }
            }
            if (output != null && Path.GetDirectoryName(Path.GetFullPath(output)) is string outFolder && !Directory.Exists(outFolder))
            {
                Error.WriteLine($"Could not write {output}: there is no folder at '{outFolder}'.");
                return ExitCodes.Usage;
            }
            yaml ??= output != null && (output.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || output.EndsWith(".yml", StringComparison.OrdinalIgnoreCase));
            if (!TryFindSite(ref folder, out KScript.Projects.ProjectConfig project)) return ExitCodes.Usage;
            return KScript.Http.HttpServer.WriteOpenApi(folder ?? ".", project, yaml.Value, output, Out, Error);
        }

        /// <summary>The site folder for a command given an optional folder: the project's site root when it names the project.</summary>
        bool TryFindSite(ref string folder, out KScript.Projects.ProjectConfig project)
        {
            project = null;
            try
            {
                project = KScript.Projects.ProjectConfig.FindAndLoad(folder ?? ".");
            }
            catch (KScript.Projects.ProjectConfigException ex)
            {
                ErrorReport.Write(Error, ex);
                return false;
            }
            string given = folder == null ? null : Path.GetFullPath(folder);
            if (project != null && (given == null || string.Equals(given.TrimEnd(Path.DirectorySeparatorChar), project.Directory, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)))
                folder = project.SiteRoot;
            if (!Directory.Exists(folder ?? "."))
            {
                Error.WriteLine($"Site folder not found: {folder}");
                return false;
            }
            return true;
        }

        /// <summary>kscript routes [folder]: the route table of a site (the project's site root by default).</summary>
        int Routes(string[] args)
        {
            string folder = null;
            string format = "text";
            bool verbose = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is "-v" or "--verbose") verbose = true;
                else if (args[i] == "--output" || args[i].StartsWith("--output=", StringComparison.Ordinal))
                    format = args[i] == "--output" ? (++i < args.Length ? args[i] : null) : args[i][9..];
                else if (!args[i].StartsWith("-", StringComparison.Ordinal)) folder ??= args[i];
                else
                {
                    Error.WriteLine(CliReference.UnknownOption("routes", args[i]));
                    return ExitCodes.Usage;
                }
            }
            if (format is not ("text" or "json"))
            {
                Error.WriteLine("kscript routes --output needs text or json.");
                return ExitCodes.Usage;
            }
            KScript.Projects.ProjectConfig project;
            try
            {
                project = KScript.Projects.ProjectConfig.FindAndLoad(folder ?? ".");
            }
            catch (KScript.Projects.ProjectConfigException ex)
            {
                ErrorReport.Write(Error, ex);
                return ExitCodes.Usage;
            }
            string given = folder == null ? null : Path.GetFullPath(folder);
            if (project != null && (given == null || string.Equals(given.TrimEnd(Path.DirectorySeparatorChar), project.Directory, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)))
                folder = project.SiteRoot;
            if (!Directory.Exists(folder ?? "."))
            {
                Error.WriteLine($"Site folder not found: {folder}");
                return ExitCodes.Usage;
            }
            return KScript.Http.HttpServer.ListRoutes(folder ?? ".", project, Out, Error, verbose, json: format == "json");
        }

        /// <summary>
        /// Adds the outputs that live outside KScript.Language (the project's docs, and the KScript docs for coding
        /// agents) to ProjectOutputs. Its own method, so compiled programs, which never call <see cref="Run"/> and leave
        /// KScript.Docs out, never load it.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void AddProjectOutputs()
        {
            KScript.Language.Outputs.ProjectOutputs.Add(new KScript.Docs.ProjectDocsOutput());
            KScript.Language.Agents.AgentDocs.KScriptDocs = KScript.Docs.KScriptDocsFolder.Write;
        }

        /// <summary>
        /// Runs a kscript command. Whatever goes wrong is shown as a KScript error, never as a .NET exception:
        /// --stack-trace (anywhere before the script, or KSCRIPT_STACK_TRACE=1) adds the .NET details.
        /// </summary>
        public int Run(string[] args)
        {
            handoverArgs = args;
            // @check_script() in tests asks the same checker kscript check uses.
            KScript.Testing.ScriptChecks.Checker = KScript.LanguageServer.ProjectChecker.ProblemsAsValues;
            GlobalOptions options;
            try
            {
                options = TakeGlobalOptions(args);
            }
            catch (ArgumentException ex)
            {
                ErrorReport.Write(Error, ex);
                return ExitCodes.Usage;
            }
            if (options.StackTrace) ErrorReport.StackTrace = true;
            JitFlag = options.Jit;
            KScript.Runtime.Timing.TimingRecorder timings = options.Timings ? StartTimings() : null;
            try
            {
                return RunCommand(options);
            }
            catch (Exception ex)
            {
                Out.Flush();
                ErrorReport.Write(Error, ex);
                return ErrorReport.ToKScript(ex).Type == ErrorReport.InternalType ? ExitCodes.Internal : ExitCodes.Failed;
            }
            finally
            {
                if (timings != null) FinishTimings(timings, options.TimingsFile, args);
            }
        }

        /// <summary>
        /// kscript --timings: turns the recorder on for this command. Time is counted from when the process started, so
        /// the time .NET took to start kscript shows as the first phase.
        /// </summary>
        static KScript.Runtime.Timing.TimingRecorder StartTimings()
        {
            DateTime? started = ProcessStarted(() => System.Diagnostics.Process.GetCurrentProcess().StartTime);
            var recorder = new KScript.Runtime.Timing.TimingRecorder(started);
            KScript.Runtime.Timing.TimingReport.KScriptVersion = KScript.Updates.SelfUpdater.CurrentVersion;
            KScript.Runtime.Timing.Timings.Recorder = recorder;
            return recorder;
        }

        /// <summary>
        /// When the process started, moved later by the time reading it took, or null when the system doesn't say.
        /// Process.StartTime is local time, and the first local time loads the time zone (about 6 ms on macOS): only
        /// --timings does that, so it isn't counted as part of starting kscript.
        /// </summary>
        internal static DateTime? ProcessStarted(Func<DateTime> readStart)
        {
            DateTime before = DateTime.UtcNow;
            try
            {
                DateTime started = readStart().ToUniversalTime();
                return started + (DateTime.UtcNow - before);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                // Some systems don't say when a process started: the timings then start now.
                return null;
            }
        }

        /// <summary>Turns the recorder off, saves the timings file (when one was named) and prints the summary on stderr.</summary>
        void FinishTimings(KScript.Runtime.Timing.TimingRecorder recorder, string file, string[] args)
        {
            KScript.Runtime.Timing.Timings.Recorder = null;
            Out.Flush();
            string saved = null;
            if (file != null)
            {
                string path = Path.GetFullPath(Path.Combine(WorkingFolder.Current, file));
                try
                {
                    KScript.Runtime.Timing.TimingReport.Write(path, recorder, args);
                    saved = file;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    new KScript.Output.CliOutput(Error).Error($"Could not save the timings to {file}: {ex.Message}");
                }
            }
            KScript.Runtime.Timing.TimingReport.WriteSummary(Error, recorder, saved);
        }

        int RunCommand(GlobalOptions options)
        {
            string[] args = options.Rest;
            DebugBreaks = options.Debug ? options.Breaks ?? Array.Empty<string>() : null;
            AddProjectOutputs();
            if (args.Length > 0 && TryRunProtocol(args) is int protocol) return protocol;

            ApplyOutputOptions(options);
            if (args.Length > 0 && TryShowHelp(args) is int shown) return shown;

            // kscript on its own runs the project's entry script (app.main, main.kscript, index.kscript); without one, the help.
            if (args.Length == 0)
            {
                if (TryRunProjectEntry() is int ran) return ran;
                PrintUsage(Out);
                return ExitCodes.Ok;
            }

            if (NamedCommands.TryGetValue(args[0], out Func<string[], int> run)) return run(args);
            return RunOtherCommand(args);
        }

        private Dictionary<string, Func<string[], int>> namedCommands;

        /// <summary>The commands that are named by their first word and take the rest of the line as their arguments.</summary>
        private Dictionary<string, Func<string[], int>> NamedCommands => namedCommands ??= new Dictionary<string, Func<string[], int>>(StringComparer.Ordinal)
        {
            ["update"] = a => KScript.Updates.SelfUpdater.Run(Rest(a), Out, Error),
            ["ide"] = a => KScript.Ide.IdeCommand.Run(Rest(a), Out, Error),
            ["compile"] = a => KScript.Compile.CompileCommand.Run(Rest(a), Out, Error),
            ["check"] = RunCheck,
            ["watch"] = a => RunWatch(Rest(a)),
            ["agents"] = a => KScript.LanguageServer.AgentsCommand.Run(a.Skip(1), Out),
            ["fmt"] = a => KScript.LanguageServer.FormatCommand.Run(a.Skip(1), Out),
            ["serve"] = a => Serve(Rest(a)),
            ["docs"] = a => RunDocs(Rest(a)),
            ["css"] = a => KScript.Style.CssCommand.Run(Rest(a), Out, Error),
            ["routes"] = a => Routes(Rest(a)),
            ["openapi"] = a => OpenApi(Rest(a)),
            ["convert"] = a => KScript.Conversion.ConvertCommand.Run(Rest(a), Out, Error),
            ["test"] = a => RunTests(Rest(a)),
            ["worker"] = a => RunWorker(Rest(a)),
            ["schedule"] = a => RunSchedule(Rest(a)),
            ["db"] = a => KScript.Databases.DbCommand.Run(Rest(a), Out, Error, environment: EnvironmentName),
            ["search"] = a => KScript.Searching.SearchCommand.Run(Rest(a), Out, Error, environment: EnvironmentName),
            ["queue"] = a => KScript.Queueing.QueueCommand.RunQueue(Rest(a), Out, Error, environment: EnvironmentName),
            ["repo"] = a => KScript.Cli.RepoCommand.Run(Rest(a), Out, Error),
            ["lib"] = a => KScript.Cli.LibCommand.Run(Rest(a), Out, Error),
            ["provider"] = a => KScript.Cli.LibCommand.RunProviders(Rest(a), Out, Error),
            ["publish"] = a => KScript.Scaffolding.PublishCommand.Run(Rest(a), Out, Error),
            ["make"] = a => KScript.Scaffolding.MakeCommand.Run(Rest(a), Out, Error),
            ["shell"] = a => RunShell(Rest(a)),
            ["-"] = a => RunInline(StdinFile, () => In.ReadToEnd(), Rest(a)),
            ["env"] = a => ListEnvironments(Rest(a)),
            ["deploy"] = a => Deploy(Rest(a)),
        };

        /// <summary>The arguments after the command's own name.</summary>
        private static string[] Rest(string[] args) => args.Skip(1).ToArray();

        /// <summary>lsp, debug and mcp: stdout carries a protocol, so nothing else may write to it.</summary>
        private int? TryRunProtocol(string[] args)
        {
            switch (args[0])
            {
                case "lsp":
                    return KScript.LanguageServer.KScriptLanguageServer.RunStdioAsync(StandardInput(), StandardOutput(), EditorDocs()).GetAwaiter().GetResult();
                case "debug":
                    // Like lsp: stdout carries the Debug Adapter Protocol, and the script's output goes to the editor in it.
                    return KScript.Debugging.DebugAdapter.RunStdioAsync(StandardInput(), StandardOutput()).GetAwaiter().GetResult();
                case "mcp":
                    return RunMcp(args.Skip(1).ToArray());
                default:
                    return null;
            }
        }

        private void ApplyOutputOptions(GlobalOptions options)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            KScript.Updates.SelfUpdater.CleanupPreviousBinary();

            // --ansi and --no-ansi force colours on or off for the whole run; --env staging picks the environment for
            // $config, and is also set as KSCRIPT_ENV so pages and child scripts see it.
            KScript.Output.CliStyle.Override = options.Ansi;
            if (options.Environment != null)
            {
                EnvironmentName = options.Environment;
                Environment.SetEnvironmentVariable("KSCRIPT_ENV", options.Environment);
            }
        }

        /// <summary>kscript --version, --help and help [command], and kscript command --help.</summary>
        private int? TryShowHelp(string[] args)
        {
            // Accept the same JSON envelope for the whole catalog and for a single command.
            if (args is ["help" or "--help" or "-h", "--output", "json"])
            {
                CommandHelpJson.Write(Out);
                return 0;
            }
            if (args is ["help" or "--help" or "-h", _, "--output", "json"] or [_, "--help" or "-h", "--output", "json"])
            {
                string name = args[1] is "--help" or "-h" ? args[0] : args[1];
                if (CliReference.Find(name) is not CliCommand entry)
                {
                    new KScript.Output.CliOutput(Error).Error($"There is no command '{name}'. kscript --help lists them.");
                    return ExitCodes.Usage;
                }
                CommandHelpJson.Write(Out, entry);
                return 0;
            }

            if (args[0] == "version")
            {
                return KScript.Updates.VersionCommand.Run(args.Skip(1).ToArray(), Out, Error);
            }

            if (args[0] == "--version")
            {
                Out.WriteLine(KScript.Updates.SelfUpdater.CurrentVersion);
                return 0;
            }

            if (args[0] == "--help" || args[0] == "-h" || args[0] == "help" || args[0] == "-?" || args[0] == "/?")
            {
                // kscript help serve shows one command, as artisan help does.
                if (args.Length > 1 && !args[1].StartsWith("-", StringComparison.Ordinal))
                {
                    if (CliReference.Find(args[1]) is CliCommand command)
                    {
                        CliReference.PrintCommand(Out, command);
                        return 0;
                    }
                    new KScript.Output.CliOutput(Error).Error($"There is no command '{args[1]}'. kscript --help lists them.");
                    return ExitCodes.Usage;
                }
                PrintUsage(Out);
                return 0;
            }

            // kscript serve --help: the command's help from CliReference. make and ide show their own, which list
            // their file types and editors.
            if (args.Length == 2 && (args[1] == "--help" || args[1] == "-h") && args[0] != "make" && args[0] != "ide"
                && CliReference.Find(args[0]) is CliCommand asked)
            {
                CliReference.PrintCommand(Out, asked);
                return 0;
            }
            return null;
        }

        /// <summary>kscript check: the paths to check, and --output, --fix, --all and --warnings-as-errors.</summary>
        private int RunCheck(string[] args)
        {
            if (args.Contains("--print-config"))
            {
                // --output takes a value (text or json), which is not the path.
                string[] rest = args.Skip(1).Where((a, i) => i == 0 || args[i] != "--output").ToArray();
                return KScript.LanguageServer.CheckCommand.PrintConfig(rest.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)), Out);
            }
            string format = "text";
            bool warningsAsErrors = false, fix = false, checkAll = false;
            var paths = new List<string>();
            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                if (CliFlags.Retired("check", a) is string renamed)
                {
                    Error.WriteLine(renamed);
                    return ExitCodes.Usage;
                }
                if (a == "--warnings-as-errors") warningsAsErrors = true;
                else if (a == "--fix") fix = true;
                else if (a == "--all") checkAll = true;
                else if (a == "--output" || a.StartsWith("--output=", StringComparison.Ordinal))
                {
                    format = a == "--output" ? (i + 1 < args.Length ? args[++i] : null) : a.Substring(9);
                    if (format != "text" && format != "json")
                    {
                        Error.WriteLine(format == null ? "--output needs text or json, e.g. --output json" : $"Unknown --output '{format}'. Use text or json.");
                        return ExitCodes.Usage;
                    }
                }
                else if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    Error.WriteLine(CliReference.UnknownOption("check", a));
                    return ExitCodes.Usage;
                }
                else paths.Add(a);
            }
            return KScript.LanguageServer.CheckCommand.Run(paths, Out, warningsAsErrors: warningsAsErrors, json: format == "json", fix: fix, all: checkAll);
        }

        /// <summary>
        /// Runs the project's entry script, in its environment or on its own. Null when there is no entry script,
        /// so the caller says what to do about it.
        /// </summary>
        private int? TryRunProjectEntry()
        {
            if (RunInEnvironment(WorkingFolder.Current, null, Array.Empty<string>()) is int ran) return ran;
            if (!TryFindEntry(WorkingFolder.Current, folderNamed: false, out string entry, out int failed)) return failed;
            if (entry != null) return RunScript(entry, Array.Empty<string>());
            return null;
        }

        /// <summary>What is left once the named commands are ruled out: make:type, -r code, run, a folder, or a script.</summary>
        private int RunOtherCommand(string[] args)
        {
            // kscript make component Hero. The colon spelling (make:component) is gone: say what to write.
            if (args[0].StartsWith("make:", StringComparison.Ordinal))
            {
                string type = args[0].Substring(5);
                new KScript.Output.CliOutput(Error).Error($"'{args[0]}' is written with a space: kscript make {(type.Length == 0 ? "<type>" : type)}{(args.Length > 1 ? " " + string.Join(" ", args.Skip(1)) : string.Empty)}");
                return ExitCodes.Usage;
            }

            // kscript -r 'echo 1 + 2' runs code written on the command line; kscript - runs code piped in.
            if (args[0] is "-r" or "--run")
            {
                if (args.Length < 2 || args[1].Trim().Length == 0)
                {
                    new KScript.Output.CliOutput(Error).Error($"{args[0]} needs the code to run, e.g. kscript {args[0]} 'echo 1 + 2'");
                    return ExitCodes.Usage;
                }
                string code = args[1];
                return RunInline(InlineFile, () => code, args.Skip(2).ToArray());
            }

            if (args[0].StartsWith("-", StringComparison.Ordinal))
            {
                new KScript.Output.CliOutput(Error).Error($"Unknown option '{args[0]}'.\nRun kscript --help for usage.");
                return ExitCodes.Usage;
            }

            // kscript run app.kscript is kscript app.kscript. kscript run on its own runs the project's entry script.
            if (args[0] == "run")
            {
                if (args.Length > 1 && args[1] == "--plan") return PlanEnvironment(args.Skip(2).ToArray());
                if (args.Length < 2)
                {
                    if (TryRunProjectEntry() is int ran) return ran;
                    new KScript.Output.CliOutput(Error).Error(EntryScript.Missing(WorkingFolder.Current));
                    return ExitCodes.Usage;
                }
                args = args.Skip(1).ToArray();
            }

            // kscript run tools (or kscript .) runs the folder's entry script, with the rest as its arguments.
            string folder = Path.GetFullPath(Path.Combine(WorkingFolder.Current, args[0]));
            if (Directory.Exists(folder) && TryRunFolder(folder, ref args) is int inFolder) return inFolder;

            return RunScriptArgument(args);
        }

        /// <summary>
        /// A folder named on the command line: the project's own folder runs the project, the way its environment says;
        /// otherwise its entry script stands in for the folder in <paramref name="args"/>. Null when it did that.
        /// </summary>
        private int? TryRunFolder(string folder, ref string[] args)
        {
            // The project's own folder runs the project, the way its environment says.
            if (File.Exists(Path.Combine(folder, ProjectConfig.FileName)) && RunInEnvironment(folder, null, args.Skip(1).ToArray()) is int ran) return ran;
            if (!TryFindEntry(folder, folderNamed: true, out string entry, out int failed)) return failed;
            if (entry == null)
            {
                new KScript.Output.CliOutput(Error).Error(EntryScript.Missing(folder));
                return ExitCodes.Usage;
            }
            args = new[] { entry }.Concat(args.Skip(1)).ToArray();
            return null;
        }

        /// <summary>kscript script.kscript args: finds the script, and runs it (or its tests) once inside the project's environment.</summary>
        private int RunScriptArgument(string[] args)
        {
            string path = ResolveScriptPath(args[0]);
            if (path == null)
            {
                new KScript.Output.CliOutput(Error).Error($"There is no script at '{args[0]}'." + (CliReference.Find(args[0]) == null && !args[0].Contains('.') ? " kscript --help lists the commands." : string.Empty));
                return ExitCodes.Usage;
            }

            // One extension per form: an old .ks or plain .xml script is told its new name.
            if (!KScript.Syntax.Markup.ScriptFiles.IsScript(path))
            {
                string renamed = KScript.Syntax.Markup.ScriptFiles.RenamedFrom(path);
                new KScript.Output.CliOutput(Error).Error($"'{args[0]}' is not a script: scripts end in .kscript, or .ks.xml for the XML form."
                    + (renamed != null ? $" Rename it to {Path.GetFileName(renamed)}." : string.Empty));
                return ExitCodes.Usage;
            }

            // kscript greet.test.kscript runs the file's tests.
            if (KScript.Projects.TestSettings.IsTestFileName(path))
            {
                if (DebugBreaks != null)
                {
                    new KScript.Output.CliOutput(Error).Error($"{Path.GetFileName(path)} is a test file. --debug runs scripts; tests can't be debugged yet.");
                    return ExitCodes.Usage;
                }
                return RunTests(new[] { path }.Concat(args.Skip(1)).ToArray());
            }

            // A script named on the command line runs once, inside the project's environment.
            if (RunInEnvironment(Path.GetDirectoryName(path), path, args.Skip(1).ToArray()) is int inEnvironment) return inEnvironment;
            return RunScript(path, args.Skip(1).ToArray());
        }

        /// <summary>
        /// Runs the project, or <paramref name="script"/> once, in the environment picked for the project around
        /// <paramref name="folder"/> (KScript.Run): null when there is none to use, so the caller runs it as before.
        /// Here, the environment's variables and settings are set, its before steps run, then the script, the entry
        /// script it names or, for a site, kscript serve, then its after steps. In a runtime provider (Docker), the
        /// provider starts the project, or runs the script.
        /// </summary>
        int? RunInEnvironment(string folder, string script, string[] scriptArgs)
        {
            KScript.Running.EnvironmentLaunch launch = KScript.Running.EnvironmentLaunch.Prepare(folder, Out, Error, out int failed);
            if (failed != 0) return failed;
            if (launch == null) return null;
            EnvironmentName = launch.Name;
            launch.WriteHeader();
            if (!launch.Here) return launch.RunElsewhere(script, scriptArgs);

            launch.ApplyHere();
            // A script named on the command line is a one-off: it gets the environment's variables and settings,
            // without its before and after steps, which are for starting the project.
            if (script != null) return RunScript(script, scriptArgs);
            int code = launch.RunSteps("before");
            if (code != 0) return code;
            if (launch.RunsAs == "site")
            {
                var serve = new List<string> { launch.Built.Root };
                if (launch.Port is int port) serve.AddRange(new[] { "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture) });
                if (!launch.Reload) serve.Add("--no-reload");
                servingHooks = launch.HasServingHooks ? launch.RunServingHooksAsync : null;
                code = Serve(serve.ToArray());
            }
            else
            {
                string entry = launch.Entry;
                if (entry == null && !TryFindEntry(launch.Built.Root, folderNamed: true, out entry, out failed)) return failed;
                if (entry == null)
                {
                    new KScript.Output.CliOutput(Error).Error(EntryScript.Missing(launch.Built.Root));
                    return ExitCodes.Usage;
                }
                code = RunScript(entry, launch.Args.Concat(scriptArgs).ToArray());
            }
            int after = launch.RunSteps("after");
            return code != 0 ? code : after;
        }

        /// <summary>kscript env [folder]: the project's environments, and which one kscript run would use, and why.</summary>
        int ListEnvironments(string[] args)
        {
            if (args.Any(a => a.StartsWith("-", StringComparison.Ordinal)))
            {
                Error.WriteLine(CliReference.UnknownOption("env", args.First(a => a.StartsWith("-", StringComparison.Ordinal))));
                return ExitCodes.Usage;
            }
            string folder = args.Length > 0 ? Path.GetFullPath(Path.Combine(WorkingFolder.Current, args[0])) : WorkingFolder.Current;
            var cli = new KScript.Output.CliOutput(Out);
            string manifest = ProjectConfig.Find(folder);
            if (manifest == null)
            {
                new KScript.Output.CliOutput(Error).Error("There is no kscript.json here or above, so there are no environments. kscript make project starts one.");
                return ExitCodes.Usage;
            }
            string root = Path.GetDirectoryName(manifest);
            IReadOnlyList<DeclaredEnvironment> declared = RunEnvironments.Declared(root);
            if (declared.Count == 0)
            {
                cli.Info($"No environments: the project runs on this machine as it is. Write one in {RunEnvironments.Folder}/local.kscript to run it in Docker, as a site or a service.");
                return ExitCodes.Ok;
            }
            PickedEnvironment picked;
            try
            {
                picked = RunEnvironments.Pick(root, Environment.GetEnvironmentVariable("KSCRIPT_ENV"));
            }
            catch (RunEnvironmentException ex)
            {
                picked = null;
                new KScript.Output.CliOutput(Error).Warn(ex.Message);
            }
            var rows = declared.Select(d => new[]
            {
                (picked?.Name == d.Name ? "● " : "  ") + d.Name,
                Path.GetRelativePath(root, d.Path).Replace('\\', '/'),
                string.Join(", ", new[] { d.IsDefault ? "default" : null, d.Extends != null ? "extends " + d.Extends : null, File.Exists(Path.Combine(root, ".env." + d.Name)) ? ".env." + d.Name : null }.Where(x => x != null)),
            }).ToList();
            cli.Table(new[] { "Environment", "File", "Notes" }, rows);
            cli.Line();
            if (picked == null) return ExitCodes.Usage;
            if (picked.Name == null) cli.Line($"  kscript run uses no environment: {picked.Reason}.");
            else if (picked.Declared == null) cli.Line($"  kscript run uses {picked.Name} ({picked.Reason}), which only has settings: no file in {RunEnvironments.Folder}/ declares it.");
            else cli.Line($"  kscript run uses {picked.Name}: {picked.Reason}. kscript run --plan shows what it would do.");
            return ExitCodes.Ok;
        }

        /// <summary>
        /// kscript deploy [environment] [--plan | --rollback | --upload folder --to path]: puts the project where its
        /// environment's deploy provider says, through that provider's deploy, rollback or upload.
        /// </summary>
        int Deploy(string[] args)
        {
            string named = null, upload = null, to = null;
            bool plan = false, rollback = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                switch (a)
                {
                    case "--plan": plan = true; break;
                    case "--rollback": rollback = true; break;
                    case "--upload" or "--to":
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("-", StringComparison.Ordinal))
                        {
                            new KScript.Output.CliOutput(Error).Error(a == "--upload" ? "--upload needs the folder to copy: kscript deploy --upload dist --to v/0.65.3." : "--to needs where the files go, below the deploy folder: --to v/0.65.3.");
                            return ExitCodes.Usage;
                        }
                        if (a == "--upload") upload = args[++i];
                        else to = args[++i];
                        break;
                    default:
                        if (a.StartsWith("-", StringComparison.Ordinal))
                        {
                            Error.WriteLine(CliReference.UnknownOption("deploy", a));
                            return ExitCodes.Usage;
                        }
                        if (named != null)
                        {
                            new KScript.Output.CliOutput(Error).Error($"kscript deploy takes one environment, not {named} and {a}.");
                            return ExitCodes.Usage;
                        }
                        named = a;
                        break;
                }
            }
            if ((plan ? 1 : 0) + (rollback ? 1 : 0) + (upload != null ? 1 : 0) > 1)
            {
                new KScript.Output.CliOutput(Error).Error("Give one of --plan, --rollback and --upload.");
                return ExitCodes.Usage;
            }
            if ((upload == null) != (to == null))
            {
                new KScript.Output.CliOutput(Error).Error(upload == null ? "--to goes with --upload: kscript deploy --upload dist --to v/0.65.3." : "--upload needs --to, where the files go below the deploy folder: --to v/0.65.3.");
                return ExitCodes.Usage;
            }
            string from = upload == null ? null : Path.GetFullPath(Path.Combine(WorkingFolder.Current, upload));
            if (from != null && !Directory.Exists(from))
            {
                new KScript.Output.CliOutput(Error).Error($"There is no folder at '{upload}' to upload.");
                return ExitCodes.Usage;
            }

            KScript.Running.EnvironmentLaunch launch = KScript.Running.EnvironmentLaunch.PrepareDeploy(WorkingFolder.Current, named, Out, Error, out int failed);
            if (launch == null) return failed;
            EnvironmentName = launch.Name;
            if (plan)
            {
                launch.WriteDeployPlan(Out);
                return ExitCodes.Ok;
            }
            launch.WriteDeployHeader();
            if (rollback) return launch.Deploy("rollback");
            if (from != null) return launch.Deploy("upload", from, to.Replace('\\', '/').Trim('/'));
            return launch.Deploy("deploy");
        }

        /// <summary>kscript run --plan [folder]: what running the project would do in its environment, without doing it.</summary>
        int PlanEnvironment(string[] args)
        {
            string folder = args.Length > 0 ? Path.GetFullPath(Path.Combine(WorkingFolder.Current, args[0])) : WorkingFolder.Current;
            KScript.Running.EnvironmentLaunch launch = KScript.Running.EnvironmentLaunch.Prepare(folder, Out, Error, out int failed);
            if (failed != 0) return failed;
            if (launch == null)
            {
                new KScript.Output.CliOutput(Out).Info("No environment: the project runs on this machine as it is, with kscript run.");
                return ExitCodes.Ok;
            }
            launch.WritePlan(Out);
            return ExitCodes.Ok;
        }

        /// <summary>
        /// Runs a program built by kscript compile. Its manifest (extracted by the .NET host next to the program's
        /// files) says what it is: a script, a desktop window, or a site to serve. The arguments all go to the program.
        /// </summary>
        internal int RunCompiledSafely(string manifest, string[] args)
        {
            try
            {
                return RunCompiled(manifest, args);
            }
            catch (Exception ex)
            {
                Out.Flush();
                ErrorReport.Write(Error, ex);
                return ExitCodes.Internal;
            }
        }

        internal int RunCompiled(string manifest, string[] args)
        {
            if (manifest == null)
            {
                Error.WriteLine("This program's files are missing. Delete its folder in the .net folder in your home folder (%TEMP%\\.net on Windows) and start it again.");
                return 1;
            }
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            CompiledApp.Manifest app = CompiledApp.Read(manifest);
            return app.Kind switch
            {
                "site" => ServeCompiled(app.Main, args),
                "window" => RunWindow(app.Main, args),
                _ => RunScript(app.Main, args),
            };
        }

        /// <summary>
        /// Serves a compiled site. It takes kscript serve's options and --env name (or --env=name), which kscript
        /// itself reads before the command: site --env production --port 80.
        /// </summary>
        int ServeCompiled(string main, string[] args)
        {
            var rest = new List<string> { main };
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a != "--env" && !a.StartsWith("--env=", StringComparison.Ordinal))
                {
                    rest.Add(a);
                    continue;
                }
                string value = a == "--env" ? (i + 1 < args.Length ? args[++i] : null) : a.Substring(6);
                if (string.IsNullOrWhiteSpace(value))
                {
                    Error.WriteLine("--env needs a name, e.g. --env production");
                    return ExitCodes.Usage;
                }
                EnvironmentName = value;
            }
            return Serve(rest.ToArray(), allowDocs: false, watch: false);
        }

        /// <summary>Runs a compiled desktop app. Opened from Finder or the Start menu there is no terminal, so a script that
        /// fails before its window opens shows why in a window instead.</summary>
        int RunWindow(string main, string[] args)
        {
            var host = KScriptHost.Console();
            host.Arguments = CompiledApp.ScriptArguments(args);
            var options = new InterpreterOptions();
            ProjectConfig project = null;
            try { project = ProjectConfig.FindAndLoad(Path.GetDirectoryName(main)); } catch (ProjectConfigException) { }
            if (project != null) options.DefaultPackages.AddRange(project.Packages);
            host.Config = project?.ConfigOptions(null);
            try
            {
                return new Interpreter(host, options: options).RunFile(main);
            }
            catch (Exception ex) when (ex is not ControlSignal)
            {
                ErrorReport.Write(Error, ex);
                ShowError(Path.GetFileName(main), ErrorReport.Format(ex));
                return 1;
            }
        }

        /// <summary>Opens a URL for kscript docs (tests replace it).</summary>
        public Action<string> OpenBrowser { get; init; }

        /// <summary>kscript watch: rebuilds the project's outputs as files change, until Ctrl+C.</summary>
        int RunWatch(string[] args)
        {
            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;
            try
            {
                return KScript.LanguageServer.WatchCommand.Run(args, Out, cancel.Token);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>kscript docs: Ctrl+C stops the docs server, which then removes its files.</summary>
        int RunDocs(string[] args)
        {
            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;
            try
            {
                return KScript.Docs.DocsCommand.Run(args, Out, Error, cancel.Token, OpenBrowser, piped: ReferenceEquals(Out, Console.Out) && Console.IsOutputRedirected);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>The docs the editor shows on a Cmd-click, in the KScript Docs pane and on a docs tab: the same as kscript docs.</summary>
        // Not inlined into RunCommand, so a compiled program never loads KScript.Docs.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static KScript.LanguageServer.EditorDocsSource EditorDocs()
        {
            var docs = new KScript.Docs.EditorDocs();
            docs.WarmUpLater();
            return new KScript.LanguageServer.EditorDocsSource
            {
                Entry = docs.Entry,
                Search = docs.Search,
                Run = docs.Run,
                Convert = docs.Convert,
                Assets = docs.Assets,
            };
        }

        /// <summary>kscript mcp: the docs for AI coding assistants. Ctrl+C stops the HTTP server.</summary>
        int RunMcp(string[] args)
        {
            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;
            try
            {
                return KScript.Docs.Mcp.McpCommand.Run(args, StandardInput(), StandardOutput(), Error, cancel.Token);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>kscript worker: runs queued jobs until Ctrl+C, which lets the running jobs finish.</summary>
        int RunWorker(string[] args)
        {
            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;
            try
            {
                return KScript.Queueing.QueueCommand.RunWorker(args, Out, Error, cancel.Token, environment: EnvironmentName);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>kscript schedule: Ctrl+C stops schedule work after the running tasks finish.</summary>
        int RunSchedule(string[] args)
        {
            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;
            try
            {
                return KScript.Queueing.ScheduleCommand.Run(args, Out, Error, cancel.Token, environment: EnvironmentName);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>kscript test: Ctrl+C stops the run after the current test.</summary>
        int RunTests(string[] args)
        {
            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;
            try
            {
                return KScript.Testing.TestCommand.Run(args, Out, Error, cancel.Token);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>
        /// Runs a script. Packages listed in the nearest kscript.json are imported for it.
        /// </summary>
        /// <summary>Set to "full" by an editor that runs a script, so an error names its file with the whole path.</summary>
        public const string ErrorPathsVariable = KScript.Runtime.EnvironmentVariables.ErrorPaths;

        /// <summary>The --break lines when kscript --debug runs the script (empty to pause on the first line), else null.</summary>
        IReadOnlyList<string> DebugBreaks;

        /// <summary>The file code from kscript -r counts as being written in, in the current folder (it needn't exist).</summary>
        internal const string InlineFile = "inline.kscript";

        /// <summary>The file code piped into kscript - counts as being written in.</summary>
        internal const string StdinFile = "stdin.kscript";

        /// <summary>
        /// kscript -r 'code' and kscript -: runs code that isn't in a file, as if it were <paramref name="file"/> in the
        /// current folder, so imports and the project's kscript.json work as they do for a script there.
        /// </summary>
        int RunInline(string file, Func<string> code, string[] scriptArgs)
        {
            if (DebugBreaks != null)
            {
                new KScript.Output.CliOutput(Error).Error("--debug steps through a script file. Save the code as a .kscript file and run kscript --debug with it.");
                return ExitCodes.Usage;
            }
            return RunScript(Path.Combine(WorkingFolder.Current, file), scriptArgs, code);
        }

        /// <summary>
        /// The options a script runs with: the packages and $config of the project <paramref name="folder"/> is in.
        /// False, with the error written, when its kscript.json is broken.
        /// </summary>
        bool ScriptOptions(string folder, out InterpreterOptions options, out ConfigOptions config)
        {
            options = new InterpreterOptions();
            config = null;
            try
            {
                ProjectConfig project = ProjectConfig.FindAndLoad(folder);
                if (project != null)
                {
                    foreach (string warning in project.Warnings) Error.WriteLine($"{project.FilePath}: {warning}");
                    options.DefaultPackages.AddRange(project.Packages);
                }
                config = project?.ConfigOptions(EnvironmentName);
                return true;
            }
            catch (ProjectConfigException ex)
            {
                ErrorReport.Write(Error, ex);
                return false;
            }
        }

        /// <summary>kscript shell: KScript a line at a time, in the current folder's project.</summary>
        int RunShell(string[] args)
        {
            if (args.Length > 0)
            {
                new KScript.Output.CliOutput(Error).Error($"kscript shell takes no {(args[0].StartsWith('-') ? "option" : "argument")} '{args[0]}'. kscript help shell shows how to use it.");
                return ExitCodes.Usage;
            }
            if (!ScriptOptions(WorkingFolder.Current, out InterpreterOptions options, out ConfigOptions config)) return ExitCodes.Usage;
            // At a terminal the shell edits lines itself; piped in, it reads them, and a script reading input gets none.
            bool terminal = input == null && !Console.IsInputRedirected;
            var host = terminal ? KScriptHost.Console() : new KScriptHost(Out, Error, TextReader.Null);
            host.Config = config;
            var interpreter = new Interpreter(host, options: options);
            var session = new KScript.Runtime.ScriptSession(interpreter, Path.Combine(WorkingFolder.Current, "shell.kscript"));
            var shell = new KScript.Shell.KScriptShell(session, options, In, Out, Error,
                keys: terminal ? new KScript.Shell.ConsoleKeys() : null,
                historyFile: terminal ? KScript.Shell.KScriptShell.DefaultHistoryFile : null)
            {
                Version = KScript.Updates.SelfUpdater.CurrentVersion,
            };
            return shell.Run();
        }

        int RunScript(string path, string[] scriptArgs, Func<string> source = null)
        {
            // With --jit (or KSCRIPT_JIT=1, or "jit": true), the release kscript runs the script on the JIT runtime.
            if (handoverArgs != null && DebugBreaks == null && HandOver(serve: false, Path.GetDirectoryName(path)) is int handedOver) return handedOver;

            if (!ScriptOptions(Path.GetDirectoryName(path), out InterpreterOptions options, out ConfigOptions config)) return ExitCodes.Usage;

            options.DeferCoreBindings = true;

            // In the debugger, the terminal's input is for its commands, so the script reads none (as in the editor).
            var host = DebugBreaks != null ? new KScriptHost(Out, Error, TextReader.Null) : KScriptHost.Console();
            host.Arguments = scriptArgs;
            host.Config = config;
            Func<bool> debuggerEnded = null;
            if (DebugBreaks != null && !AttachDebugger(path, options, out debuggerEnded)) return ExitCodes.Usage;

            using var cancel = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
            options.Cancellation = cancel.Token;
            ConsoleCancelEventHandler stop = (_, e) => e.Cancel = StopOnFirstCtrlC(cancel);
            Console.CancelKeyPress += stop;

            try
            {
                var interpreter = new Interpreter(host, options: options);
                return source != null ? interpreter.RunText(source(), path) : interpreter.RunFile(path);
            }
            catch (Exception ex) when ((cancel.IsCancellationRequested || debuggerEnded?.Invoke() == true) && (ex is OperationCanceledException || ex is KScriptException { Type: "Cancelled" }))
            {
                // Stopped with Ctrl+C (or q in the debugger): the usual exit code for an interrupted command, without an error report.
                return ExitCodes.Interrupted;
            }
            catch (Exception ex) when (ex is not ControlSignal)
            {
                // A script's error, or anything else that went wrong while it ran: a KScript error either way.
                Out.Flush();
                string report = ErrorReport.Format(ex);
                if (ex is KScriptException { File: not null, Line: > 0 } at && report.StartsWith(at.Location + ": ", StringComparison.Ordinal)
                    && Environment.GetEnvironmentVariable(ErrorPathsVariable) == "full")
                {
                    // For editors: the error names its file with the whole path, so the editor can link to the line.
                    report = Path.GetFullPath(at.File) + report.Substring(Path.GetFileName(at.File).Length);
                }
                ErrorReport.WriteMessage(Error, report);
                return ScriptExitCode(ex);
            }
            finally
            {
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>
        /// Puts kscript --debug's terminal debugger on <paramref name="options"/>. A method of its own, so a compiled
        /// program, which leaves the debugger's assembly out, never loads it. False when a --break is wrong.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        bool AttachDebugger(string path, InterpreterOptions options, out Func<bool> ended)
        {
            var session = new KScript.Debugging.DebugSession();
            ended = () => session.HasEnded;
            try
            {
                _ = new KScript.Debugging.TerminalDebugger(session, path, DebugBreaks, In, Out, KScript.Output.CliStyle.Supports(Out));
            }
            catch (KScriptException ex)
            {
                new KScript.Output.CliOutput(Error).Error(ex.Message);
                return false;
            }
            options.Debugger = session;
            return true;
        }

        /// <summary>The exit code for what stopped a script: 3 for the script's own error, 70 for a fault inside kscript.</summary>
        internal static int ScriptExitCode(Exception ex) =>
            ErrorReport.ToKScript(ex).Type == ErrorReport.InternalType ? ExitCodes.Internal : ExitCodes.ScriptError;

        /// <summary>
        /// Resolves the script path given on the command line. Falls back to a case-insensitive
        /// lookup in the working directory, since Linux and macOS file systems are case-sensitive.
        /// </summary>
        /// <summary>
        /// The entry script of <paramref name="folder"/> (see <see cref="EntryScript"/>), or null when it has none. A folder
        /// named on the command line uses only its own kscript.json; the current folder uses the nearest one above it too.
        /// False, with the exit code, when kscript.json is broken or its app.main names a missing script.
        /// </summary>
        bool TryFindEntry(string folder, bool folderNamed, out string entry, out int failed)
        {
            entry = null;
            failed = ExitCodes.Ok;
            try
            {
                ProjectConfig project = folderNamed
                    ? (File.Exists(Path.Combine(folder, ProjectConfig.FileName)) ? ProjectConfig.Load(Path.Combine(folder, ProjectConfig.FileName)) : null)
                    : ProjectConfig.FindAndLoad(folder);
                entry = EntryScript.Find(folder, project);
                return true;
            }
            catch (Exception ex) when (ex is ProjectConfigException or EntryScriptException)
            {
                if (ex is EntryScriptException) new KScript.Output.CliOutput(Error).Error(ex.Message);
                else ErrorReport.Write(Error, ex);
                failed = ExitCodes.Usage;
                return false;
            }
        }

        static string ResolveScriptPath(string arg)
        {
            if (File.Exists(arg))
            {
                return Path.GetFullPath(arg);
            }

            string match = Directory.GetFiles(KScript.Runtime.WorkingFolder.Current)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), arg, StringComparison.OrdinalIgnoreCase));

            return match;
        }
    }
}
