using KScript.Syntax.Markup;

namespace KScript.Runtime.Dependencies
{
    /// <summary>A declared value that knows where it was declared, so reaching it can be recorded.</summary>
    public interface IDeclaredSource
    {
        /// <summary>The script it was declared in.</summary>
        Module DeclaredIn { get; }

        /// <summary>An offset inside its declaration.</summary>
        int DeclaredAt { get; }
    }

    /// <summary>
    /// What some code reached while it ran: for each file, the declarations it reached (<c>fn:greet</c>) and
    /// <see cref="SourceFingerprint.Rest"/> when it loaded the file (or read a file that isn't a script).
    /// </summary>
    public sealed class DependencySet
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, HashSet<string>> parts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        public void Add(string path, string key)
        {
            lock (gate)
            {
                if (!parts.TryGetValue(path, out HashSet<string> keys)) parts[path] = keys = new HashSet<string>(StringComparer.Ordinal);
                keys.Add(key);
            }
        }

        /// <summary>Adds everything another set reached.</summary>
        public void AddAll(DependencySet other)
        {
            if (other == null || ReferenceEquals(other, this)) return;
            foreach ((string path, IReadOnlyCollection<string> keys) in other.Files)
            {
                foreach (string key in keys) Add(path, key);
            }
        }

        /// <summary>The files reached, with the parts of each.</summary>
        public IReadOnlyDictionary<string, IReadOnlyCollection<string>> Files
        {
            get
            {
                lock (gate)
                {
                    return parts.ToDictionary(p => p.Key, p => (IReadOnlyCollection<string>)p.Value.OrderBy(k => k, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
                }
            }
        }
    }

    /// <summary>
    /// Records what running code reaches, for <c>kscript test</c> to rerun only the tests a change affects. Set
    /// <see cref="Current"/> and run: the interpreter notes each script it loads, each function and method it calls,
    /// each declared type it uses, and each file packages read on its behalf. With no current set, nothing is recorded.
    /// The set flows to threads the code starts.
    /// </summary>
    public static class DependencyTrace
    {
        private static readonly AsyncLocal<DependencySet> current = new AsyncLocal<DependencySet>();

        // Whether a set was ever made current: until then there is nothing to look up on every call.
        private static volatile bool used;

        /// <summary>Where what runs now is recorded, or null.</summary>
        public static DependencySet Current
        {
            get => current.Value;
            set
            {
                if (value != null) used = true;
                current.Value = value;
            }
        }

        /// <summary>A script was loaded: its imports, constants and top-level code are now in play.</summary>
        public static void Loaded(Module module)
        {
            if (current.Value is DependencySet set && UserFile(module?.Path)) set.Add(module.Path, SourceFingerprint.Rest);
        }

        /// <summary>A file other than a script was read, such as a page template, a config file or test data.</summary>
        public static void Read(string path)
        {
            if (current.Value is DependencySet set && !string.IsNullOrEmpty(path))
            {
                string full = System.IO.Path.GetFullPath(path);
                if (UserFile(full)) set.Add(full, SourceFingerprint.Rest);
            }
        }

        /// <summary>Reads a file's text, noting that it was read.</summary>
        public static string ReadText(string path)
        {
            Read(path);
            return File.ReadAllText(path);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, long Length, string Text, long Checked)> KeptTexts =
            new(StringComparer.Ordinal);

        /// <summary>
        /// As <see cref="ReadText"/>, but keeps the text while the file's last-write time and size stay the same,
        /// so a page read on every request costs one look at the file rather than a read. Null if there's no file.
        /// </summary>
        public static string ReadTextKept(string path) => ReadTextKept(path, RecheckMs(path));

        /// <summary>As <see cref="ReadTextKept(string)"/>, taking the file as unchanged for <paramref name="recheckMs"/> after a look.</summary>
        internal static string ReadTextKept(string path, long recheckMs)
        {
            long now = recheckMs > 0 ? Environment.TickCount64 : 0;
            if (now > 0 && KeptTexts.TryGetValue(path, out var known) && known.Checked > 0 && now < known.Checked + recheckMs)
            {
                Read(path);
                return known.Text;
            }
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            Read(path);
            DateTime written = info.LastWriteTimeUtc;
            long length = info.Length;
            if (KeptTexts.TryGetValue(path, out var kept) && kept.Written == written && kept.Length == length)
            {
                if (now > 0) KeptTexts[path] = kept with { Checked = now };
                return kept.Text;
            }
            string text = File.ReadAllText(path);
            if (KeptTexts.Count >= 2000) KeptTexts.Clear();
            KeptTexts[path] = (written, length, text, now);
            return text;
        }

        /// <summary>
        /// How long a file under <paramref name="folder"/> that was looked at is taken as unchanged before it is looked
        /// at again, in milliseconds. Files are looked at every time unless a folder of theirs is set here: a
        /// production server sets a second for its site, as PHP's opcache does, since looking at every file on every
        /// request costs more than the request.
        /// </summary>
        public static void RecheckUnder(string folder, long ms)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            lock (RecheckLock)
            {
                var folders = new List<(string, long)>(recheckFolders.Where(f => f.Folder != root));
                if (ms > 0) folders.Add((root, ms));
                recheckFolders = folders.ToArray();
            }
        }

        private static readonly object RecheckLock = new();
        private static (string Folder, long Ms)[] recheckFolders = Array.Empty<(string, long)>();

        /// <summary>How long a file at <paramref name="path"/> is taken as unchanged after a look (see <see cref="RecheckUnder"/>): 0 for not at all.</summary>
        public static long RecheckMs(string path)
        {
            var folders = recheckFolders;
            if (folders.Length == 0 || path == null) return 0;
            foreach (var (folder, ms) in folders)
            {
                if (path.StartsWith(folder, StringComparison.Ordinal) || path.Length + 1 == folder.Length && folder.StartsWith(path, StringComparison.Ordinal)) return ms;
            }
            return 0;
        }

        /// <summary>Reads a file's lines, noting that it was read.</summary>
        public static string[] ReadLines(string path)
        {
            Read(path);
            return File.ReadAllLines(path);
        }

        /// <summary>Reads a file's bytes, noting that it was read.</summary>
        public static byte[] ReadBytes(string path)
        {
            Read(path);
            return File.ReadAllBytes(path);
        }

        /// <summary>Code ran inside the top-level declaration of <paramref name="module"/> that holds <paramref name="offset"/>.</summary>
        public static void Reached(Module module, int offset)
        {
            if (!used || current.Value is not DependencySet set || !UserFile(module?.Path) || module.Root == null) return;
            if (module.DeclarationAt(offset) is string key) set.Add(module.Path, key);
        }

        /// <summary>A declared value (a type, model, enum, error or job) was used.</summary>
        public static void Reached(object declared)
        {
            if (current.Value != null && declared is IDeclaredSource source && source.DeclaredIn != null) Reached(source.DeclaredIn, source.DeclaredAt);
        }

        private static bool UserFile(string path) => path != null && !PackageSource.IsSource(path);
    }
}
