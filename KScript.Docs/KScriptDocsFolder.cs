using System.Text;
using System.Text.RegularExpressions;

using KScript.Docs.Mcp;
using KScript.Language.Agents;

namespace KScript.Docs
{
    /// <summary>
    /// The whole KScript docs (every guide, the reference for every package, and the kscript commands) as Markdown
    /// files in <c>.kscript/agents/docs</c>, for the kscript that is installed, so a coding agent finds the docs by
    /// reading and searching files in the project instead of looking for them on the web. Written with the agent docs
    /// (<see cref="AgentDocs.Write"/> calls <see cref="Write"/> through <see cref="AgentDocs.KScriptDocs"/>), and
    /// written again only when kscript or the project's syntax changes. The folder ignores itself in git: it belongs
    /// to this machine's kscript, not to the project.
    /// </summary>
    public static class KScriptDocsFolder
    {
        public const string Folder = AgentDocs.DocsFolder;

        /// <summary>The file that says which kscript, and which syntax, wrote the folder.</summary>
        public const string StampFile = "STAMP";

        /// <summary>
        /// Writes the docs into the project at <paramref name="root"/>, in <paramref name="format"/> (kscript or xml),
        /// unless this kscript already wrote them for that syntax. Returns the folder if it was written. A folder that
        /// can't be written is left as it is: the agent docs don't depend on it.
        /// </summary>
        public static IReadOnlyList<string> Write(string root, string format)
        {
            format = DocsCommand.NormalizeFormat(format) ?? "kscript";
            string folder = Path.Combine(root, Folder);
            string stamp = Stamp(format);
            string stampPath = Path.Combine(folder, StampFile);
            try
            {
                if (File.Exists(stampPath) && File.ReadAllText(stampPath) == stamp) return Array.Empty<string>();
                var docs = new DocsMarkdown(DocsSite.Build());
                IReadOnlyDictionary<string, string> files = Files(docs, format);
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                foreach ((string name, string text) in files)
                {
                    string path = Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, text);
                }
                File.WriteAllText(Path.Combine(folder, ".gitignore"), "# Made by kscript: the KScript docs of this machine's kscript, for coding agents.\n*\n");
                File.WriteAllText(stampPath, stamp);
                return new[] { Folder + "/" };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>The kscript build and the syntax the docs were written for.</summary>
        internal static string Stamp(string format) =>
            $"{KScript.Updates.SelfUpdater.CurrentVersion} {KScript.Language.Analysis.CheckCache.CurrentBuild} {typeof(KScriptDocsFolder).Assembly.ManifestModule.ModuleVersionId:N} {format}\n";

        /// <summary>
        /// Every file of the folder, by its path in it: README.md (what is where), then one Markdown file per page at
        /// its site path (/guide/http is guide/http.md), with links between pages pointing at the files.
        /// </summary>
        public static IReadOnlyDictionary<string, string> Files(DocsMarkdown docs, string format)
        {
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var readme = new StringBuilder();
            readme.Append($"# KScript docs (kscript {docs.Site.Version})\n\n");
            readme.Append("The complete KScript docs for the kscript installed on this machine, as Markdown: every guide, the reference for every package, element, command and method, and the kscript commands. Examples are in this project's syntax. ");
            readme.Append("kscript writes these files and keeps them in step with the installed version, so they are the docs to trust here: the KScript repository and website may describe another version.\n\n");
            readme.Append("Search them (`grep -rn \"read_json\" .kscript/agents/docs`), or print one page or name: `kscript docs http --print` (a guide), `kscript docs 'list->map' --print` (a method: quote it, or the shell reads `>` as a redirect).\n\n");
            foreach (var (section, pages) in docs.Site.Navigation())
            {
                var written = new List<DocPage>();
                foreach (DocPage page in pages)
                {
                    if (page.Path is "/" or "/404" or "/playground" || page.Section == DocsSite.ProjectSection) continue;
                    string markdown = docs.Page(page.Path, format);
                    if (markdown == null) continue;
                    string file = FileOf(page.Path);
                    files[file] = Links(markdown, file, docs);
                    written.Add(page);
                }
                if (written.Count == 0) continue;
                readme.Append($"## {section}\n\n");
                foreach (DocPage page in written)
                {
                    readme.Append($"- [{page.Title}]({FileOf(page.Path)})");
                    if (!string.IsNullOrWhiteSpace(page.Description)) readme.Append(": ").Append(Regex.Replace(DocsSite.Shorten(page.Description, 140), @"\s+([,.;:!?)])", "$1"));
                    readme.Append('\n');
                }
                readme.Append('\n');
            }
            files["README.md"] = Links(readme.ToString(), "README.md", docs);
            return files;
        }

        /// <summary>The file of a page, by its site path: /guide/http is guide/http.md, /cli is cli.md.</summary>
        internal static string FileOf(string path) => path.Trim('/') + ".md";

        private static readonly Regex Link = new Regex(@"\]\((?<target>[^)#\s]*)(?<fragment>#[^)\s]*)?\)", RegexOptions.Compiled);

        /// <summary>
        /// Links between pages (kscript://docs/reference/io, /guide/http#routes, and a guide's own http.md) as relative
        /// links to their files. A guide's link to a file of the repository goes to GitHub, as on the docs website.
        /// </summary>
        internal static string Links(string markdown, string file, DocsMarkdown docs)
        {
            string from = Path.GetDirectoryName(file.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
            bool guide = file.StartsWith("guide/", StringComparison.Ordinal);
            return Link.Replace(markdown, m =>
            {
                string target = m.Groups["target"].Value, fragment = m.Groups["fragment"].Value;
                if (target.Length == 0 || Regex.IsMatch(target, "^[a-z]+:", RegexOptions.IgnoreCase) && !target.StartsWith(DocsMarkdown.UriPrefix, StringComparison.Ordinal))
                    return m.Value;
                string path = target.StartsWith(DocsMarkdown.UriPrefix, StringComparison.Ordinal) ? target.Substring(DocsMarkdown.UriPrefix.Length) : target;
                if (guide && !path.StartsWith("/", StringComparison.Ordinal))
                {
                    // docs/methods/set.md is the reference page of set's methods.
                    Match methods = Regex.Match(path, @"^methods/([a-z]+)\.md$");
                    path = methods.Success && docs.Site.Find(DocsSite.TypeSlug(methods.Groups[1].Value)) != null
                        ? DocsSite.TypeSlug(methods.Groups[1].Value)
                        : DocsSite.LinkTarget(path, string.Empty);
                }
                if (!path.StartsWith("/", StringComparison.Ordinal)) return $"]({path}{fragment})";
                DocPage page = docs.Site.Find(path.TrimEnd('/').Length == 0 ? "/" : path.TrimEnd('/'));
                if (page == null || page.Path is "/" or "/404" or "/playground") return m.Value;
                // A guide's topic is a part of the guide's own file.
                string to = FileOf(page.ParentPath ?? page.Path).Replace('/', Path.DirectorySeparatorChar);
                string relative = Path.GetRelativePath(from.Length == 0 ? "." : from, to).Replace(Path.DirectorySeparatorChar, '/');
                return $"]({relative}{fragment})";
            });
        }
    }
}
