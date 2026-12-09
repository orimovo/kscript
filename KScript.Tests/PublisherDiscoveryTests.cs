using System.IO.Compression;
using System.Net;
using System.Text.Json;
using KScript.Cli;

namespace KScript.Tests;

public sealed class PublisherDiscoveryTests : IDisposable
{
    private const string Main = "orimovo/kscript";
    private const string Sdk = "orimovo/kscript-sdks";
    private const string Name = "isolink-connect";
    private const string Sha = "1234567890abcdef1234567890abcdef12345678";
    private readonly string project = Directory.CreateTempSubdirectory("kscript-publisher-").FullName;
    private readonly GitHub github = new();

    public void Dispose() => Directory.Delete(project, recursive: true);

    private sealed class GitHub : HttpMessageHandler
    {
        /// <summary>library-sources.json as master serves it; null answers 404, so the built-in list is used.</summary>
        internal string Sources { get; set; }
        internal HashSet<string> Unreachable { get; } = new();
        internal HashSet<string> Folders { get; } = new();
        internal Dictionary<string, string> Manifests { get; } = new();
        internal List<Uri> Requests { get; } = new();
        /// <summary>One repository whose contents lookups fail with this status, such as GitHub's rate limit.</summary>
        internal (string Repository, HttpStatusCode Status)? Failing { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri;
            Requests.Add(uri);
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (uri.AbsoluteUri == LibrarySources.LiveUrl)
            {
                if (Sources == null) response.StatusCode = HttpStatusCode.NotFound;
                else response.Content = new StringContent(Sources);
                return Task.FromResult(response);
            }
            if (Unreachable.Contains(parts[0] == "repos" ? parts[1] + "/" + parts[2] : parts[0] + "/" + parts[1]))
            {
                // A private or deleted repository: GitHub answers 404 to everything about it.
                response.StatusCode = HttpStatusCode.NotFound;
                return Task.FromResult(response);
            }
            if (uri.Host == "api.github.com" && parts[0] == "repos")
            {
                string repository = parts[1] + "/" + parts[2];
                if (parts[3] == "git")
                {
                    // No releases: every install here is from the default branch.
                    Assert.StartsWith("git/matching-refs/tags/", string.Join('/', parts.Skip(3)));
                    response.Content = new StringContent("[]");
                }
                else if (parts[3] == "commits")
                {
                    Assert.Equal("HEAD", parts[4]);
                    response.Content = new StringContent(JsonSerializer.Serialize(new { sha = Sha }));
                }
                else
                {
                    Assert.Equal("contents/libraries/" + Name, string.Join('/', parts.Skip(3)));
                    if (Failing is { } failing && failing.Repository == repository) response.StatusCode = failing.Status;
                    else if (Folders.Contains(repository)) response.Content = new StringContent("[]");
                    else response.StatusCode = HttpStatusCode.NotFound;
                }
            }
            else if (uri.Host == "raw.githubusercontent.com")
            {
                // No repository here publishes a provider: providers/<name>/<name>.kscript is never found.
                if (parts[3] == "providers")
                {
                    Assert.Equal($"providers/{Name}/{Name}.kscript", string.Join('/', parts.Skip(3)));
                    response.StatusCode = HttpStatusCode.NotFound;
                    return Task.FromResult(response);
                }
                Assert.Equal("kscript.json", parts[3]);
                if (Manifests.TryGetValue(parts[0] + "/" + parts[1], out string content))
                    response.Content = new StringContent(content);
                else response.StatusCode = HttpStatusCode.NotFound;
            }
            else if (uri.Host == "codeload.github.com")
            {
                Assert.Equal(Sha, parts[3]);
                string repository = parts[0] + "/" + parts[1];
                using var bytes = new MemoryStream();
                using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true))
                {
                    string prefix = parts[1] + "-" + Sha + "/" + (Folders.Contains(repository) ? "libraries/" + Name + "/" : "");
                    void Add(string path, string content)
                    {
                        using var writer = new StreamWriter(archive.CreateEntry(prefix + path).Open());
                        writer.Write(content);
                    }
                    Add("index.kscript", "fn installed() => true");
                    if (Manifests.TryGetValue(repository, out string manifest)) Add("kscript.json", manifest);
                }
                response.Content = new ByteArrayContent(bytes.ToArray());
            }
            else throw new InvalidOperationException($"Unexpected request {uri}");
            return Task.FromResult(response);
        }
    }

    private (int Code, string Error) Run(params string[] args)
    {
        using var errors = new StringWriter();
        int code = LibCommand.Run(args, TextWriter.Null, errors, project, github);
        return (code, errors.ToString());
    }

    private static string List(params string[] repositories) =>
        JsonSerializer.Serialize(new { repositories });

    private const string RootPackage = """
        { "name": "isolink-connect", /* public entry */ "library": { "entry": "index.kscript", "version": "1.0.0" }, }
        """;

    [Theory]
    [InlineData(Sdk, false)]
    [InlineData("orimovo/toolkit", true)]
    [InlineData("acme/.github", false)]
    [InlineData("waggr-gb/_tools", true)]
    [InlineData("acme/-tools", false)]
    [InlineData("waggr-gb/con", true)]
    [InlineData("acme/con.tools", false)]
    public void BareNameFindsALibraryInAnyListedSourceAndRestoresOnlyTheRecordedCommit(string repository, bool rootPackage)
    {
        string owner = repository.Split('/')[0];
        github.Sources = List(Main, owner + "/application", owner + "/broken-workspace", repository);
        github.Manifests[owner + "/application"] = "{ unfinished application config";
        github.Manifests[owner + "/broken-workspace"] = """{"name":"unrelated","library":"../missing"}""";
        if (rootPackage) github.Manifests[repository] = RootPackage;
        else github.Folders.Add(repository);

        var result = Run("add", Name);
        Assert.True(result.Code == ExitCodes.Ok, result.Error);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(project, "kscript.json")));
        var pin = config.RootElement.GetProperty("libraries").GetProperty(Name);
        string url = "https://github.com/" + repository + (rootPackage ? "" : "/tree/HEAD/libraries/" + Name);
        Assert.Equal(url, pin.GetProperty("source").GetString());
        Assert.Equal(Sha, pin.GetProperty("commit").GetString());
        Directory.Delete(Path.Combine(project, "lib"), recursive: true);
        github.Requests.Clear();
        result = Run("restore");
        Assert.True(result.Code == ExitCodes.Ok, result.Error);
        Assert.True(File.Exists(Path.Combine(project, "lib", Name, "index.kscript")));
        Assert.All(github.Requests, uri => Assert.Contains(Sha, uri.AbsoluteUri));
    }

    [Fact]
    public void ALibraryThatMovedIsFoundByTheSameNameWithoutANewRelease()
    {
        const string moved = "orimovo/new-home";
        Assert.DoesNotContain(moved, LibrarySources.Repositories);
        github.Sources = List(Main, moved);
        github.Folders.Add(moved);
        var result = Run("add", Name);
        Assert.True(result.Code == ExitCodes.Ok, result.Error);
        Assert.Contains("https://github.com/" + moved + "/tree/HEAD/libraries/" + Name, File.ReadAllText(Path.Combine(project, "kscript.json")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ unfinished")]
    [InlineData("""{ "repositories": [] }""")]
    [InlineData("""{ "repositories": ["not a repository"] }""")]
    public void AnUnreadableLiveListFallsBackToTheBuiltInOne(string served)
    {
        github.Sources = served;
        var result = Run("add", Name);
        Assert.Equal(ExitCodes.Failed, result.Code);
        foreach (string repository in LibrarySources.Repositories)
        {
            Assert.Contains(github.Requests, uri => uri.AbsolutePath.StartsWith("/repos/" + repository + "/"));
            Assert.Contains(repository, result.Error);
        }
    }

    [Fact]
    public void ASourceThatCannotBeReadIsSkippedNotFatal()
    {
        const string hidden = "orimovo/not-public-yet";
        github.Sources = List(hidden, Main);
        github.Unreachable.Add(hidden);
        github.Folders.Add(Main);
        var result = Run("add", Name);
        Assert.True(result.Code == ExitCodes.Ok, result.Error);
        Assert.Contains("https://github.com/" + Main + "/tree/HEAD/libraries/" + Name, File.ReadAllText(Path.Combine(project, "kscript.json")));
    }

    [Fact]
    public void CollisionListsEveryDistinctQualifiedChoiceAndLetsTheUserInstallEachOne()
    {
        const string registered = "partners/catalog", other = "orimovo/sdk-collection";
        Assert.True(LibraryRepositories.Add(project, registered));
        github.Sources = List(Main, other, other, Sdk);
        github.Folders.UnionWith(new[] { Main, registered, Sdk });
        github.Manifests[other] = RootPackage;
        const string original = "{ \"name\": \"consumer\" }\n";
        string config = Path.Combine(project, "kscript.json");
        File.WriteAllText(config, original);

        var result = Run("add", Name);
        Assert.Equal(ExitCodes.Failed, result.Code);
        Assert.Contains("There are 4 libraries named 'isolink-connect'. Did you mean?", result.Error);
        string[] choices = { Main, other, registered, Sdk };
        Assert.Equal(choices.Select(repo => "  " + repo + "@" + Name).Order(StringComparer.Ordinal),
            result.Error.Split(Environment.NewLine).Where(line => line.StartsWith("  ")));
        Assert.Equal(original, File.ReadAllText(config));
        Assert.False(Directory.Exists(Path.Combine(project, "lib")));
        Assert.DoesNotContain(github.Requests, uri => uri.Host == "codeload.github.com");

        foreach (string repo in choices)
        {
            File.WriteAllText(config, original);
            github.Requests.Clear();
            var selection = Run("add", repo + "@" + Name);
            Assert.True(selection.Code == ExitCodes.Ok, selection.Error);
            Assert.DoesNotContain(github.Requests, uri => uri.AbsoluteUri == LibrarySources.LiveUrl);
            Directory.Delete(Path.Combine(project, "lib"), recursive: true);
        }
    }

    [Fact]
    public void ASourceErrorOtherThanNotFoundStopsTheSearchInsteadOfPickingAnEarlierMatch()
    {
        github.Sources = List(Main, Sdk);
        github.Folders.Add(Main);
        github.Failing = (Sdk, HttpStatusCode.TooManyRequests);
        var result = Run("add", Name);
        Assert.Equal(ExitCodes.Failed, result.Code);
        Assert.Contains("429", result.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(project));
        Assert.DoesNotContain(github.Requests, uri => uri.Host == "codeload.github.com");
    }
}
