using System.Text.Json;
using System.Text.RegularExpressions;

namespace KScript.Projects;

/// <summary>
/// An installed source library and the immutable revision its consumer expects. <paramref name="Version"/> is the
/// released version that revision was tagged as (docker/v1.2.0 in a catalog, v1.2.0 for a whole repository), or null
/// when it was installed from a branch.
/// </summary>
public sealed record LibraryDependency(string Name, string Source, string Commit, string Version = null)
{
    public const string ReceiptFileName = ".kscript-lib.json";

    public static bool IsSafePathComponent(string part) => !string.IsNullOrEmpty(part) &&
        !part.EndsWith('.') && !part.EndsWith(' ') && !part.Any(char.IsControl) &&
        part.IndexOfAny("/\\<>:\"|?*".ToCharArray()) < 0 && !part.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
        !Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The kscript.json section libraries are recorded in.</summary>
    public const string LibrariesTable = "libraries";

    /// <summary>The kscript.json section providers are recorded in, by namespace/name (kscript/docker).</summary>
    public const string ProvidersTable = "providers";

    /// <summary>The folder it installs into: a library's name, or a provider's name without its namespace (docker for kscript/docker).</summary>
    public string Folder => Name[(Name.IndexOf('/') + 1)..];

    /// <summary>The namespace of a provider (kscript for kscript/docker), or null for a library.</summary>
    public string Namespace => Name.IndexOf('/') is var slash and > 0 ? Name[..slash] : null;

    public void Validate() => Validate(LibrariesTable);

    /// <summary>Checks it as an entry of kscript.json's <paramref name="table"/> (libraries or providers).</summary>
    public void Validate(string table)
    {
        if (table == ProvidersTable)
        {
            int slash = Name.IndexOf('/');
            if (slash <= 0 || !Regex.IsMatch(Name[..slash], @"\A[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\z") || !IsSafePathComponent(Folder) || Folder.StartsWith('.'))
                throw new ProjectConfigException($"Invalid provider name '{Name}'. Name a provider with its namespace, such as kscript/docker.");
        }
        else if (!IsSafePathComponent(Name) || Name.StartsWith('.'))
            throw new ProjectConfigException($"Invalid library directory name '{Name}'. Use a single portable folder name that does not start with a dot.");
        if (string.IsNullOrWhiteSpace(Source))
            throw new ProjectConfigException($"{table}.{Name}.source must be a nonempty string.");
        if (Commit == null || !Regex.IsMatch(Commit, @"\A[0-9a-f]{40}\z"))
            throw new ProjectConfigException($"{table}.{Name}.commit must be a full 40-character lowercase hexadecimal Git commit.");
        if (Version != null && !IsVersion(Version))
            throw new ProjectConfigException($"{table}.{Name}.version must be a released version such as 1.2.0, the tag it was installed from.");
        // Providers have their own section and command now; an old entry says how to move it.
        if (table == LibrariesTable && Regex.Match(Source, @"/tree/[^/]+/providers/([^/]+)\z") is { Success: true } provider)
            throw new ProjectConfigException($"libraries.{Name} is a provider, and providers have their own section now. Remove it from libraries and run kscript provider add {provider.Groups[1].Value}.");
    }

    /// <summary>A full released version: 1.2.0, or a pre-release such as 2.0.0-beta.1.</summary>
    public static bool IsVersion(string value) =>
        value != null && Regex.IsMatch(value, @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z");

    /// <summary>
    /// Reads only one dependency table (<see cref="LibrariesTable"/> or <see cref="ProvidersTable"/>), without resolving
    /// standards or other project settings.
    /// </summary>
    public static IReadOnlyDictionary<string, LibraryDependency> ReadAll(JsonElement root, string table = LibrariesTable)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ProjectConfigException("kscript.json must contain an object.");
        string what = table == ProvidersTable ? "provider" : "library";
        var dependencies = new Dictionary<string, LibraryDependency>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool found = false;
        foreach (var section in root.EnumerateObject())
        {
            if (!section.NameEquals(table)) continue;
            if (found) throw new ProjectConfigException($"Duplicate {table} setting. Put all {what} dependencies in one object.");
            found = true;
            if (section.Value.ValueKind != JsonValueKind.Object)
                throw new ProjectConfigException(table == ProvidersTable ? "providers must be an object keyed by provider name, such as kscript/docker."
                    : "libraries must be an object keyed by library directory name.");
            foreach (var entry in section.Value.EnumerateObject())
            {
                string name = entry.Name;
                if (entry.Value.ValueKind != JsonValueKind.Object)
                    throw new ProjectConfigException($"{table}.{name} must be an object with source, commit and (optionally) version strings.");
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var field in entry.Value.EnumerateObject())
                {
                    if (field.Name is not ("source" or "commit" or "version"))
                        throw new ProjectConfigException($"Unknown {table}.{name}.{field.Name} setting. Expected source, commit or version.");
                    if (field.Value.ValueKind != JsonValueKind.String)
                        throw new ProjectConfigException($"{table}.{name}.{field.Name} must be a string.");
                    if (!fields.TryAdd(field.Name, field.Value.GetString()))
                        throw new ProjectConfigException($"Duplicate {table}.{name}.{field.Name} setting.");
                }
                var dependency = new LibraryDependency(name, fields.GetValueOrDefault("source"), fields.GetValueOrDefault("commit"),
                    fields.GetValueOrDefault("version"));
                dependency.Validate(table);
                if (!dependencies.TryAdd(name, dependency))
                    throw new ProjectConfigException($"Duplicate {what} '{name}'. Every name in {table} must be unique ignoring case.");
                // Both install into providers/<name>/: kscript/redis and acme/redis can't share a project.
                if (!folders.Add(dependency.Folder))
                    throw new ProjectConfigException($"Two providers install into providers/{dependency.Folder}/. Keep one of them.");
            }
        }
        return dependencies;
    }
}
