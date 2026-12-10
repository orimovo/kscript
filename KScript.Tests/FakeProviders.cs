using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace KScript.Tests;

/// <summary>
/// GitHub as kscript provider add sees it, with library-sources.json naming one stand-in repository as the kscript namespace, which publishes the
/// providers the Docker and deploy kits install: docker, server, caddy, postgres and mysql, each a small stand-in with the fields the generated
/// environment gives it.
/// </summary>
internal sealed class FakeProviders : HttpMessageHandler
{
    internal const string Repository = "example/providers";
    internal const string Sha = "feedfacefeedfacefeedfacefeedfacefeedface";

    internal static readonly Dictionary<string, string> Sources = new()
    {
        ["docker"] = Provider("Docker", "Runs the project in Docker.", "mount: bool = false", "image?: string", "read_only: bool = false", "memory?: string"),
        ["server"] = Provider("Server", "Deploys the project to a server.", "host?: string", "key?: string", "known_hosts?: string", "folder: string", "registry?: map", "secrets: list = []")
            .Replace("  fn provide(setup: Setup) {\n  }\n", "  fn provide(setup: Setup) {\n  }\n\n  fn deploy(setup: Setup): int => 0\n"),
        ["caddy"] = Provider("Caddy", "Answers HTTPS in front of the project.", "domains: list", "email?: string"),
        ["postgres"] = Provider("Postgres", "PostgreSQL beside the project.", "database?: string", "user: string = 'app'", "password: string = 'secret'"),
        ["mysql"] = Provider("MySql", "MySQL beside the project.", "database?: string", "user: string = 'app'", "password: string = 'secret'"),
        ["backups"] = Provider("Backups", "Backs up the database.", "keep: int = 7"),
        ["rustfs"] = Provider("RustFS", "RustFS, an S3-compatible store, beside the project.", "bucket: string = 'uploads'", "key: string = 'kscript'", "secret: string = 'kscript-secret'"),
    };

    private static string Provider(string type, string doc, params string[] fields) =>
        $"import KScript.Run\n\n/// {doc}\ntype {type} extends Provider {{\n" + string.Concat(fields.Select(f => $"  {f}\n"))
        + "\n  fn provide(setup: Setup) {\n  }\n}\n";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string path = request.RequestUri.AbsolutePath;
        var response = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        if (request.RequestUri.AbsoluteUri == LibrarySources.LiveUrl)
            response = Ok(new StringContent(JsonSerializer.Serialize(new { repositories = new[] { Repository }, namespaces = new { kscript = Repository } })));
        else if (request.RequestUri.Host == "api.github.com" && path == "/repos/" + Repository + "/commits/HEAD")
            response = Ok(new StringContent(JsonSerializer.Serialize(new { sha = Sha })));
        else if (request.RequestUri.Host == "api.github.com" && path.StartsWith("/repos/" + Repository + "/contents/providers/", StringComparison.Ordinal)
            && Sources.ContainsKey(path.Split('/')[^1]))
            response = Ok(new StringContent("[]"));
        else if (request.RequestUri.Host == "raw.githubusercontent.com" && path.StartsWith("/" + Repository + "/", StringComparison.Ordinal)
            && path.Split('/') is [_, _, _, _, "providers", var name, var file] && file == name + ".kscript" && Sources.TryGetValue(name, out string script))
            response = Ok(new StringContent(script));
        else if (request.RequestUri.Host == "codeload.github.com" && path == "/" + Repository + "/zip/" + Sha)
            response = Ok(new ByteArrayContent(Archive()));
        return Task.FromResult(response);
    }

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static byte[] Archive()
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, source) in Sources)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"providers-{Sha}/providers/{name}/{name}.kscript").Open());
                writer.Write(source);
            }
        }
        return bytes.ToArray();
    }
}
