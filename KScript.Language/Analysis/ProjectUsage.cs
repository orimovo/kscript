using KScript.Language.Catalog;
using KScript.Projects;
using KScript.Syntax.Markup;

namespace KScript.Language.Analysis
{
    /// <summary>
    /// What the rest of a project uses from one script: the names other files call, and the files that import it. Each
    /// is worked out when first asked, and a name only from the files whose text mentions it, so a check that asks about
    /// one function doesn't analyse every file that could reach the script.
    /// </summary>
    public sealed class ProjectUses
    {
        private readonly Func<string, bool, bool> uses;
        private readonly Func<List<string>> importers;
        private readonly Dictionary<string, bool> answers = new Dictionary<string, bool>(StringComparer.Ordinal);
        private List<string> importerList;

        internal ProjectUses(Func<string, bool, bool> uses, Func<List<string>> importers)
        {
            this.uses = uses;
            this.importers = importers;
        }

        internal static ProjectUses None { get; } = new ProjectUses((_, _) => false, () => new List<string>());

        /// <summary>Every name counts as used elsewhere, and nothing imports the script: for a file that doesn't parse yet.</summary>
        internal static ProjectUses All { get; } = new ProjectUses((_, _) => true, () => new List<string>());

        /// <summary>
        /// True when another file in the project uses the function, constant or method of the script that
        /// <paramref name="name"/> names (its <c>ProjectUseName</c>: <c>slugify</c>, <c>Entry-&gt;describe</c>, <c>Entry.value</c>).
        /// With <paramref name="function"/>, the name is a function's: a <c>$name</c> variable, a <c>.name</c> or
        /// <c>-&gt;name</c> member or a <c>name:</c> argument spells the word without using it.
        /// </summary>
        public bool Uses(string name, bool function = false)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string key = function ? name + "\0fn" : name;
            if (!answers.TryGetValue(key, out bool used))
            {
                answers[key] = used = uses(name, function);
            }
            return used;
        }

        /// <summary>The files in the project that import the script: scripts first, then pages.</summary>
        public IReadOnlyList<string> Importers => importerList ??= importers();
    }

    /// <summary>
    /// Finds the files in a project that use a script's functions, so that a function only another file calls (a
    /// library function, a controller named in a route file) doesn't count as unused. The project is the folder with
    /// the nearest kscript.json and everything under it. Without one, a site folder (with _layout.html, _components or
    /// _layouts) is the project, so a lib/ script its pages call counts as used; any other script is checked against
    /// the other files in its own folder. Files that can't mention the script by name are skipped without being analysed, and
    /// the uses found in each file are kept until its text (or the script's) changes.
    /// </summary>
    public static class ProjectUsage
    {
        /// <summary>The most files looked at in one project, so a huge folder can't stall the editor.</summary>
        internal static int MaxFiles = 2000;

        private static readonly string[] Extensions = { ".kscript", ".ks.xml", ".html", ".htm", ".md" };

        private static readonly HashSet<string> SkippedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules" };

        internal static int CacheLimit = 4096;

        private static readonly object Gate = new object();

        // By importer and script: the texts the importer's uses of the script were worked out from, and those uses. Kept
        // per script, so working on two files that one file imports doesn't throw away the answers for the other.
        private static readonly Dictionary<(string File, string Target), (string Text, string TargetText, HashSet<(string Path, string Name)> Uses)> Cache =
            new Dictionary<(string, string), (string, string, HashSet<(string, string)>)>();

        // By importer: its text and the files it imports, which don't depend on what is in them.
        private static readonly Dictionary<string, (string Text, HashSet<string> Imports)> ImportsCache =
            new Dictionary<string, (string, HashSet<string>)>(StringComparer.Ordinal);

        /// <summary>
        /// What the other files of <paramref name="path"/>'s project use from it. <paramref name="text"/> is its
        /// current text (which may not be saved yet).
        /// </summary>
        public static ProjectUses Find(string path, string text, IFileSystem files, LanguageCatalog catalog = null)
        {
            if (string.IsNullOrEmpty(path))
            {
                return ProjectUses.None;
            }
            files ??= DiskFileSystem.Instance;
            string target = Path.GetFullPath(path);
            string folder = Path.GetDirectoryName(target);
            string root = ProjectRoot(folder, files) ?? TemplateContracts.FindSiteRoot(files, folder);
            string stem = Path.GetFileName(target).Split('.')[0];

            var texts = new List<(string File, string Text)>();
            foreach (string file in ProjectFiles(root ?? folder, recursive: root != null, files))
            {
                if (!SamePath(file, target) && files.ReadToScan(file) is string other)
                {
                    texts.Add((file, other));
                }
            }
            HashSet<string> reaching = Reaching(texts, stem, files, DeclaredTypeNames(target, text));

            // The files that may use the script, each with whether it is a component template of the script.
            var candidates = new List<(string File, string Text, bool Companion)>();
            foreach ((string file, string other) in texts)
            {
                // Component templates import their companion automatically and may never spell its filename.
                bool companion = MarkupParser.KindFromPath(file) != DocumentKind.Script
                    && SamePath(TemplateContracts.CompanionFile(files, file), target);
                if (companion || reaching.Contains(file))
                {
                    candidates.Add((file, other, companion));
                }
            }

            bool Uses(string name, bool function)
            {
                // A file can only use a name it spells: a call, a method call or a field read writes the name. The one
                // exception is a <Resource> route, which reaches a controller's index, store, show, update and destroy.
                string word = SpelledName(name);
                string resource = Analyzer.ResourceActions.Contains(name, StringComparer.Ordinal) ? "Resource" : null;
                // A method is called on a value: ->name, ?->name, .name inside a type, or |> name.
                System.Text.RegularExpressions.Regex call = name.Contains("->", StringComparison.Ordinal)
                    ? new System.Text.RegularExpressions.Regex(@"(->|\.|\|>)\s*" + System.Text.RegularExpressions.Regex.Escape(word) + @"(?![A-Za-z0-9_])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    : null;
                // A function of the script is used by its bare name (value(), @value, @alias.value(), |> value). A $value
                // variable, a .value, $row.value or ->value member, a value: argument or field, another fn value()
                // declared, a comment line and a string's text share the word without using it. Without this, a script
                // whose function has a common name (value, reads) has every file that writes the word analysed. Only
                // .kscript files are read this way, where a name is spelled as written.
                System.Text.RegularExpressions.Regex bare = call == null && function && name.IndexOf('.') < 0
                    ? new System.Text.RegularExpressions.Regex(@"(?<![A-Za-z0-9_$>])(?<!\$[A-Za-z0-9_.]*\.)(?<!(^|[\s(\[{,])\.)(?<!\bfn[ \t]+)" + System.Text.RegularExpressions.Regex.Escape(word) + @"(?![A-Za-z0-9_:])", System.Text.RegularExpressions.RegexOptions.Multiline)
                    : null;
                foreach ((string file, string other, _) in candidates)
                {
                    bool mentions = other.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
                    files.Scanned(file, word, mentions);
                    if (mentions && ((call != null && !call.IsMatch(other))
                        || (bare != null && file.EndsWith(".kscript", StringComparison.OrdinalIgnoreCase) && !bare.IsMatch(WithoutWording(other)))))
                    {
                        // The word is there but not as a use: kept as an answer only while the file's text stays the same.
                        files.Used(file, other);
                        mentions = false;
                    }
                    if (!mentions && resource != null)
                    {
                        mentions = other.IndexOf(resource, StringComparison.OrdinalIgnoreCase) >= 0;
                        files.Scanned(file, resource, mentions);
                    }
                    if (!mentions)
                    {
                        continue;
                    }
                    files.Used(file, other);
                    if (UsesOf(file, other, target, text, files, catalog).Any(u => u.Name == name && SamePath(u.Path, target)))
                    {
                        return true;
                    }
                }
                return false;
            }

            List<string> Importers()
            {
                var found = new List<string>();
                foreach ((string file, string other, bool companion) in candidates)
                {
                    files.Used(file, other);
                    if (companion || ImportsOf(file, other, target, text, files, catalog).Any(i => SamePath(i, target)))
                    {
                        found.Add(file);
                    }
                }
                // Scripts first, then pages, so a message names a script that imports it.
                List<string> scripts = found.Where(f => MarkupParser.KindFromPath(f) == DocumentKind.Script).ToList();
                return scripts.Concat(found.Except(scripts)).ToList();
            }

            return new ProjectUses(Uses, Importers);
        }

        /// <summary>A line that is only a comment, a single-quoted string, or a double-quoted one with nothing put in it.</summary>
        private static readonly System.Text.RegularExpressions.Regex Wording =
            new System.Text.RegularExpressions.Regex(@"^[ \t]*//.*$|'[^'\n]*'|""[^""{}\n]*""", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// A script's text with its wording emptied: each line that holds only a comment (a doc comment, say), and the
        /// text of each string that runs no code. A string with { } in it is kept whole, since what it puts in is code.
        /// </summary>
        private static string WithoutWording(string text) => Wording.Replace(text, string.Empty);

        /// <summary>The name as another file writes it: a method's or field's own name, without its type.</summary>
        private static string SpelledName(string name)
        {
            int arrow = name.LastIndexOf("->", StringComparison.Ordinal);
            int dot = name.LastIndexOf('.');
            int cut = Math.Max(arrow < 0 ? -1 : arrow + 2, dot < 0 ? -1 : dot + 1);
            return cut > 0 ? name.Substring(cut) : name;
        }

        /// <summary>
        /// The files that may use the script: those that mention its name, and those that mention a file that does, and
        /// so on. A value's type can come from a script the caller never names: main imports lib/zoo, whose make()
        /// returns a Zebra from types/zebra, so main's ->shown() is a use of zebra's method. Only files found this way are
        /// analysed, so the search stays a text scan for the rest.
        /// </summary>
        private static HashSet<string> Reaching(List<(string File, string Text)> texts, string stem, IFileSystem files, IEnumerable<string> typeNames)
        {
            var reaching = new HashSet<string>(StringComparer.Ordinal);
            var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { stem };
            var pending = new Queue<string>();
            pending.Enqueue(stem);
            // A project native type file is used without an import, by the names of the types it declares.
            foreach (string name in typeNames)
            {
                if (stems.Add(name)) pending.Enqueue(name);
            }
            while (pending.Count > 0)
            {
                string name = pending.Dequeue();
                foreach ((string file, string text) in texts)
                {
                    if (reaching.Contains(file))
                    {
                        continue;
                    }
                    bool found = text.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
                    files.Scanned(file, name, found);
                    if (!found)
                    {
                        continue;
                    }
                    reaching.Add(file);
                    string next = Path.GetFileName(file).Split('.')[0];
                    if (next.Length > 0 && stems.Add(next))
                    {
                        pending.Enqueue(next);
                    }
                }
            }
            return reaching;
        }

        /// <summary>
        /// The types and enums a project native type file declares, which other files use by name without importing it
        /// (the natives folder, or kscript.json's "natives"). Empty for any other file.
        /// </summary>
        private static IEnumerable<string> DeclaredTypeNames(string target, string text)
        {
            string projectFile = KScript.Projects.ProjectConfig.Find(Path.GetDirectoryName(target));
            if (projectFile == null || string.IsNullOrEmpty(text)) return Enumerable.Empty<string>();
            try
            {
                KScript.Projects.ProjectConfig config = KScript.Projects.ProjectConfig.Load(projectFile);
                if (!config.NativeFiles().Any(f => SamePath(f, target))) return Enumerable.Empty<string>();
            }
            catch (KScript.Projects.ProjectConfigException)
            {
                return Enumerable.Empty<string>();
            }
            MarkupElement root = MarkupParser.Parse(new KScript.Syntax.Text.SourceText(text), MarkupParser.KindFromPath(target), target).RootElements.FirstOrDefault();
            return root?.ChildElements.Where(e => e.Name is "type" or "enum").Select(e => e.GetAttributeValue("name")?.Trim())
                .Where(n => !string.IsNullOrEmpty(n)).ToList() ?? new List<string>();
        }

        /// <summary>Forgets every file's cached uses (for tests).</summary>
        internal static void ClearCache()
        {
            lock (Gate)
            {
                Cache.Clear();
                ImportsCache.Clear();
            }
        }

        /// <summary>
        /// What <paramref name="file"/> uses from other files, worked out with the script's text as it is now: its
        /// functions' return types and its types can change what the file's calls reach.
        /// </summary>
        private static HashSet<(string Path, string Name)> UsesOf(string file, string text, string target, string targetText, IFileSystem files, LanguageCatalog catalog)
        {
            string key = Path.GetFullPath(file);
            lock (Gate)
            {
                if (Cache.TryGetValue((key, target), out var cached) && cached.Text == text && cached.TargetText == targetText)
                {
                    return cached.Uses;
                }
            }
            return Analyse(key, file, text, target, targetText, files, catalog).Uses;
        }

        /// <summary>
        /// The files <paramref name="file"/> imports. Which files an import names doesn't depend on what is in them, so
        /// these are kept while the file's own text stays the same, however the script changes.
        /// </summary>
        private static HashSet<string> ImportsOf(string file, string text, string target, string targetText, IFileSystem files, LanguageCatalog catalog)
        {
            string key = Path.GetFullPath(file);
            lock (Gate)
            {
                if (ImportsCache.TryGetValue(key, out var cached) && cached.Text == text)
                {
                    return cached.Imports;
                }
            }
            // From the parse alone: a full analysis of each file that mentions the script took a second for a library
            // many files name, each time an edit changed what the library declares.
            HashSet<string> imports = Analyzer.ImportTargets(text, file, files, catalog);
            lock (Gate)
            {
                if (ImportsCache.Count >= CacheLimit)
                {
                    ImportsCache.Clear();
                }
                ImportsCache[key] = (text, imports);
            }
            return imports;
        }

        private static (HashSet<(string Path, string Name)> Uses, HashSet<string> Imports) Analyse(string key, string file, string text, string target, string targetText, IFileSystem files, LanguageCatalog catalog)
        {
            DocumentAnalysis analysis = Analyzer.Analyze(text, file, files, catalog, kind: null, projectWide: false);
            HashSet<string> imports = new HashSet<string>(analysis.Links.Where(l => l.Kind == "import").Select(l => l.TargetPath), StringComparer.Ordinal);
            lock (Gate)
            {
                if (Cache.Count >= CacheLimit)
                {
                    Cache.Clear();
                }
                if (ImportsCache.Count >= CacheLimit)
                {
                    ImportsCache.Clear();
                }
                Cache[(key, target)] = (text, targetText, analysis.ExternalUses);
                ImportsCache[key] = (text, imports);
            }
            return (analysis.ExternalUses, imports);
        }

        /// <summary>The KScript files in a folder and the folders under it, for searching a whole workspace.</summary>
        public static IEnumerable<string> FilesUnder(string folder, IFileSystem files) => ProjectFiles(folder, recursive: true, files ?? DiskFileSystem.Instance);

        /// <summary>The folder holding the nearest kscript.json at or above <paramref name="folder"/>, or null.</summary>
        internal static string ProjectRoot(string folder, IFileSystem files)
        {
            for (string dir = folder; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                if (files.FileExists(Path.Combine(dir, ProjectConfig.FileName)))
                {
                    return dir;
                }
            }
            return null;
        }

        /// <summary>The KScript files of a folder (and, for a project, the folders under it, except hidden ones, bin, obj and node_modules).</summary>
        internal static IEnumerable<string> ProjectFiles(string folder, bool recursive, IFileSystem files)
        {
            int count = 0;
            Stack<string> pending = new Stack<string>();
            pending.Push(folder);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                foreach (string file in files.ListFiles(dir, "*").OrderBy(f => f, StringComparer.Ordinal))
                {
                    if (!Extensions.Any(e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    if (++count > MaxFiles)
                    {
                        yield break;
                    }
                    yield return file;
                }
                if (!recursive)
                {
                    continue;
                }
                foreach (string sub in files.ListDirectories(dir).OrderByDescending(d => d, StringComparer.Ordinal))
                {
                    string name = Path.GetFileName(sub);
                    if (name.StartsWith(".", StringComparison.Ordinal) || SkippedFolders.Contains(name))
                    {
                        continue;
                    }
                    pending.Push(sub);
                }
            }
        }

        private static bool SamePath(string a, string b) =>
            a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
