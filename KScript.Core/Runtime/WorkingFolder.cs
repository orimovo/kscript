namespace KScript.Runtime
{
    /// <summary>
    /// The folder kscript is working in. Unlike <see cref="Directory.GetCurrentDirectory"/>, it copes with that folder
    /// being deleted or replaced while kscript runs (an editor or a build that recreates the project folder, say): it
    /// goes back to the same path when a folder is there again, and otherwise throws a KScript error that says what
    /// happened instead of a .NET exception.
    /// </summary>
    public static class WorkingFolder
    {
        private static string remembered;

        /// <summary>The folder noted by <see cref="Remember"/> (or the first time <see cref="Current"/> was read).</summary>
        internal static string Remembered => remembered;

        /// <summary>
        /// Notes the folder kscript started in, so <see cref="Current"/> can go back to it. The CLI calls this first
        /// thing. When the folder is already gone, the shell's PWD is used.
        /// </summary>
        public static void Remember()
        {
            try { remembered = Directory.GetCurrentDirectory(); }
            catch (Exception ex) when (IsMissingFolder(ex)) { remembered = Environment.GetEnvironmentVariable("PWD"); }
        }

        /// <summary>The working folder's full path. See the class summary for what happens when it no longer exists.</summary>
        public static string Current
        {
            get
            {
                try
                {
                    string current = Directory.GetCurrentDirectory();
                    remembered ??= current;
                    return current;
                }
                catch (Exception ex) when (IsMissingFolder(ex))
                {
                    return Recover(ex);
                }
            }
        }

        /// <summary>
        /// Makes sure the working folder still exists, going back to the remembered path when it was replaced.
        /// kscript serve calls it (through <see cref="CheckNowAndThen"/>) before requests, so a recreated project folder keeps being served.
        /// </summary>
        public static void Check() => _ = Current;

        // When CheckNowAndThen last found the folder there (Environment.TickCount64).
        private static long checkedAt = -1_000_000;

        /// <summary>
        /// <see cref="Check"/> at most ten times a second: kscript serve calls this before each request, and reading
        /// the working folder is a system call and a new string each time. A folder that is missing is looked at again
        /// on every call until it is back.
        /// </summary>
        public static void CheckNowAndThen()
        {
            long now = Environment.TickCount64;
            if (now - Volatile.Read(ref checkedAt) < CheckEvery) return;
            Check();
            Volatile.Write(ref checkedAt, now);
        }

        /// <summary>How long <see cref="CheckNowAndThen"/> trusts its last look, in milliseconds.</summary>
        internal const int CheckEvery = 100;

        private static string Recover(Exception ex)
        {
            string path = remembered;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
            {
                Directory.SetCurrentDirectory(path);
                return path;
            }
            throw Missing(path, ex);
        }

        /// <summary>The error for a working folder that no longer exists.</summary>
        internal static KScriptException Missing(string path, Exception inner = null) => new KScriptException(
            (string.IsNullOrEmpty(path) ? "The folder kscript was started in" : $"The folder kscript was started in ({path})")
            + " no longer exists: it was deleted, moved or replaced. Go to a folder that exists (cd) and run the command again.",
            ErrorTypes.FileNotFound, inner);

        /// <summary>True for the exceptions .NET throws when the working folder is gone.</summary>
        internal static bool IsMissingFolder(Exception ex) => ex is FileNotFoundException || ex is DirectoryNotFoundException || ex is IOException || ex is UnauthorizedAccessException;
    }
}
