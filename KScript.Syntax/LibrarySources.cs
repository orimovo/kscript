using System.Text.Json;
using System.Text.RegularExpressions;

namespace KScript
{
    /// <summary>
    /// The repositories KScript takes libraries and providers from, read from library-sources.json at the root of
    /// KScript's own repository: the one list that says where a library lives. The copy built into this assembly is the
    /// fallback; kscript lib add reads the file from the default branch first, so a library that moves needs no release.
    /// </summary>
    public static class LibrarySources
    {
        public const string FileName = "library-sources.json";

        /// <summary>Where kscript lib add reads the current list from.</summary>
        public const string LiveUrl = GitHubProject.RawUrl + "/" + FileName;

        /// <summary>The list as this build of KScript shipped it, in search order.</summary>
        public static IReadOnlyList<string> Repositories { get; } = Parse(BuiltIn());

        /// <summary>Reads a library-sources.json document. Throws <see cref="InvalidDataException"/> when it is not a list of owner/repo names.</summary>
        public static IReadOnlyList<string> Parse(string json)
        {
            JsonElement list;
            try
            {
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("repositories", out list)
                    || list.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException(FileName + " needs a \"repositories\" list.");
                list = list.Clone();
            }
            catch (JsonException ex) { throw new InvalidDataException(FileName + " is not valid JSON: " + ex.Message, ex); }

            var repositories = new List<string>();
            foreach (var entry in list.EnumerateArray())
            {
                string name = entry.ValueKind == JsonValueKind.String ? entry.GetString() : null;
                if (name == null || !Regex.IsMatch(name, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9._-]+\z") || name.EndsWith("/.") || name.EndsWith("/.."))
                    throw new InvalidDataException($"{FileName} lists {entry.GetRawText()}, which is not an owner/repo name.");
                if (!repositories.Contains(name, StringComparer.OrdinalIgnoreCase)) repositories.Add(name);
            }
            if (repositories.Count == 0) throw new InvalidDataException(FileName + " lists no repositories.");
            return repositories;
        }

        private static string BuiltIn()
        {
            using var stream = typeof(LibrarySources).Assembly.GetManifestResourceStream(FileName)
                ?? throw new InvalidOperationException(FileName + " is not built into KScript.Syntax.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
