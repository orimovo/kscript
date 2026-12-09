using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

using KScript.Runtime;

namespace KScript.Updates
{
    /// <summary>
    /// Runs another kscript in this one's place, with the same arguments, working folder, environment (plus a few
    /// variables) and terminal. On Linux and macOS the process is replaced (execve), so the process id, signals,
    /// Ctrl+C and a container's PID 1 behave exactly as if the other kscript had been started directly. On Windows,
    /// or if that fails, the other kscript runs as a child: this one waits, forwards termination and its exit code,
    /// and the child never outlives it.
    /// </summary>
    internal static unsafe class ProcessHandover
    {
        public static int Run(string binary, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> variables)
        {
            Console.Out.Flush();
            Console.Error.Flush();
            // Returns only when the process could not be replaced.
            if (!OperatingSystem.IsWindows()) ChildProcesses.Exec(binary, args, variables);
            return RunChild(binary, args, variables);
        }

        /// <summary>
        /// Runs <paramref name="binary"/> as a child in the same terminal and returns its exit code. Ctrl+C reaches both
        /// through the terminal (or console), so this one only waits; SIGTERM, SIGHUP and SIGQUIT sent to this one alone
        /// are passed on. On Windows the child is in a job that ends it if this process is ended.
        /// </summary>
        internal static int RunChild(string binary, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> variables)
        {
            var start = new ProcessStartInfo(binary) { UseShellExecute = false };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            foreach (var v in variables) start.Environment[v.Key] = v.Value;

            ConsoleCancelEventHandler wait = (_, e) => e.Cancel = true;
            Console.CancelKeyPress += wait;
            var registrations = new List<PosixSignalRegistration>();
            try
            {
                using Process process = Process.Start(start);
                if (OperatingSystem.IsWindows()) ChildProcesses.EndWithThisProcess(process);
                foreach (PosixSignal signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGQUIT })
                {
                    registrations.Add(PosixSignalRegistration.Create(signal, context =>
                    {
                        context.Cancel = true;
                        // A Windows console sends its events to every process attached to it, the child included.
                        if (!OperatingSystem.IsWindows()) ChildProcesses.Forward(process.Id, context.Signal);
                    }));
                }
                process.WaitForExit();
                return process.ExitCode;
            }
            finally
            {
                foreach (PosixSignalRegistration r in registrations) r.Dispose();
                Console.CancelKeyPress -= wait;
            }
        }
    }
}
