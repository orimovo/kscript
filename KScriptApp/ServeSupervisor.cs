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
    /// Keeps <c>kscript serve</c> up: whether a site runs in a child process that is started again when it crashes (in
    /// production, or when <c>serve.restart</c> asks for it), and which process waits for it. The waiting itself is
    /// <see cref="SiteSupervisor"/>'s.
    /// </summary>
    internal static class ServeSupervisor
    {
        internal const string Variable = SiteSupervisor.Variable;
        internal const string SupervisorVariable = SiteSupervisor.SupervisorVariable;
        internal const string Restarted = SiteSupervisor.Restarted;

        /// <summary>How long the site must stay up for the wait to go back to the first one (see <see cref="SiteSupervisor"/>).</summary>
        internal static TimeSpan Settled
        {
            get => SiteSupervisor.Settled;
            set => SiteSupervisor.Settled = value;
        }

        internal static bool Crashed(int code) => SiteSupervisor.Crashed(code);

        internal static int Run(string binary, IReadOnlyList<string> args, TextWriter error, Action<TimeSpan, CancellationToken> wait = null) =>
            SiteSupervisor.Run(binary, args, error, wait);

        /// <summary>
        /// Whether this kscript serve should run the site in a child and look after it: serve.restart on_failure, or
        /// production when serve.restart isn't set, unless this is already the child.
        /// </summary>
        internal static bool Wanted(string restart, bool production, Func<string, string> variable) =>
            string.IsNullOrEmpty(variable(Variable)) && (restart ?? (production ? Projects.ServeSettings.OnFailure : Projects.ServeSettings.No)) == Projects.ServeSettings.OnFailure;

        /// <summary>
        /// Turns this kscript into the supervisor of a site started with <paramref name="args"/>. On Linux and macOS
        /// the process is replaced by a fresh one that does only that (see <see cref="IsSupervisor"/>): the small
        /// kscript a release installs beside kscript-full when it is there (<see cref="SmallSupervisor"/>), else this
        /// kscript again, so it holds little rather than everything kscript serve loaded to get here. On Windows, or if
        /// that fails, this process supervises.
        /// </summary>
        internal static int Become((string Binary, string[] Before) launcher, IReadOnlyList<string> args, TextWriter error)
        {
            var command = new List<string>(launcher.Before);
            command.AddRange(args);
            if (!OperatingSystem.IsWindows())
            {
                Console.Out.Flush();
                error.Flush();
                var supervising = new Dictionary<string, string> { [SupervisorVariable] = "1" };
                if (SmallSupervisor(launcher, File.Exists) is string small) ChildProcesses.Exec(small, command, supervising);
                ChildProcesses.Exec(launcher.Binary, command, supervising);
            }
            return Run(launcher.Binary, command, error);
        }

        /// <summary>
        /// The small kscript beside this kscript-full (a release installs both in one folder), which runs the supervisor
        /// in about a third of the memory kscript-full does (it leaves out the web server, editor, databases and desktop
        /// UI) and starts kscript-full beside it as the site. Null when this isn't kscript-full started as itself (a
        /// build run with dotnet, or one named otherwise), or there is no small kscript beside it.
        /// </summary>
        internal static string SmallSupervisor((string Binary, string[] Before) launcher, Func<string, bool> exists)
        {
            if (launcher.Before.Length > 0) return null;
            string name = Path.GetFileName(launcher.Binary);
            bool windows = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(Path.GetFileNameWithoutExtension(name), FullName, StringComparison.Ordinal)) return null;
            string small = Path.Combine(Path.GetDirectoryName(launcher.Binary) ?? ".", SmallName + (windows ? ".exe" : string.Empty));
            return exists(small) ? small : null;
        }

        /// <summary>kscript-full's file name, and the small kscript's beside it (see KScriptLean).</summary>
        internal const string FullName = "kscript-full", SmallName = "kscript";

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

    }
}
