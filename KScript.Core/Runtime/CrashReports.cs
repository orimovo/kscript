using System.Runtime.CompilerServices;
using System.Text;

namespace KScript.Runtime
{
    /// <summary>
    /// Where an Internal error (a bug in kscript, not in the script) keeps what a maintainer needs to fix it: kscript's
    /// own trace of where it failed, which the person never sees on screen. One file per error, in
    /// <c>~/.kscript/crash-reports</c> (<c>%LOCALAPPDATA%\kscript\crash-reports</c> on Windows), the newest
    /// <see cref="Kept"/> kept. The error message points at the file so it can go with a bug report.
    /// </summary>
    public static class CrashReports
    {
        /// <summary>How many reports are kept; older ones are deleted as new ones are written.</summary>
        public const int Kept = 20;

        /// <summary>The folder reports go in. Null writes none (the message then only asks for a report).</summary>
        public static string Folder { get; set; } = DefaultFolder();

        // The report each error was saved to, so an error printed twice (a log and the screen) is saved once.
        private static readonly ConditionalWeakTable<Exception, string> saved = new ConditionalWeakTable<Exception, string>();

        private static string DefaultFolder()
        {
            try
            {
                return OperatingSystem.IsWindows()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kscript", "crash-reports")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kscript", "crash-reports");
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Writes the report for <paramref name="ex"/> (once) and gives its path, or null when it couldn't be written.</summary>
        internal static string Save(Exception ex, KScriptException error)
        {
            if (Folder is not string folder) return null;
            lock (saved)
            {
                if (saved.TryGetValue(ex, out string done)) return done;
                try
                {
                    Directory.CreateDirectory(folder);
                    string name = $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N").Substring(0, 6)}.txt";
                    string path = Path.Combine(folder, name);
                    File.WriteAllText(path, Text(ex, error));
                    saved.AddOrUpdate(ex, path);
                    Prune(folder);
                    return path;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <summary>What a report holds: the version and system, the error as the person saw it, and kscript's own trace.</summary>
        internal static string Text(Exception ex, KScriptException error)
        {
            var text = new StringBuilder();
            text.Append("kscript crash report\n");
            text.Append("Version: ").Append(Timing.TimingReport.KScriptVersion).Append('\n');
            text.Append("System: ").Append(System.Runtime.InteropServices.RuntimeInformation.OSDescription)
                .Append(' ').Append(System.Runtime.InteropServices.RuntimeInformation.OSArchitecture).Append('\n');
            text.Append("Time: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture)).Append("\n\n");
            text.Append(error.ToString()).Append(CallChain.Text(error, all: true)).Append("\n\n");
            text.Append("Where it failed inside kscript:\n");
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (e != ex) text.Append("--- inner ---\n");
                text.Append(e.GetType().FullName).Append(": ").Append(e.Message).Append('\n');
                if (e.StackTrace != null) text.Append(e.StackTrace.TrimEnd()).Append('\n');
            }
            return text.ToString();
        }

        private static void Prune(string folder)
        {
            FileInfo[] reports = new DirectoryInfo(folder).GetFiles("crash-*.txt");
            if (reports.Length <= Kept) return;
            foreach (FileInfo old in reports.OrderByDescending(f => f.LastWriteTimeUtc).Skip(Kept))
            {
                try { old.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
