using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using KScript.Projects;

namespace KScript.Cli;

public static partial class LibCommand
{
    private static async Task<(Source Source, string Commit)> FindPublisherLibrary(
        HttpClient client, string name, string projectDirectory)
    {
        var repositories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<(Source Source, string Commit)>();

        async Task Search(string repository, bool listed)
        {
            if (!repositories.Add(repository)) return;
            Source.TryParseDirect(repository, out var root);
            // Only look up a commit for a listed source after it advertises this library at HEAD, so one source that
            // lacks it (or can't be read) costs one request and fails nothing. Recheck the location at that immutable SHA.
            if (listed && await LocateLibrary(client, root, name, "HEAD") == null) return;
            string commit = await ResolveCommit(client, root);
            var source = await LocateLibrary(client, root, name, commit);
            if (source != null) matches.Add((source, commit));
        }

        // The repositories library-sources.json lists, then the ones this project registered with kscript repo add.
        foreach (string repository in await Sources(client))
            await Search(repository, listed: true);
        foreach (string registered in LibraryRepositories.Registered(projectDirectory))
            await Search(registered, listed: false);

        if (matches.Count == 1) return matches[0];
        if (matches.Count == 0 && await ProviderNamed(client, name) is string provider)
            throw new InvalidDataException($"{name} is a provider, not a library. Run kscript provider add {provider}.");
        if (matches.Count == 0)
            throw new InvalidDataException($"No library named '{name}' was found in {string.Join(", ", repositories.Order(StringComparer.OrdinalIgnoreCase))}. Register another repository with kscript repo add owner/repo.");

        var choices = matches.Select(m => m.Source.Repository + "@" + name).Order(StringComparer.Ordinal);
        throw new InvalidDataException($"There are {matches.Count} libraries named '{name}'. Did you mean?{Environment.NewLine}"
            + string.Join(Environment.NewLine, choices.Select(choice => "  " + choice))
            + $"{Environment.NewLine}Run kscript lib add with one of these names.");
    }

    /// <summary>
    /// library-sources.json as it is on KScript's default branch now, so a library that moved is found without a new
    /// release. When that copy can't be read, the list this build shipped with.
    /// </summary>
    private static async Task<IReadOnlyList<string>> Sources(HttpClient client)
    {
        try
        {
            using var response = await client.GetAsync(LibrarySources.LiveUrl);
            if (response.IsSuccessStatusCode)
            {
                var live = LibrarySources.Parse(await response.Content.ReadAsStringAsync());
                var parsed = live.Select(name => TryParseRepository(name, out string repository) ? repository : null).ToArray();
                if (parsed.All(repository => repository != null)) return parsed;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException) { }
        return LibrarySources.Repositories;
    }

    private static async Task<Source> LocateLibrary(HttpClient client, Source root, string name, string revision)
    {
        // libraries/<name>/, then a package declared at the root. Providers are kscript provider add's.
        var folder = root with { Folder = LibrariesFolder + "/" + name };
        try
        {
            await ResolveSubmodule(client, folder, revision);
            return folder;
        }
        catch (MissingCatalogEntry) { }
        return await PublisherRootMatches(client, root, name, revision, discovering: true) ? root with { RootPackageName = name } : null;
    }

    /// <summary>
    /// A provider is one script named for its folder (providers/docker/docker.kscript). Asked of raw files, which cost
    /// no GitHub API quota.
    /// </summary>
    private static async Task<bool> PublishesProvider(HttpClient client, string repository, string revision, string name)
    {
        string file = Uri.EscapeDataString(name);
        using var response = await client.GetAsync($"https://raw.githubusercontent.com/{repository}/{revision}/{ProvidersFolder}/{file}/{file}.kscript");
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    private static async Task<JsonDocument> ReadPublisherConfig(HttpClient client, string repository, string revision, string folder = null)
    {
        string prefix = folder == null ? "" : string.Join('/', folder.Split('/').Select(Uri.EscapeDataString)) + "/";
        using var response = await client.GetAsync($"https://raw.githubusercontent.com/{repository}/{revision}/{prefix}{ProjectConfig.FileName}");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
    }

    private static async Task<bool> RootReferencesPin(HttpClient client, Source root, Source pinned, string commit)
    {
        if (!root.IsRoot || pinned.Repository != root.Repository || pinned.Ref != "HEAD" || !pinned.CatalogEntry) return false;
        using var project = await ReadPublisherConfig(client, root.Repository, commit);
        if (project == null || LibraryManifest.ReferencedFolder(project.RootElement) != pinned.Folder) return false;
        using var package = await ReadPublisherConfig(client, root.Repository, commit, pinned.Folder);
        return package != null && LibraryManifest.Read(package.RootElement) != null;
    }

    private static async Task<bool> PublisherRootMatches(HttpClient client, Source root, string name, string revision, bool discovering = false)
    {
        static bool Matches(JsonDocument config, string name)
        {
            if (config == null || config.RootElement.ValueKind != JsonValueKind.Object) return false;
            var manifest = config.RootElement;
            return manifest.TryGetProperty("name", out var field) && field.ValueKind == JsonValueKind.String
                && field.GetString() == name && LibraryManifest.Read(manifest) != null;
        }

        try
        {
            using var project = await ReadPublisherConfig(client, root.Repository, revision);
            if (project == null || project.RootElement.ValueKind != JsonValueKind.Object) return false;
            string folder;
            try { folder = LibraryManifest.ReferencedFolder(project.RootElement); }
            catch (ProjectConfigException) when (discovering) { return false; }
            if (folder == null) return Matches(project, name);
            using var package = await ReadPublisherConfig(client, root.Repository, revision, folder);
            return Matches(package, name);
        }
        catch (JsonException) when (discovering)
        {
            // An unrelated application with an unreadable config does not advertise a root package.
            return false;
        }
    }
}
