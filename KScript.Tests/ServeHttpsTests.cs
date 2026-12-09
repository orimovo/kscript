using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KScript.Pages;
using KScript.Projects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KScript.Tests;

/// <summary>
/// HTTPS in kscript serve (serve.https): the lean server answers TLS connections on their own port through an
/// SslStream, plain ones as before; certificates come from PEM or PKCS#12 files, are loaded again when renewed, or
/// are a development certificate for localhost.
/// </summary>
public sealed class ServeHttpsTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("kscript-https-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    /// <summary>A certificate for 127.0.0.1 and localhost, written as fullchain-style PEM files; returns their paths.</summary>
    private (string cert, string key, string thumbprint) WritePem(string name = "site")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        string certFile = Path.Combine(folder, name + ".pem"), keyFile = Path.Combine(folder, name + ".key");
        File.WriteAllText(certFile, certificate.ExportCertificatePem());
        File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
        return (certFile, keyFile, certificate.Thumbprint);
    }

    /// <summary>A lean server answering plain HTTP on one port and HTTPS on another.</summary>
    private static async Task<(WebApplication app, int plain, int secure)> Start(HttpsCertificates certificates, RequestDelegate handler)
    {
        int plain = TestServer.FreePort(), secure = TestServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IServer>(new LeanServer("127.0.0.1", plain, new ServeHttps(secure, certificates)));
        WebApplication app = builder.Build();
        app.Run(handler);
        await app.StartAsync();
        return (app, plain, secure);
    }

    /// <summary>Opens a TLS connection, sends the raw requests and reads until the server closes; also gives the certificate and ALPN.</summary>
    private static async Task<(string answer, string thumbprint, string alpn)> ExchangeTls(int port, params string[] sends)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            ApplicationProtocols = new List<SslApplicationProtocol> { SslApplicationProtocol.Http2, SslApplicationProtocol.Http11 },
        });
        foreach (string send in sends)
        {
            await tls.WriteAsync(Encoding.UTF8.GetBytes(send));
            await Task.Delay(30);
        }
        var received = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await tls.CopyToAsync(received, timeout.Token);
        }
        catch (IOException)
        {
            // A connection closed without TLS's goodbye still delivered what came before.
        }
        string thumbprint = new X509Certificate2(tls.RemoteCertificate!).Thumbprint;
        return (Encoding.UTF8.GetString(received.ToArray()), thumbprint, tls.NegotiatedApplicationProtocol.ToString());
    }

    private static Task Echo(HttpContext http)
    {
        string text = $"{http.Request.Scheme} {http.Request.Method} {http.Request.Path}";
        http.Response.ContentLength = Encoding.UTF8.GetByteCount(text);
        return http.Response.WriteAsync(text);
    }

    [Fact]
    public async Task Https_answers_kept_alive_requests_while_the_plain_port_still_answers()
    {
        var (cert, key, thumbprint) = WritePem();
        using var certificates = HttpsCertificates.FromFiles(cert, key);
        var (app, plain, secure) = await Start(certificates, Echo);
        try
        {
            var (answer, served, alpn) = await ExchangeTls(secure,
                "GET /one HTTP/1.1\r\nHost: localhost\r\n\r\n",
                "GET /two HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            Assert.Equal(thumbprint, served);
            // HTTP/2 is offered but the server speaks HTTP/1.1, and says so.
            Assert.Equal("http/1.1", alpn);
            Assert.Contains("https GET /one", answer);
            Assert.Contains("https GET /two", answer);
            Assert.Contains("Connection: close\r\n", answer);

            using var http = new HttpClient();
            Assert.Equal("http GET /plain", await http.GetStringAsync($"http://127.0.0.1:{plain}/plain"));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Request_bodies_and_large_responses_go_through_tls()
    {
        var (cert, key, _) = WritePem();
        using var certificates = HttpsCertificates.FromFiles(cert, key);
        var (app, _, secure) = await Start(certificates, async http =>
        {
            string body = await new StreamReader(http.Request.Body).ReadToEndAsync();
            // Bigger than one TLS record and than the server's own send buffer.
            await http.Response.WriteAsync(string.Concat(Enumerable.Repeat(body, 2000)));
        });
        try
        {
            string payload = "name=Ada&lang=kscript";
            var (answer, _, _) = await ExchangeTls(secure,
                $"POST /form HTTP/1.1\r\nHost: localhost\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n{payload}");
            Assert.StartsWith("HTTP/1.1 200 OK", answer);
            Assert.Equal(2000, (answer.Length - answer.Replace(payload, string.Empty).Length) / payload.Length);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_client_speaking_plain_http_to_the_https_port_is_closed_without_stopping_the_server()
    {
        var (cert, key, _) = WritePem();
        using var certificates = HttpsCertificates.FromFiles(cert, key);
        var (app, _, secure) = await Start(certificates, Echo);
        try
        {
            using (var client = new TcpClient())
            {
                await client.ConnectAsync("127.0.0.1", secure);
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
                var buffer = new byte[256];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { while (await stream.ReadAsync(buffer, timeout.Token) > 0) { } }
                catch (IOException) { }
            }
            var (answer, _, _) = await ExchangeTls(secure, "GET /after HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
            Assert.Contains("https GET /after", answer);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_renewed_certificate_is_used_for_new_connections_without_a_restart()
    {
        var (cert, key, first) = WritePem();
        using var certificates = HttpsCertificates.FromFiles(cert, key);
        var (app, _, secure) = await Start(certificates, Echo);
        try
        {
            Assert.Equal(first, (await ExchangeTls(secure, "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n")).thumbprint);
            // Nothing changed: nothing is loaded.
            Assert.False(certificates.Recheck());

            // As certbot renews: new files where the old ones were.
            var (renewedCert, renewedKey, second) = WritePem("renewed");
            File.Copy(renewedCert, cert, overwrite: true);
            File.Copy(renewedKey, key, overwrite: true);
            File.SetLastWriteTimeUtc(cert, DateTime.UtcNow.AddSeconds(5));
            Assert.True(certificates.Recheck());

            Assert.Equal(second, (await ExchangeTls(secure, "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n")).thumbprint);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Certificate_files_a_provider_is_to_write_are_loaded_once_written()
    {
        string cert = Path.Combine(folder, "live", "fullchain.pem"), key = Path.Combine(folder, "live", "privkey.pem");
        var log = new StringWriter();
        using var certificates = HttpsCertificates.WhenWritten(cert, key, log);
        Assert.True(certificates.Waiting);
        string standIn = certificates.Certificate.Thumbprint;
        var (app, _, secure) = await Start(certificates, Echo);
        try
        {
            // Until the files are there, a stand-in answers.
            Assert.Equal(standIn, (await ExchangeTls(secure, "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n")).thumbprint);
            Assert.False(certificates.Recheck());

            var (written, writtenKey, thumbprint) = WritePem("issued");
            Directory.CreateDirectory(Path.GetDirectoryName(cert)!);
            File.Copy(written, cert);
            File.Copy(writtenKey, key);
            Assert.True(certificates.Recheck());
            Assert.False(certificates.Waiting);
            Assert.Contains("loaded the certificate from", log.ToString());
            Assert.Equal(thumbprint, (await ExchangeTls(secure, "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n")).thumbprint);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        // Files that are already there are simply loaded.
        using var ready = HttpsCertificates.WhenWritten(cert, key);
        Assert.False(ready.Waiting);
    }

    [Fact]
    public void A_renewal_that_cannot_be_read_keeps_the_certificate_in_use()
    {
        var (cert, key, first) = WritePem();
        var log = new StringWriter();
        using var certificates = HttpsCertificates.FromFiles(cert, key, log: log);
        File.WriteAllText(cert, "half written");
        Assert.False(certificates.Recheck());
        Assert.Equal(first, certificates.Certificate.Thumbprint);
        Assert.Contains("previous certificate is still used", log.ToString());
    }

    [Fact]
    public void A_pfx_file_with_its_password_is_loaded_with_its_chain()
    {
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 root = new CertificateRequest("CN=Test root", rootKey, HashAlgorithmName.SHA256) { CertificateExtensions = { new X509BasicConstraintsExtension(true, false, 0, true) } }
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(60));
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 issued = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256)
            .Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30), new byte[] { 1, 2, 3, 4 });
        using X509Certificate2 leaf = issued.CopyWithPrivateKey(leafKey);
        var collection = new X509Certificate2Collection { leaf, X509CertificateLoader.LoadCertificate(root.RawData) };
        string file = Path.Combine(folder, "site.pfx");
        File.WriteAllBytes(file, collection.Export(X509ContentType.Pkcs12, "secret")!);

        var (loaded, chain) = HttpsCertificates.Load(file, null, "secret");
        Assert.Equal(leaf.Thumbprint, loaded.Thumbprint);
        Assert.Equal(root.Thumbprint, Assert.Single(chain).Thumbprint);

        var wrong = Assert.Throws<HttpsCertificateException>(() => HttpsCertificates.Load(file, null, "nope"));
        Assert.Contains("password_env", wrong.Message);
    }

    [Fact]
    public void Missing_files_and_a_certificate_without_its_key_say_what_to_fix()
    {
        var missing = Assert.Throws<HttpsCertificateException>(() => HttpsCertificates.FromFiles(Path.Combine(folder, "none.pem")));
        Assert.Contains("serve.https.cert", missing.Message);

        var (cert, _, _) = WritePem();
        var keyless = Assert.Throws<HttpsCertificateException>(() => HttpsCertificates.FromFiles(cert));
        Assert.Contains("serve.https.key", keyless.Message);

        var noKeyFile = Assert.Throws<HttpsCertificateException>(() => HttpsCertificates.FromFiles(cert, Path.Combine(folder, "none.key")));
        Assert.Contains("private key file", noKeyFile.Message);
    }

    [Fact]
    public void The_development_certificate_is_for_localhost_and_kept_between_runs()
    {
        using var first = HttpsCertificates.ForDevelopment(folder);
        using var second = HttpsCertificates.ForDevelopment(folder);
        Assert.True(first.Development);
        Assert.Equal(first.Certificate.Thumbprint, second.Certificate.Thumbprint);
        var names = first.Certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains("localhost", names.EnumerateDnsNames());
        Assert.Contains(System.Net.IPAddress.Loopback, names.EnumerateIPAddresses());
        Assert.True(first.Certificate.NotAfter > DateTime.Now.AddDays(300));
    }

    [Fact]
    public void Plain_requests_redirect_to_the_same_address_over_https()
    {
        var https = new ServeHttps(8443, null, redirect: true);
        Assert.Equal("https://example.com:8443/docs?page=2", https.RedirectTarget("example.com:8080", "", "/docs", "?page=2"));
        Assert.Equal("https://[::1]:8443/", https.RedirectTarget("[::1]:8080", "", "/", ""));
        Assert.Equal("https://example.com/", new ServeHttps(443, null).RedirectTarget("example.com", "", "/", ""));
        Assert.Equal("https://localhost:8443/", https.RedirectTarget("", "", "/", ""));
    }

    [Fact]
    public async Task Kscript_serve_redirects_plain_http_and_serves_pages_over_https()
    {
        string site = Path.Combine(folder, "site");
        Directory.CreateDirectory(site);
        File.WriteAllText(Path.Combine(site, "index.html"), "<p>{ 6 * 7 }</p>");
        var (cert, key, _) = WritePem();
        using var certificates = HttpsCertificates.FromFiles(cert, key);
        int plain = TestServer.FreePort(), secure = TestServer.FreePort();
        var pages = new PageSite(site) { Https = new ServeHttps(secure, certificates, redirect: true) };
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource<string>();
        Task<int> server = PageServer.RunAsync(pages, plain, "127.0.0.1", TextWriter.Null, handler: null, stop.Token, onStarted: url => started.TrySetResult(url));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            using var noRedirects = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            HttpResponseMessage moved = await noRedirects.GetAsync($"http://127.0.0.1:{plain}/?page=2");
            Assert.Equal(308, (int)moved.StatusCode);
            Assert.Equal($"https://127.0.0.1:{secure}/?page=2", moved.Headers.Location!.ToString());

            using var trusting = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
            Assert.Contains("<p>42</p>", await trusting.GetStringAsync($"https://127.0.0.1:{secure}/"));

            // A certificate authority asks for its challenge answer over plain HTTP: that path isn't redirected, and
            // .well-known is the one dot folder that is served. Other dot folders stay hidden.
            Directory.CreateDirectory(Path.Combine(site, ".well-known", "acme-challenge"));
            File.WriteAllText(Path.Combine(site, ".well-known", "acme-challenge", "token-1"), "token-1.thumbprint");
            HttpResponseMessage challenge = await noRedirects.GetAsync($"http://127.0.0.1:{plain}/.well-known/acme-challenge/token-1");
            Assert.Equal(200, (int)challenge.StatusCode);
            Assert.Equal("token-1.thumbprint", await challenge.Content.ReadAsStringAsync());
            Directory.CreateDirectory(Path.Combine(site, ".secret"));
            File.WriteAllText(Path.Combine(site, ".secret", "a.txt"), "no");
            Assert.Equal(404, (int)(await trusting.GetAsync($"https://127.0.0.1:{secure}/.secret/a.txt")).StatusCode);
            Assert.Equal(404, (int)(await trusting.GetAsync($"https://127.0.0.1:{secure}/.well-known/.secret/a.txt")).StatusCode);
        }
        finally
        {
            stop.Cancel();
            await server;
        }
    }

    [Fact]
    public void Serve_https_settings_are_read_from_kscript_json()
    {
        string file = Path.Combine(Path.GetTempPath(), "proj", ProjectConfig.FileName);
        ProjectConfig on = ProjectConfig.Parse("""{ "serve": { "https": true } }""", file);
        Assert.True(on.Serve.Https.Enabled);
        Assert.Equal(HttpsServeSettings.DefaultPort, on.Serve.Https.Port);
        Assert.Null(on.Serve.Https.Cert);

        ProjectConfig full = ProjectConfig.Parse("""
            { "serve": { "https": { "port": 443, "cert": "certs/fullchain.pem", "key": "certs/privkey.pem", "password_env": "CERT_PASSWORD", "redirect": true } } }
            """, file);
        Assert.Empty(full.Warnings);
        Assert.True(full.Serve.Https.Enabled);
        Assert.Equal(443, full.Serve.Https.Port);
        Assert.Equal("certs/fullchain.pem", full.Serve.Https.Cert);
        Assert.Equal("certs/privkey.pem", full.Serve.Https.Key);
        Assert.Equal("CERT_PASSWORD", full.Serve.Https.PasswordEnv);
        Assert.True(full.Serve.Https.Redirect);

        Assert.False(ProjectConfig.Parse("""{ "serve": { "https": { "enabled": false, "cert": "a.pem" } } }""", file).Serve.Https.Enabled);
        Assert.False(ProjectConfig.Parse("{}", file).Serve.Https.Enabled);

        ProjectConfig odd = ProjectConfig.Parse("""{ "serve": { "https": { "certificate": "a.pem", "port": 0 } } }""", file);
        Assert.Contains(odd.Warnings, w => w.Contains("'certificate'") && w.Contains("cert"));
        Assert.Contains(odd.Warnings, w => w.Contains("serve.https.port"));

        ProjectConfig keyOnly = ProjectConfig.Parse("""{ "serve": { "https": { "key": "privkey.pem" } } }""", file);
        Assert.Contains(keyOnly.Errors, e => e.Contains("serve.https.cert"));
    }
}
