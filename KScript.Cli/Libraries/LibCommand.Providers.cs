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
using KScript.Runtime;

namespace KScript.Cli;

/// <summary>
/// kscript provider add|update|restore: providers for run environments, named with a namespace (kscript/docker), from
/// the repository that namespace names (library-sources.json, or kscript repo add owner/repo --as name). A name with no
/// namespace is in the kscript namespace. They install into the project's providers/ folder and are recorded under
/// kscript.json's "providers".
/// </summary>
public static partial class LibCommand
{
    private const string ProvidersTable = LibraryDependency.ProvidersTable;

    public static int RunProviders(string[] args, TextWriter output, TextWriter error) =>
        RunProviders(args, output, error, WorkingFolder.Current, new HttpClientHandler { AllowAutoRedirect = false });

    internal static int RunProviders(string[] args, TextWriter output, TextWriter error, string workingDirectory, HttpMessageHandler handler)
    {
        using var client = new HttpClient(new GitHubRedirects(handler)) { MaxResponseContentBufferSize = SizeLimit };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("kscript-lib/1");
        if (args is ["add" or "restore" or "update", "--help" or "-h"] or ["--help" or "-h"])
        {
            CliReference.PrintCommand(output, CliReference.Find("provider"));
            return ExitCodes.Ok;
        }
        VersionRequest version = null;
        string input = args.Length == 2 ? SplitVersion(args[1], out version) : null;
        string name = null;
        bool valid = args switch
        {
            ["add", _] or ["update", _] => TryParseProviderName(input, out name),
            ["update"] or ["restore"] => true,
            _ => false,
        };
        if (!valid)
        {
            error.WriteLine(input != null && args[0] is "add" or "update"
                ? $"'{args[1]}' is not a provider name. Name one as namespace/name[@version], such as kscript/docker@1.2.0, or docker for kscript/docker."
                : CliReference.Usage("provider"));
            return ExitCodes.Usage;
        }
        try
        {
            ProjectConfig project = ProjectConfig.FindAndLoad(workingDirectory);
            if (args[0] != "add" && project == null)
            {
                error.WriteLine($"No {ProjectConfig.FileName} was found. Run kscript provider {args[0]} in your project.");
                return ExitCodes.Usage;
            }
            project ??= ProjectConfig.Default(workingDirectory);
            string providers = Path.GetFullPath(Path.Combine(project.Directory, ProvidersFolder));
            CheckDestination(project.Directory, providers);
            var folders = new Folders(providers, providers);
            switch (args[0])
            {
                case "restore":
                    foreach (var pin in project.Providers.Values)
                        Install(client, ProviderSource(pin), pin.Commit, folders, project.SiteRoot, output, ProviderSource(pin).Url,
                            requireCommit: true, pin.Version).GetAwaiter().GetResult();
                    if (project.Providers.Count == 0) output.WriteLine("No providers to restore.");
                    break;
                case "update":
                    Update(client, project, project.Providers, ProvidersTable, folders, name, version, output).GetAwaiter().GetResult();
                    break;
                default:
                    var installed = AddProvider(client, name, version, project, folders, output).GetAwaiter().GetResult();
                    ProjectLibraries.Record(project.Directory, installed, table: ProvidersTable);
                    break;
            }
            return ExitCodes.Ok;
        }
        catch (ProjectConfigException ex) { error.WriteLine(ex.Message); return ExitCodes.Usage; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException or JsonException)
        {
            error.WriteLine($"Could not {args[0]} {name ?? "the project's providers"}: {ex.Message}");
            return ExitCodes.Failed;
        }
    }

    /// <summary>namespace/name, or a bare name in the kscript namespace: kscript/docker either way.</summary>
    internal static bool TryParseProviderName(string input, out string name)
    {
        name = null;
        var match = Regex.Match(input ?? "", @"\A(?:(?<namespace>[^/@]+)/)?(?<name>[^/@]+)\z");
        if (!match.Success) return false;
        string space = match.Groups["namespace"].Success ? match.Groups["namespace"].Value : LibrarySources.DefaultNamespace;
        string folder = match.Groups["name"].Value;
        if (!LibrarySources.IsNamespace(space) || !IsLibraryName(folder)) return false;
        name = space + "/" + folder;
        return true;
    }

    /// <summary>Where a recorded provider came from: a providers/&lt;name&gt;/ folder on a repository's default branch.</summary>
    private static Source ProviderSource(LibraryDependency pin)
    {
        if (Source.TryParseDirect(pin.Source, out var parsed) && parsed.Url == pin.Source && parsed.Provider && parsed.Ref == "HEAD" && parsed.Name == pin.Folder)
            return parsed;
        throw new ProjectConfigException($"Invalid provider '{pin.Name}' in kscript.json. Its source must be the providers/{pin.Folder} folder of a GitHub repository, as kscript provider add recorded it.");
    }

    private static async Task<LibraryDependency> AddProvider(HttpClient client, string name, VersionRequest version, ProjectConfig project, Folders folders, TextWriter output)
    {
        string space = name[..name.IndexOf('/')], folder = name[(name.IndexOf('/') + 1)..];
        if (project.Providers.TryGetValue(name, out var pinned))
        {
            // Already in kscript.json: add installs what it records. Another version is kscript provider update's job.
            if (version != null && (pinned.Version == null || !version.Matches(SemanticVersion.Parse(pinned.Version))))
                throw new IOException($"kscript.json already has {pinned.Name} at {pinned.Version ?? pinned.Commit}. Run kscript provider update {pinned.Name}@{version.Text} to change it.");
            var recorded = ProviderSource(pinned);
            return await Install(client, recorded, pinned.Commit, folders, project.SiteRoot, output, recorded.Url, requireCommit: true, pinned.Version)
                with { Name = pinned.Name };
        }
        if (project.Providers.Values.FirstOrDefault(p => p.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)) is { } other)
            throw new IOException($"{other.Name} is already installed in providers/{other.Folder}/, where {name} would go. Keep one of them.");

        var namespaces = await ProviderNamespaces(client, project.Directory);
        if (!namespaces.TryGetValue(space, out string repository))
            throw new IOException($"There is no provider namespace called {space}. Known: {string.Join(", ", namespaces.Keys.Order(StringComparer.Ordinal))}. Register yours with kscript repo add owner/repo --as {space}.");
        Source.TryParseDirect(repository, out var root);
        var source = root with { Ref = "HEAD", Folder = ProvidersFolder + "/" + folder };

        var release = await FindRelease(client, source, version);
        string commit = release?.Commit ?? await ResolveCommit(client, root);
        if (!await PublishesProvider(client, repository, commit, folder))
        {
            bool library = await PublishesLibrary(client, repository, commit, folder);
            throw new IOException($"{repository} has no provider called {folder}." + (library ? $" {folder} is a library there: kscript lib add {folder}." : ""));
        }
        // One name is one thing in a repository: its tags (docker/v1.2.0) can't release both a library and a provider.
        if (await PublishesLibrary(client, repository, commit, folder))
            throw new IOException($"{repository} has both a library and a provider called {folder}, so its versions can't tell them apart. Ask its publisher to rename one.");
        if (release == null) output.WriteLine($"{name} has no released versions yet, so this is the newest commit on its default branch.");
        var installed = await Install(client, source, commit, folders, project.SiteRoot, output, source.Url, requireCommit: true, release?.Version);
        return installed with { Name = name };
    }

    /// <summary>A library folder in a repository at a revision: libraries/&lt;name&gt;/kscript.json, asked of raw files.</summary>
    private static async Task<bool> PublishesLibrary(HttpClient client, string repository, string revision, string name)
    {
        string file = Uri.EscapeDataString(name);
        using var response = await client.GetAsync($"https://raw.githubusercontent.com/{repository}/{revision}/{LibrariesFolder}/{file}/{ProjectConfig.FileName}");
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>
    /// Provider namespaces: those library-sources.json names on KScript's default branch now (else the ones this build
    /// shipped with), then the ones this project registered with kscript repo add owner/repo --as name.
    /// </summary>
    private static async Task<Dictionary<string, string>> ProviderNamespaces(HttpClient client, string projectDirectory)
    {
        IReadOnlyDictionary<string, string> listed = LibrarySources.Namespaces;
        try
        {
            using var response = await client.GetAsync(LibrarySources.LiveUrl);
            if (response.IsSuccessStatusCode) listed = LibrarySources.ParseNamespaces(await response.Content.ReadAsStringAsync());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException) { }
        var namespaces = new Dictionary<string, string>(listed, StringComparer.Ordinal);
        foreach (var (space, repository) in LibraryRepositories.Namespaces(projectDirectory))
            namespaces.TryAdd(space, repository);
        return namespaces;
    }

    /// <summary>
    /// The provider kscript provider add would install for a library name, for lib add's "that's a provider" hint:
    /// kscript/docker for docker, when a listed namespace publishes one. Null when none does.
    /// </summary>
    private static async Task<string> ProviderNamed(HttpClient client, string name)
    {
        try
        {
            foreach (var (space, repository) in await ProviderNamespaces(client, null))
                if (await PublishesProvider(client, repository, "HEAD", name)) return space == LibrarySources.DefaultNamespace ? name : space + "/" + name;
        }
        catch (HttpRequestException) { }
        return null;
    }
}
