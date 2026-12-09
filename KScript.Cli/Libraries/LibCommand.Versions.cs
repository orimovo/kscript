using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using KScript.Projects;

namespace KScript.Cli;

/// <summary>
/// Released versions of libraries and providers, read from Git tags. A catalog entry (libraries/&lt;name&gt;/ or
/// providers/&lt;name&gt;/) is released as &lt;name&gt;/v1.2.0, so each entry in a catalog has its own versions; a
/// repository that is one library is released as v1.2.0.
/// </summary>
public static partial class LibCommand
{
    /// <summary>A released version, from the tag it was read from.</summary>
    internal sealed record Release(string Version, string Tag, string Commit);

    /// <summary>
    /// What name@version asked for: a full version (1.2.0, 2.0.0-beta.1) or the start of one (1, 1.4), which means the
    /// newest release in that line. A leading v is allowed.
    /// </summary>
    internal sealed record VersionRequest(string Text, int[] Numbers, string PreRelease)
    {
        private static readonly Regex Shape = new(@"\Av?(?<numbers>(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){0,2})(?<pre>-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z");

        internal static bool TryParse(string text, out VersionRequest request)
        {
            request = null;
            var match = Shape.Match(text ?? "");
            if (!match.Success) return false;
            int[] numbers = match.Groups["numbers"].Value.Split('.').Select(int.Parse).ToArray();
            string pre = match.Groups["pre"].Success ? match.Groups["pre"].Value[1..] : null;
            // A pre-release names one exact version: 2.0.0-beta.1, not 2-beta.
            if (pre != null && numbers.Length != 3) return false;
            request = new VersionRequest(text.TrimStart('v'), numbers, pre);
            return true;
        }

        internal bool Matches(SemanticVersion version) =>
            Numbers.Select((n, i) => version.Numbers[i] == n).All(same => same)
            && version.PreRelease == PreRelease;
    }

    /// <summary>A version read from a tag, ordered the way semantic versioning orders them.</summary>
    internal sealed record SemanticVersion(int[] Numbers, string PreRelease) : IComparable<SemanticVersion>
    {
        internal static SemanticVersion Parse(string text)
        {
            if (!LibraryDependency.IsVersion(text)) return null;
            int dash = text.IndexOf('-');
            string core = dash < 0 ? text : text[..dash];
            return new SemanticVersion(core.Split('.').Select(int.Parse).ToArray(), dash < 0 ? null : text[(dash + 1)..]);
        }

        public int CompareTo(SemanticVersion other)
        {
            for (int i = 0; i < 3; i++)
                if (Numbers[i] != other.Numbers[i]) return Numbers[i].CompareTo(other.Numbers[i]);
            if (PreRelease == other.PreRelease) return 0;
            if (PreRelease == null) return 1;
            if (other.PreRelease == null) return -1;
            string[] mine = PreRelease.Split('.'), theirs = other.PreRelease.Split('.');
            for (int i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
            {
                bool a = int.TryParse(mine[i], out int x), b = int.TryParse(theirs[i], out int y);
                int order = a && b ? x.CompareTo(y) : a ? -1 : b ? 1 : string.CompareOrdinal(mine[i], theirs[i]);
                if (order != 0) return order;
            }
            return mine.Length.CompareTo(theirs.Length);
        }

        public override string ToString() => string.Join('.', Numbers) + (PreRelease == null ? "" : "-" + PreRelease);
    }

    /// <summary>Splits name@1.2.0 (or owner/repo@name@1.2.0) into what to install and which version.</summary>
    private static string SplitVersion(string input, out VersionRequest version)
    {
        version = null;
        int at = input.LastIndexOf('@');
        if (at <= 0 || input.Contains("://") || !VersionRequest.TryParse(input[(at + 1)..], out version)) return input;
        return input[..at];
    }

    /// <summary>The start of every tag that releases <paramref name="source"/>, or null when it names its own revision.</summary>
    private static string TagPrefix(Source source) =>
        source.RootPackageName != null || source.IsRoot ? "v"
        : source.CatalogEntry && source.Ref is null or "HEAD" ? source.Name + "/v"
        : null;

    /// <summary>
    /// The release of <paramref name="source"/> to install: the newest one, or the newest that matches
    /// <paramref name="wanted"/>. Null when nothing has been released yet and no version was asked for, so the default
    /// branch is used. Pre-releases are only installed when asked for by their full version.
    /// </summary>
    private static async Task<Release> FindRelease(HttpClient client, Source source, VersionRequest wanted)
    {
        string prefix = TagPrefix(source);
        if (prefix == null)
        {
            if (wanted == null) return null;
            throw new IOException($"{source.Url} names its own revision, so it has no versions. Install a library by name to choose a version.");
        }
        var releases = await Releases(client, source.Repository, prefix);
        var chosen = releases.Where(r => wanted == null ? r.Version.PreRelease == null : wanted.Matches(r.Version))
            .OrderByDescending(r => r.Version).FirstOrDefault();
        if (chosen.Tag != null)
            return new Release(chosen.Version.ToString(), chosen.Tag, await TagCommit(client, source.Repository, chosen.Object, chosen.Type));
        if (wanted == null) return null;
        string known = releases.Count == 0 ? $"{source.Name} has no released versions yet."
            : $"Released versions: {string.Join(", ", releases.OrderByDescending(r => r.Version).Select(r => r.Version.ToString()))}.";
        throw new IOException($"{source.Name} has no version {wanted.Text}. {known}");
    }

    /// <summary>The tags under <paramref name="prefix"/> that are versions, such as docker/v1.2.0 under docker/v.</summary>
    private static async Task<List<(SemanticVersion Version, string Tag, string Object, string Type)>> Releases(HttpClient client, string repository, string prefix)
    {
        var found = new List<(SemanticVersion, string, string, string)>();
        string path = string.Join('/', prefix.Split('/').Select(Uri.EscapeDataString));
        using var response = await client.GetAsync($"https://api.github.com/repos/{repository}/git/matching-refs/tags/{path}");
        // GitHub answers 404 for a repository with no tags at all.
        if (response.StatusCode == HttpStatusCode.NotFound) return found;
        response.EnsureSuccessStatusCode();
        using var refs = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (refs.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("GitHub did not return a list of tags.");
        foreach (var item in refs.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("ref", out var name) || name.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("object", out var target) || target.ValueKind != JsonValueKind.Object) continue;
            string tag = name.GetString().StartsWith("refs/tags/", StringComparison.Ordinal) ? name.GetString()["refs/tags/".Length..] : null;
            if (tag == null || !tag.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var version = SemanticVersion.Parse(tag[prefix.Length..]);
            string sha = target.TryGetProperty("sha", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            string type = target.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (version != null && IsCommit(sha) && type is "commit" or "tag") found.Add((version, tag, sha, type));
        }
        return found;
    }

    /// <summary>The commit a tag points at: itself for a lightweight tag, through the tag object for an annotated one.</summary>
    private static async Task<string> TagCommit(HttpClient client, string repository, string sha, string type)
    {
        for (int depth = 0; type == "tag"; depth++)
        {
            if (depth == 5) throw new InvalidDataException("A tag points at too many other tags.");
            using var tag = JsonDocument.Parse(await client.GetByteArrayAsync($"https://api.github.com/repos/{repository}/git/tags/{sha}"));
            if (!tag.RootElement.TryGetProperty("object", out var target) || target.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("GitHub did not return the tag's commit.");
            sha = target.TryGetProperty("sha", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            type = target.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (!IsCommit(sha)) throw new InvalidDataException("GitHub did not return the tag's commit.");
        }
        if (type != "commit") throw new InvalidDataException("A version tag must point at a commit.");
        return sha;
    }

    /// <summary>
    /// Installs the release of <paramref name="source"/> that <paramref name="wanted"/> picks, else the newest one, else
    /// (nothing released yet) <paramref name="branchCommit"/>, the default branch's commit.
    /// </summary>
    private static async Task<LibraryDependency> InstallRelease(HttpClient client, Source source, string branchCommit, VersionRequest wanted,
        Folders folders, string site, TextWriter output, string requested, bool requireCommit)
    {
        var release = await FindRelease(client, source, wanted);
        if (release == null && TagPrefix(source) != null)
            output.WriteLine($"{source.Name} has no released versions yet, so this is the newest commit on its default branch.");
        return await Install(client, source, release?.Commit ?? branchCommit, folders, site, output, requested,
            requireCommit: requireCommit || release != null, release?.Version);
    }

    /// <summary>
    /// kscript lib update [name[@version]]: moves one library (or every one) to its newest release, or to the version
    /// asked for. One that has never been released moves to the newest commit on its branch.
    /// </summary>
    private static async Task Update(HttpClient client, ProjectConfig project, IReadOnlyDictionary<string, LibraryDependency> recorded, string table,
        Folders folders, string only, VersionRequest wanted, TextWriter output)
    {
        bool providers = table == LibraryDependency.ProvidersTable;
        string command = providers ? "kscript provider add" : "kscript lib add";
        var dependencies = recorded.Values.Where(d => only == null || d.Name.Equals(only, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (only != null && dependencies.Length == 0)
            throw new ProjectConfigException($"{only} is not in kscript.json's {table}. Install it with {command} {only}.");
        if (dependencies.Length == 0) output.WriteLine(providers ? "No providers to update." : "No project libraries to update.");
        foreach (var dependency in dependencies)
        {
            var source = providers ? ProviderSource(dependency) : Source.FromDependency(dependency);
            var release = await FindRelease(client, source, wanted);
            string commit = release?.Commit ?? await ResolveCommit(client, source with { Ref = source.Ref ?? "HEAD" });
            string was = dependency.Version ?? dependency.Commit[..7], now = release?.Version ?? commit[..7];
            if (commit == dependency.Commit && release?.Version == dependency.Version)
            {
                output.WriteLine($"{dependency.Name} is up to date ({now}).");
                continue;
            }
            string folder = folders.For(source), destination = Path.Combine(folder, source.Name);
            CheckDestination(folder, destination);
            // Set the installed copy aside, so a failed download leaves the project as it was.
            string aside = Path.Combine(folder, ".kscript-update-" + Guid.NewGuid().ToString("N"));
            bool installed = Directory.Exists(destination);
            if (installed) Directory.Move(destination, aside);
            LibraryDependency updated;
            try { updated = await Install(client, source, commit, folders, project.SiteRoot, output, source.Url, requireCommit: true, release?.Version); }
            catch
            {
                if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
                if (installed) Directory.Move(aside, destination);
                throw;
            }
            if (installed) Directory.Delete(aside, recursive: true);
            ProjectLibraries.Record(project.Directory, updated with { Name = dependency.Name }, replace: true, table);
            output.WriteLine($"Updated {dependency.Name} from {was} to {now}.");
        }
    }
}
