using System.Text.Json;
using System.Text.RegularExpressions;

namespace KScript
{
    /// <summary>
    /// The repositories KScript takes libraries and providers from (and the provider namespaces that name them), read from library-sources.json at the root of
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

        /// <summary>The namespace a provider name without one is in: kscript provider add docker is kscript/docker.</summary>
        public const string DefaultNamespace = "kscript";

        /// <summary>Provider namespaces as this build shipped them: kscript is the repository kscript provider add kscript/docker looks in.</summary>
        public static IReadOnlyDictionary<string, string> Namespaces { get; } = ParseNamespaces(BuiltIn());

        /// <summary>A provider namespace: lower-case words joined by hyphens, like a GitHub owner.</summary>
        public static bool IsNamespace(string name) => name != null && Regex.IsMatch(name, @"\A[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\z");

        /// <summary>
        /// Reads the "namespaces" of a library-sources.json document: each provider namespace and the owner/repo it
        /// names. Throws <see cref="InvalidDataException"/> when they are not that, or don't include the kscript namespace.
        /// </summary>
        public static IReadOnlyDictionary<string, string> ParseNamespaces(string json)
        {
            var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("namespaces", out var map)
                    || map.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(FileName + " needs a \"namespaces\" object.");
                foreach (var entry in map.EnumerateObject())
                {
                    string repository = entry.Value.ValueKind == JsonValueKind.String ? entry.Value.GetString() : null;
                    if (!IsNamespace(entry.Name) || !IsRepository(repository))
                        throw new InvalidDataException($"{FileName}: namespace \"{entry.Name}\" must name an owner/repo, such as \"{entry.Name}\": \"acme/providers\".");
                    namespaces[entry.Name] = repository;
                }
            }
            catch (JsonException ex) { throw new InvalidDataException(FileName + " is not valid JSON: " + ex.Message, ex); }
            if (!namespaces.ContainsKey(DefaultNamespace)) throw new InvalidDataException($"{FileName} has no \"{DefaultNamespace}\" namespace.");
            return namespaces;
        }

        private static bool IsRepository(string name) =>
            name != null && Regex.IsMatch(name, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9._-]+\z") && !name.EndsWith("/.") && !name.EndsWith("/..");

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
                if (!IsRepository(name))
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
