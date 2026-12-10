using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using KScript.Runtime;

namespace KScript
{
    /// <summary>
    /// Keeps <c>kscript serve</c> up. In production (or when <c>serve.restart</c> asks for it) kscript serve runs the
    /// site in a child process and waits. An error in a request never ends that process, but a few things can: the
    /// machine running out of memory, a stack overflow inside kscript itself, or a bug that ends it. Then the site is
    /// started again at once, then after 2, 4, 8... seconds (at most 30) if it keeps stopping, and the wait goes back to
    /// a second once it has stayed up for a minute. A stop that was asked for (Ctrl+C, SIGTERM, docker stop) or a
    /// mistake kscript reports itself before serving (a wrong setting, a port in use) is not a crash: it ends this
    /// process too, with the child's exit code.
    /// <para>
    /// The child's error output comes through here, so the runtime's own report of a crash (a stack overflow, an
    /// unhandled error) goes into a crash report instead of the log, and the log says what happened in KScript's words.
    /// This process does nothing else, so it holds little memory, and requests never pass through it.
    /// </para>
    /// </summary>
    internal static class ServeSupervisor
    {
        /// <summary>Set for the child: 1 when it is first started, restart when it is started again after a crash.</summary>
        internal const string Variable = EnvironmentVariables.Supervised;

        /// <summary>Set for the process that looks after the site, which runs nothing else (see <see cref="Become"/>).</summary>
        internal const string SupervisorVariable = EnvironmentVariables.Supervisor;

        internal const string Restarted = "restart";

        /// <summary>The longest wait before starting the site again.</summary>
        internal static TimeSpan MaxDelay = TimeSpan.FromSeconds(30);

        /// <summary>How long the site must stay up for the wait to go back to the first one.</summary>
        internal static TimeSpan Settled = TimeSpan.FromMinutes(1);

        /// <summary>The first wait. Tests shorten it.</summary>
        internal static TimeSpan FirstDelay = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Whether this kscript serve should run the site in a child and look after it: serve.restart on_failure, or
        /// production when serve.restart isn't set, unless this is already the child.
        /// </summary>
        internal static bool Wanted(string restart, bool production, Func<string, string> variable) =>
            string.IsNullOrEmpty(variable(Variable)) && (restart ?? (production ? Projects.ServeSettings.OnFailure : Projects.ServeSettings.No)) == Projects.ServeSettings.OnFailure;

        /// <summary>
        /// Turns this kscript into the supervisor of a site started with <paramref name="args"/>. On Linux and macOS
        /// the process is replaced by a fresh one that does only that (see <see cref="IsSupervisor"/>), so it holds
        /// a few megabytes rather than everything kscript serve loaded to get here; on Windows, or if that fails, this
        /// process supervises.
        /// </summary>
        internal static int Become((string Binary, string[] Before) launcher, IReadOnlyList<string> args, TextWriter error)
        {
            var command = new List<string>(launcher.Before);
            command.AddRange(args);
            if (!OperatingSystem.IsWindows())
            {
                Console.Out.Flush();
                error.Flush();
                ChildProcesses.Exec(launcher.Binary, command, new Dictionary<string, string> { [SupervisorVariable] = "1" });
            }
            return Run(launcher.Binary, command, error);
        }

        /// <summary>
        /// How to start this kscript again: its own binary, or <c>dotnet KScript.dll</c> when it was started that way.
        /// Null when this process isn't kscript (a test run), which then serves in its own process.
        /// </summary>
        internal static (string Binary, string[] Before)? Launcher()
        {
            var entry = System.Reflection.Assembly.GetEntryAssembly();
            if (entry == null || entry != typeof(ServeSupervisor).Assembly || Environment.ProcessPath is not string binary) return null;
            if (!Path.GetFileNameWithoutExtension(binary).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return (binary, Array.Empty<string>());
            // Only a framework-dependent kscript is started through dotnet, and its KScript.dll sits beside it. Not
            // Assembly.Location, which Native AOT warns about (IL3000) even where this line never runs.
            string assembly = Path.Combine(AppContext.BaseDirectory, entry.GetName().Name + ".dll");
            return File.Exists(assembly) ? (binary, new[] { assembly }) : null;
        }

        /// <summary>True in the process <see cref="Become"/> starts: kscript's Main runs the supervisor and nothing else.</summary>
        internal static bool IsSupervisor(Func<string, string> variable) => variable(SupervisorVariable) == "1";

        /// <summary>True in a site started again after a crash: it doesn't apply migrations a second time.</summary>
        internal static bool IsRestart(Func<string, string> variable) => variable(Variable) == Restarted;

        /// <summary>
        /// True when an exit code means the site stopped without being asked to: kscript's internal error (70), an
        /// unhandled error or a signal (128 + its number, but not Ctrl+C's 130), or a Windows crash code.
        /// </summary>
        internal static bool Crashed(int code) => code == ExitCodes.Internal || code < 0 || code > 255 || (code > 128 && code != ExitCodes.Interrupted);

        /// <summary>Runs the site in <paramref name="binary"/> with <paramref name="args"/>, starting it again after each crash, and returns its exit code.</summary>
        internal static int Run(string binary, IReadOnlyList<string> args, TextWriter error, Action<TimeSpan, CancellationToken> wait = null)
        {
            wait ??= (delay, token) => token.WaitHandle.WaitOne(delay);
            using var stopping = new CancellationTokenSource();
            Process current = null;
            object gate = new object();

            // Ctrl+C reaches the site itself through the terminal: this process waits for it to stop.
            ConsoleCancelEventHandler interrupt = (_, e) =>
            {
                e.Cancel = true;
                stopping.Cancel();
            };
            Console.CancelKeyPress += interrupt;
            var registrations = new List<PosixSignalRegistration>();
            foreach (PosixSignal signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGQUIT })
            {
                registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    stopping.Cancel();
                    lock (gate)
                    {
                        if (current != null && !OperatingSystem.IsWindows()) ChildProcesses.Forward(current.Id, context.Signal);
                    }
                }));
            }
            try
            {
                TimeSpan delay = FirstDelay;
                bool restart = false;
                while (true)
                {
                    var ran = Stopwatch.StartNew();
                    var crashText = new StringBuilder();
                    int code;
                    using (Process child = Start(binary, args, restart))
                    {
                        lock (gate) current = child;
                        if (OperatingSystem.IsWindows()) ChildProcesses.EndWithThisProcess(child);
                        // A signal that came while the child was starting is passed on now.
                        if (stopping.IsCancellationRequested && !OperatingSystem.IsWindows()) ChildProcesses.Forward(child.Id, PosixSignal.SIGTERM);
                        Thread copy = CopyErrors(child, error, crashText);
                        // This process only waits from here on: give back what getting here took.
                        if (!restart) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                        child.WaitForExit();
                        copy.Join();
                        code = child.ExitCode;
                        lock (gate) current = null;
                    }
                    if (stopping.IsCancellationRequested || !Crashed(code)) return code;

                    if (ran.Elapsed >= Settled) delay = FirstDelay;
                    ErrorReport.Write(error, $"The site stopped unexpectedly. Starting it again in {Seconds(delay)}.", Why(code, crashText.ToString()));
                    error.Flush();
                    wait(delay, stopping.Token);
                    if (stopping.IsCancellationRequested) return code;
                    delay = delay * 2 > MaxDelay ? MaxDelay : delay * 2;
                    restart = true;
                }
            }
            finally
            {
                foreach (PosixSignalRegistration r in registrations) r.Dispose();
                Console.CancelKeyPress -= interrupt;
            }
        }

        private static string Seconds(TimeSpan delay) => delay.TotalSeconds == 1 ? "1 second" : $"{delay.TotalSeconds:0.#} seconds";

        private static Process Start(string binary, IReadOnlyList<string> args, bool restart)
        {
            var start = new ProcessStartInfo(binary)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            foreach (string a in args) start.ArgumentList.Add(a);
            start.Environment.Remove(SupervisorVariable);
            start.Environment[Variable] = restart ? Restarted : "1";
            // The child's errors come through a pipe: it colours them as it would at this terminal.
            if (!Console.IsErrorRedirected && Environment.GetEnvironmentVariable("NO_COLOR") == null && Environment.GetEnvironmentVariable("FORCE_COLOR") == null)
                start.Environment["FORCE_COLOR"] = "1";
            return Process.Start(start);
        }

        /// <summary>
        /// Passes the child's error output on, line by line, until the runtime starts its own report of a crash: that,
        /// and everything after it, is kept for the crash report instead.
        /// </summary>
        private static Thread CopyErrors(Process child, TextWriter error, StringBuilder crashText)
        {
            var thread = new Thread(() =>
            {
                StreamReader reader = child.StandardError;
                bool crashing = false;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (!crashing && IsRuntimeReport(line)) crashing = true;
                    if (crashing)
                    {
                        // Enough to see where it failed: a stack overflow repeats the same calls thousands of times.
                        if (crashText.Length < 64 * 1024) crashText.Append(line).Append('\n');
                        continue;
                    }
                    lock (error)
                    {
                        error.WriteLine(line);
                        error.Flush();
                    }
                }
            })
            { IsBackground = true, Name = "kscript serve errors" };
            thread.Start();
            return thread;
        }

        /// <summary>The first line of the runtime's own report of a crash, which is never shown as it is.</summary>
        internal static bool IsRuntimeReport(string line) =>
            line.StartsWith("Stack overflow.", StringComparison.Ordinal)
            || line.StartsWith("Unhandled exception.", StringComparison.Ordinal)
            || line.StartsWith("Fatal error.", StringComparison.Ordinal)
            || line.StartsWith("Process terminated.", StringComparison.Ordinal)
            || line.StartsWith("Out of memory.", StringComparison.Ordinal);

        /// <summary>Why the site stopped, as a KScript error. One kscript caused gets a crash report with what the runtime said.</summary>
        internal static KScriptException Why(int code, string crashText)
        {
            if (crashText.StartsWith("Stack overflow.", StringComparison.Ordinal))
                return new KScriptException("kscript ran out of stack space (too many calls inside each other, outside any KScript function).", ErrorReport.InternalType, new ChildCrash(crashText));
            if (crashText.StartsWith("Out of memory.", StringComparison.Ordinal) || code == 137 && crashText.Length == 0)
                return new KScriptException(code == 137
                    ? "The system stopped the site, most likely because the machine ran out of memory."
                    : "kscript ran out of memory.", ErrorTypes.Limit);
            if (crashText.Length > 0)
                return new KScriptException("kscript stopped because of an error it didn't handle.", ErrorReport.InternalType, new ChildCrash(crashText));
            return code switch
            {
                ExitCodes.Internal => new KScriptException("kscript stopped because of an error it didn't handle (it is shown above)."),
                > 128 and < 160 => new KScriptException($"The site was stopped by signal {code - 128}{SignalName(code - 128)}."),
                _ => new KScriptException($"The site ended with exit code {code}."),
            };
        }

        private static string SignalName(int signal) => signal switch
        {
            6 => " (SIGABRT)",
            9 => " (SIGKILL)",
            11 => " (SIGSEGV)",
            15 => " (SIGTERM)",
            _ => string.Empty,
        };

        /// <summary>What the runtime said as the child stopped: the crash report shows it where kscript's own trace goes.</summary>
        private sealed class ChildCrash : Exception
        {
            private readonly string text;

            public ChildCrash(string text) : base("The site's process stopped.") => this.text = text;

            public override string StackTrace => text.TrimEnd();
        }
    }
}
