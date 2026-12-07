using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace KScript.Tests;

/// <summary>
/// GitHub as kscript lib add sees orimovo/kscript-libs, publishing the providers the Docker kit installs: docker,
/// postgres and mysql, each a small stand-in with the fields the generated environment gives it.
/// </summary>
internal sealed class FakeProviders : HttpMessageHandler
{
    internal const string Sha = "feedfacefeedfacefeedfacefeedfacefeedface";

    internal static readonly Dictionary<string, string> Sources = new()
    {
        ["docker"] = Provider("Docker", "Runs the project in Docker.", "mount: bool = false"),
        ["postgres"] = Provider("Postgres", "PostgreSQL beside the project.", "database?: string", "user: string = 'app'", "password: string = 'secret'"),
        ["mysql"] = Provider("MySql", "MySQL beside the project.", "database?: string", "user: string = 'app'", "password: string = 'secret'"),
    };

    private static string Provider(string type, string doc, params string[] fields) =>
        $"import KScript.Run\n\n/// {doc}\ntype {type} extends Provider {{\n" + string.Concat(fields.Select(f => $"  {f}\n"))
        + "\n  fn provide(setup: Setup) {\n  }\n}\n";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string path = request.RequestUri.AbsolutePath;
        var response = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        if (request.RequestUri.Host == "api.github.com" && path == "/repos/orimovo/kscript-libs/commits/HEAD")
            response = Ok(new StringContent(JsonSerializer.Serialize(new { sha = Sha })));
        else if (request.RequestUri.Host == "api.github.com" && path.StartsWith("/repos/orimovo/kscript-libs/contents/providers/", StringComparison.Ordinal)
            && Sources.ContainsKey(path.Split('/')[^1]))
            response = Ok(new StringContent("[]"));
        else if (request.RequestUri.Host == "codeload.github.com" && path == "/orimovo/kscript-libs/zip/" + Sha)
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
                using var writer = new StreamWriter(archive.CreateEntry($"kscript-libs-{Sha}/providers/{name}/{name}.kscript").Open());
                writer.Write(source);
            }
        }
        return bytes.ToArray();
    }
}
