using System.Runtime.CompilerServices;
using KScript.Projects;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Language.Analysis
{
    /// <summary>
    /// Parses of other files that one analysis only looks at, kept with the text they were made from. An edit analyses
    /// the file, every pass of it and every import it reaches again, and each of those reads the project's kscript.json
    /// and peeks at its native type files: the texts haven't changed, so neither have their parses.
    /// </summary>
    public sealed partial class Analyzer
    {
        /// <summary>A file's parse for looking at, by its text: file systems hand back the same text until the file changes.</summary>
        private static readonly ConditionalWeakTable<string, PeekedParse> PeekedParses = new();

        private sealed class PeekedParse
        {
            public string Path;
            public MarkupDocument Document;
        }

        /// <summary>
        /// <paramref name="text"/>, the text of the file at <paramref name="path"/>, parsed to look at (its type and model
        /// declarations): shared, so it is not to be analysed or changed.
        /// </summary>
        private static MarkupDocument PeekParse(string text, string path)
        {
            PeekedParse kept = PeekedParses.GetOrCreateValue(text);
            lock (kept)
            {
                if (kept.Document == null || !string.Equals(kept.Path, path, StringComparison.Ordinal))
                {
                    MarkupDocument document = MarkupParser.Parse(new SourceText(text), MarkupParser.KindFromPath(path), path);
                    kept.Path = path;
                    kept.Document = document;
                }
                return kept.Document;
            }
        }

        /// <summary>The last parse of each kscript.json, with the standard files it read, by the file's full path.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ProjectParse> ProjectParses = new(StringComparer.Ordinal);

        private sealed record ProjectParse(string Json, ProjectConfig Config, IReadOnlyList<(string Path, bool Exists, string Text)> Reads);

        /// <summary>
        /// <see cref="ProjectConfig.Parse"/>, kept until the kscript.json text, or a standard file it read, changes. The
        /// config is shared, so it is only read.
        /// </summary>
        private static ProjectConfig ParseProject(string json, string file, Func<string, bool> fileExists = null, Func<string, string> readText = null)
        {
            fileExists ??= File.Exists;
            readText ??= File.ReadAllText;
            string full = Path.GetFullPath(file);
            if (ProjectParses.TryGetValue(full, out ProjectParse kept) && string.Equals(kept.Json, json, StringComparison.Ordinal) && Unchanged(kept.Reads, fileExists, readText))
            {
                return kept.Config;
            }
            var reads = new List<(string, bool, string)>();
            ProjectConfig config = ProjectConfig.Parse(json, file,
                path =>
                {
                    bool exists = fileExists(path);
                    reads.Add((path, exists, null));
                    return exists;
                },
                path =>
                {
                    string text = readText(path);
                    reads.Add((path, true, text));
                    return text;
                });
            ProjectParses[full] = new ProjectParse(json, config, reads);
            return config;
        }

        private static bool Unchanged(IReadOnlyList<(string Path, bool Exists, string Text)> reads, Func<string, bool> fileExists, Func<string, string> readText)
        {
            try
            {
                return reads.All(read => read.Text == null ? fileExists(read.Path) == read.Exists : string.Equals(readText(read.Path), read.Text, StringComparison.Ordinal));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
