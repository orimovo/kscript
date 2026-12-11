using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

using KScript.Projects;
using KScript.Runtime;

namespace KScript.Lean
{
    /// <summary>
    /// The kscript a release installs. It runs a plain script (<c>kscript tidy.kscript a b</c>) itself, and hands every
    /// other command, and any script it can't run exactly as kscript-full would, to kscript-full beside it, with the
    /// same arguments. A hand-over happens before any of the script has run, so nothing runs twice.
    /// </summary>
    internal static class Program
    {
        /// <summary>The full kscript's file name, beside this one.</summary>
        internal const string FullName = "kscript-full";

        static int Main(string[] args)
        {
            WorkingFolder.Remember();
            string self = Launcher.Self();
            // kscript-full asked this kscript to keep a production site up (see ServeSupervisor.Become): it starts
            // kscript-full beside it as the site, and waits. Holding a fraction of kscript-full's memory to do so.
            if (Environment.GetEnvironmentVariable(SiteSupervisor.SupervisorVariable) == "1" && Launcher.Full(self) is string full && File.Exists(full))
                return SiteSupervisor.Run(full, args, Console.Error);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex) ErrorReport.Write(Console.Error, ex);
            };
            if (Launcher.AnswersVersion(args, self))
            {
                // Older updaters verify this executable before unpacking its native companions.
                if (OperatingSystem.IsMacOS()) Console.OutputEncoding = System.Text.Encoding.UTF8;
                Console.WriteLine(Launcher.Version());
                return 0;
            }
            string script = LeanRun.Script(args, Environment.GetEnvironmentVariable, WorkingFolder.Current, self, out string text);
            if (script != null && LeanRun.Run(script, args[1..], text) is int code) return code;
            return Launcher.HandOver(args);
        }
    }

    /// <summary>Which scripts the lean kscript runs itself, and running them as kscript-full's RunScript does.</summary>
    internal static class LeanRun
    {
        /// <summary>
        /// The script to run here, or null to hand the command over. Only a script named first, with no options before
        /// it, outside any project (no kscript.json above it or the current folder, so no packages, environments,
        /// $config or pinned version), with no other version of KScript asked for and no JIT runtime asked for.
        /// </summary>
        internal static string Script(string[] args, Func<string, string> variable, string workingFolder, string self, out string text)
        {
            text = null;
            if (args.Length == 0 || args[0].StartsWith('-')) return null;
            string path = Path.GetFullPath(Path.Combine(workingFolder, args[0]));
            if (!File.Exists(path) || !KScript.Syntax.Markup.ScriptFiles.IsScript(path) || TestSettings.IsTestFileName(path)) return null;
            // KSCRIPT_USE, or kscript --jit's KSCRIPT_JIT=1: kscript-full decides what runs it.
            if (string.IsNullOrEmpty(variable(EnvironmentVariables.Switched))
                && (!string.IsNullOrEmpty(variable(EnvironmentVariables.Use)) || HasDefaultVersion(self))) return null;
            if (variable(EnvironmentVariables.Jit)?.Trim() is "1" or "true") return null;
            if (ProjectConfig.Find(Path.GetDirectoryName(path)) != null || ProjectConfig.Find(workingFolder) != null) return null;
            text = File.ReadAllText(path);
            if (NeedsFull(text)) return null;
            return path;
        }

        /// <summary>The packages this kscript holds: any other one is in kscript-full.</summary>
        internal static readonly HashSet<string> Packages = new(StringComparer.OrdinalIgnoreCase)
        {
            "KScript.Core", "KScript.Terminal", "KScript.Math", "KScript.IO", "KScript.Net",
        };

        /// <summary>
        /// True when the script's own text shows it goes to kscript-full: it names a package this kscript leaves out
        /// (an import, or a root element such as KScript.Window), or it is strict. Seen from the text, before the
        /// interpreter starts, so the hand-over costs almost nothing. A name in a comment or a string hands over too,
        /// which is only slower; a package imported by an imported file is still found by <see cref="Run"/>.
        /// </summary>
        internal static bool NeedsFull(string text)
        {
            for (int at = text.IndexOf("KScript.", StringComparison.Ordinal); at >= 0; at = text.IndexOf("KScript.", at + 8, StringComparison.Ordinal))
            {
                if (at > 0 && (char.IsLetterOrDigit(text[at - 1]) || text[at - 1] == '_')) continue;
                int end = at + 8;
                while (end < text.Length && char.IsAsciiLetter(text[end])) end++;
                if (end > at + 8 && !Packages.Contains(text.Substring(at, end - at))) return true;
            }
            if (!text.Contains("strict", StringComparison.Ordinal)) return false;
            foreach (Range line in text.AsSpan().Split('\n'))
            {
                ReadOnlySpan<char> code = text.AsSpan(line);
                int comment = code.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0) code = code[..comment];
                if (code.Trim().SequenceEqual("strict")) return true;
            }
            return false;
        }

        /// <summary>
        /// True when this computer has a default version from kscript version use, kept in the versions folder beside
        /// the installed kscript (see VersionStore.FolderFor in KScript.Cli).
        /// </summary>
        internal static bool HasDefaultVersion(string self)
        {
            if (self == null) return false;
            string dir = Path.GetDirectoryName(Path.GetFullPath(self));
            string parent = Path.GetDirectoryName(dir);
            string versions = parent != null && Path.GetFileName(parent) == "versions" ? parent
                : parent != null && Path.GetFileName(dir) == "bin" ? Path.Combine(parent, "versions")
                : Path.Combine(dir, "versions");
            return File.Exists(Path.Combine(versions, "default"));
        }

        /// <summary>
        /// Runs the script: its exit code, or null to hand it over, when it imports a package this kscript leaves out or
        /// is strict (the type checker is in kscript-full). Either is known once it is loaded, before it runs.
        /// </summary>
        internal static int? Run(string path, string[] scriptArgs, string text = null)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            var options = new InterpreterOptions { DeferCoreBindings = true };
            var host = KScriptHost.Console(deferInput: true);
            host.Arguments = scriptArgs;

            using var cancel = new System.Threading.CancellationTokenSource();
            options.Cancellation = cancel.Token;
            ConsoleCancelEventHandler stop = (_, e) =>
            {
                // The first Ctrl+C stops the script cleanly (finally blocks run); a second one ends the process.
                if (cancel.IsCancellationRequested) return;
                cancel.Cancel();
                e.Cancel = true;
            };
            Console.CancelKeyPress += stop;
            Func<string, string, IReadOnlyList<StrictProblem>> checker = StrictTypes.Checker;
            StrictTypes.Checker = (_, _) => throw new HandOver();
            try
            {
                var interpreter = new Interpreter(host, options: options);
                Module module;
                try
                {
                    module = text == null ? interpreter.Load(path) : interpreter.LoadText(text, path);
                }
                catch (HandOver)
                {
                    return null;
                }
                catch (KScriptException ex) when (ex.Type == ErrorTypes.Import)
                {
                    // A package left out of this kscript, or a real mistake: kscript-full says which.
                    return null;
                }
                // A local script can import a package that the entry file never mentions.
                // Check the resolved imports before any script runs, including imported scripts.
                foreach (Module loaded in interpreter.LoadedModules)
                    foreach (KScriptPackage package in loaded.Packages)
                        if (!Packages.Contains(package.Name)) return null;
                StrictTypes.Checker = checker;
                return interpreter.Run(module);
            }
            catch (Exception ex) when (cancel.IsCancellationRequested && (ex is OperationCanceledException || ex is KScriptException { Type: "Cancelled" }))
            {
                return ExitCodes.Interrupted;
            }
            catch (Exception ex) when (ex is not ControlSignal)
            {
                // As kscript-full's RunScript reports it.
                Console.Out.Flush();
                string report = ErrorReport.Format(ex);
                if (ex is KScriptException { File: not null, Line: > 0 } at && report.StartsWith(at.Location + ": ", StringComparison.Ordinal)
                    && Environment.GetEnvironmentVariable(EnvironmentVariables.ErrorPaths) == "full")
                {
                    report = Path.GetFullPath(at.File) + report.Substring(Path.GetFileName(at.File).Length);
                }
                ErrorReport.WriteMessage(Console.Error, report);
                return ErrorReport.ToKScript(ex).Type == ErrorReport.InternalType ? ExitCodes.Internal : ExitCodes.ScriptError;
            }
            finally
            {
                StrictTypes.Checker = checker;
                Console.CancelKeyPress -= stop;
            }
        }

        /// <summary>Thrown by the strict checker stand-in: a strict script goes to kscript-full, which checks it.</summary>
        private sealed class HandOver : Exception
        {
        }
    }

    /// <summary>Starting kscript-full with the same command.</summary>
    internal static class Launcher
    {
        /// <summary>This kscript's own file, through any symlink (/usr/local/bin/kscript to ~/.kscript/bin/kscript).</summary>
        internal static string Self()
        {
            string path = Environment.ProcessPath;
            if (path == null) return null;
            try
            {
                if (new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is FileSystemInfo target) return target.FullName;
            }
            catch (IOException)
            {
            }
            return path;
        }

        /// <summary>
        /// True for <c>kscript --version</c> with no kscript-full beside this kscript: it says its own version. The
        /// kscript update of every release before this one starts a downloaded kscript on its own to check it works,
        /// so the lean kscript must answer without kscript-full. With kscript-full there, it answers, as it would
        /// another version chosen with kscript version use.
        /// </summary>
        internal static bool AnswersVersion(string[] args, string self) =>
            args.Length == 1 && args[0] == "--version" && Full(self) is string full && !File.Exists(full);

        /// <summary>The version this kscript was built as (a release passes it from the tag), as kscript-full prints it.</summary>
        internal static string Version()
        {
            var assembly = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(Launcher).Assembly;
            string informational = System.Reflection.CustomAttributeExtensions
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion
                ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            int plus = informational.IndexOf('+');
            return plus >= 0 ? informational.Substring(0, plus) : informational;
        }

        internal static string Full(string self) =>
            self == null ? null : Path.Combine(Path.GetDirectoryName(self), Program.FullName + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));

        /// <summary>
        /// Runs kscript-full with <paramref name="args"/>, telling it which kscript started it (KSCRIPT_LAUNCHER, so
        /// kscript update replaces this one). On Linux and macOS this process becomes kscript-full; on Windows it waits
        /// for it and gives back its exit code.
        /// </summary>
        internal static int HandOver(string[] args)
        {
            string self = Self();
            string full = Full(self);
            if (full == null || !File.Exists(full))
            {
                ErrorReport.WriteMessage(Console.Error, $"kscript-full is missing beside {self ?? "kscript"}. Install kscript again: https://kscript.orimovo.co.uk/guide/install/");
                return ExitCodes.Internal;
            }
            if (!OperatingSystem.IsWindows())
            {
                Exec(full, args, self);
                // Only reached when exec failed: start it as a child instead.
            }
            var start = new ProcessStartInfo(full) { UseShellExecute = false };
            foreach (string a in args) start.ArgumentList.Add(a);
            start.Environment[EnvironmentVariables.Launcher] = self;
            // Ctrl+C reaches both processes: kscript-full decides what it does.
            Console.CancelKeyPress += (_, e) => e.Cancel = true;
            using Process child = Process.Start(start);
            child.WaitForExit();
            return child.ExitCode;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int execve(string path, string[] argv, string[] envp);

        private static void Exec(string full, string[] args, string self)
        {
            var argv = new string[args.Length + 2];
            argv[0] = full;
            Array.Copy(args, 0, argv, 1, args.Length);
            var envp = new List<string>();
            foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            {
                if ((string)e.Key != EnvironmentVariables.Launcher) envp.Add($"{e.Key}={e.Value}");
            }
            envp.Add($"{EnvironmentVariables.Launcher}={self}");
            envp.Add(null);
            Console.Out.Flush();
            execve(full, argv, envp.ToArray());
        }
    }
}
