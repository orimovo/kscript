using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace KScript.Pages
{
    /// <summary>
    /// HTTPS for <c>kscript serve</c> (serve.https): the port, whether plain HTTP redirects to it, and the certificate.
    /// </summary>
    public sealed class ServeHttps
    {
        public ServeHttps(int port, HttpsCertificates certificates, bool redirect = false)
        {
            Port = port;
            Certificates = certificates;
            Redirect = redirect;
        }

        public int Port { get; }

        public HttpsCertificates Certificates { get; }

        /// <summary>True to answer every plain HTTP request with a 308 to the same address over HTTPS.</summary>
        public bool Redirect { get; }

        /// <summary>
        /// The HTTPS address of a plain request (its host, on <see cref="Port"/>), for <see cref="Redirect"/>. The host
        /// header's own port is dropped; 443 is left out of the address.
        /// </summary>
        public string RedirectTarget(string hostHeader, string pathBase, string path, string query)
        {
            string host = string.IsNullOrEmpty(hostHeader) ? "localhost" : hostHeader;
            // [::1]:8080 keeps its brackets; example.com:8080 loses the port.
            int close = host.LastIndexOf(']');
            int colon = host.LastIndexOf(':');
            if (colon > close) host = host[..colon];
            string port = Port == 443 ? string.Empty : ":" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return $"https://{host}{port}{pathBase}{path}{query}";
        }
    }

    /// <summary>
    /// The certificate kscript serve answers HTTPS with: loaded from files (PEM, with its key, or PKCS#12) and loaded
    /// again when they change, so a renewed certificate (certbot, acme.sh, a mounted secret) is used without a
    /// restart; or a development certificate for localhost that kscript makes and keeps.
    /// </summary>
    public sealed class HttpsCertificates : IDisposable
    {
        /// <summary>How often the files are looked at for a renewed certificate.</summary>
        internal static TimeSpan RecheckEvery = TimeSpan.FromSeconds(30);

        private readonly string certFile, keyFile, password;
        private readonly TextWriter log;
        private readonly Timer recheck;
        private string stamp;
        private SslServerAuthenticationOptions options;

        private HttpsCertificates(string certFile, string keyFile, string password, TextWriter log, bool development, bool waiting = false)
        {
            this.certFile = certFile;
            this.keyFile = keyFile;
            this.password = password;
            this.log = log;
            Development = development;
            if (waiting)
            {
                // Nothing to load yet: a stand-in answers HTTPS until a provider writes the files, which Recheck loads.
                stamp = "waiting";
                Waiting = true;
                byte[] standIn = MakeDevelopmentCertificate();
                Use((X509CertificateLoader.LoadPkcs12(standIn, null), new X509Certificate2Collection()));
            }
            else
            {
                stamp = Stamp();
                Use(Load(certFile, keyFile, password));
            }
            if (!development) recheck = new Timer(_ => Recheck(), null, RecheckEvery, RecheckEvery);
        }

        /// <summary>
        /// True while a stand-in certificate is in use because the files aren't there yet: a provider (such as one that
        /// gets certificates from Let's Encrypt) writes them once the site is running, and they are loaded then.
        /// </summary>
        public bool Waiting { get; private set; }

        /// <summary>The certificate's file.</summary>
        public string CertFile => certFile;

        /// <summary>True for the development certificate kscript made for localhost.</summary>
        public bool Development { get; }

        /// <summary>The certificate in use now.</summary>
        public X509Certificate2 Certificate { get; private set; }

        /// <summary>
        /// The TLS settings for a new connection: the current certificate (with its chain, sent in the handshake),
        /// HTTP/1.1 by ALPN, and the protocol versions the operating system allows (TLS 1.2 and 1.3).
        /// </summary>
        public SslServerAuthenticationOptions Options => Volatile.Read(ref options);

        /// <summary>Loads a certificate from files. Throws <see cref="HttpsCertificateException"/> with a fix when it can't.</summary>
        public static HttpsCertificates FromFiles(string certFile, string keyFile = null, string password = null, TextWriter log = null) =>
            new HttpsCertificates(certFile, keyFile, password, log, development: false);

        /// <summary>
        /// Certificate files a provider is still to write: a self-signed stand-in is used until they are there, and the
        /// files are loaded as soon as they are (<see cref="Recheck"/>, every 30 seconds or when the provider is done).
        /// </summary>
        public static HttpsCertificates WhenWritten(string certFile, string keyFile = null, TextWriter log = null) =>
            File.Exists(certFile) ? FromFiles(certFile, keyFile, null, log) : new HttpsCertificates(certFile, keyFile, null, log, development: false, waiting: true);

        /// <summary>
        /// The development certificate for localhost, 127.0.0.1 and ::1, kept in <paramref name="folder"/> and made
        /// again when it is missing or close to expiring. Browsers warn about it, since nobody they trust signed it.
        /// </summary>
        public static HttpsCertificates ForDevelopment(string folder, TextWriter log = null)
        {
            string file = Path.Combine(folder, "localhost.pfx");
            bool fresh = false;
            try
            {
                using var existing = File.Exists(file) ? X509CertificateLoader.LoadPkcs12FromFile(file, null) : null;
                fresh = existing != null && existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(7);
            }
            catch (CryptographicException)
            {
                // Unreadable: made again below.
            }
            if (!fresh)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(file, MakeDevelopmentCertificate());
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            return new HttpsCertificates(file, null, null, log, development: true);
        }

        /// <summary>A self-signed ECDSA P-256 certificate for localhost, as PKCS#12 bytes with no password, valid for a year.</summary>
        internal static byte[] MakeDevelopmentCertificate()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=localhost, O=KScript development certificate", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(System.Net.IPAddress.Loopback);
            names.AddIpAddress(System.Net.IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            DateTimeOffset now = DateTimeOffset.UtcNow;
            using X509Certificate2 certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
            return certificate.Export(X509ContentType.Pkcs12);
        }

        /// <summary>Looks at the files again and loads them if they changed; true when a new certificate is in use.</summary>
        public bool Recheck()
        {
            lock (recheckLock) return RecheckNow();
        }

        private readonly object recheckLock = new object();

        private bool RecheckNow()
        {
            string now;
            try
            {
                now = Stamp();
            }
            catch (IOException)
            {
                return false;
            }
            if (now == stamp || now.StartsWith("missing", StringComparison.Ordinal)) return false;
            stamp = now;
            try
            {
                Use(Load(certFile, keyFile, password));
                log?.WriteLine($"HTTPS: loaded the {(Waiting ? "" : "renewed ")}certificate from {certFile} ({Describe(Certificate)}).");
                Waiting = false;
                return true;
            }
            catch (HttpsCertificateException ex)
            {
                // Mid-renewal, or a mistake: the certificate in use stays until the files load.
                log?.WriteLine($"HTTPS: {certFile} changed but could not be loaded, so the previous certificate is still used. {ex.Message}");
                return false;
            }
        }

        /// <summary>What a certificate is for and until when, for the server's log.</summary>
        public static string Describe(X509Certificate2 certificate)
        {
            string names = string.Join(", ", certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>()
                .SelectMany(e => e.EnumerateDnsNames()).Take(3));
            if (names.Length == 0) names = certificate.GetNameInfo(X509NameType.SimpleName, false);
            return $"{names}, valid until {certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}";
        }

        private void Use((X509Certificate2 leaf, X509Certificate2Collection chain) loaded)
        {
            var context = SslStreamCertificateContext.Create(loaded.leaf, loaded.chain, offline: true);
            var next = new SslServerAuthenticationOptions
            {
                ServerCertificateContext = context,
                ApplicationProtocols = new System.Collections.Generic.List<SslApplicationProtocol> { SslApplicationProtocol.Http11 },
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            };
            Certificate = loaded.leaf;
            Volatile.Write(ref options, next);
        }

        /// <summary>The files' sizes and times, after following links (certbot's live/ folder holds links).</summary>
        private string Stamp()
        {
            string Of(string file)
            {
                if (file == null) return string.Empty;
                var info = new FileInfo(file);
                if (info.LinkTarget != null && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target) info = target;
                return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : "missing";
            }
            return Of(certFile) + ";" + Of(keyFile);
        }

        /// <summary>
        /// Reads a certificate and its private key: .pfx/.p12 (PKCS#12), or PEM (.pem, .crt, .cer) with the key in
        /// <paramref name="keyFile"/> or in the same file. Further certificates in the file are the chain.
        /// </summary>
        internal static (X509Certificate2 leaf, X509Certificate2Collection chain) Load(string certFile, string keyFile, string password)
        {
            if (!File.Exists(certFile))
                throw new HttpsCertificateException($"There is no certificate file at {certFile}. Check serve.https.cert in kscript.json.");
            if (keyFile != null && !File.Exists(keyFile))
                throw new HttpsCertificateException($"There is no private key file at {keyFile}. Check serve.https.key in kscript.json.");

            X509Certificate2 leaf;
            var chain = new X509Certificate2Collection();
            string extension = Path.GetExtension(certFile).ToLowerInvariant();
            try
            {
                if (extension is ".pfx" or ".p12")
                {
                    X509Certificate2Collection all = X509CertificateLoader.LoadPkcs12CollectionFromFile(certFile, password);
                    leaf = all.FirstOrDefault(c => c.HasPrivateKey)
                        ?? throw new HttpsCertificateException($"{certFile} holds no private key. Export the certificate with its key.");
                    foreach (X509Certificate2 other in all)
                        if (!ReferenceEquals(other, leaf)) chain.Add(other);
                }
                else
                {
                    leaf = string.IsNullOrEmpty(password)
                        ? X509Certificate2.CreateFromPemFile(certFile, keyFile)
                        : X509Certificate2.CreateFromEncryptedPemFile(certFile, password, keyFile);
                    var all = new X509Certificate2Collection();
                    all.ImportFromPemFile(certFile);
                    foreach (X509Certificate2 other in all)
                        if (other.Thumbprint != leaf.Thumbprint) chain.Add(other);
                    // Windows can't use a key that only lives in memory for TLS: it gets one it keeps, as PKCS#12.
                    if (OperatingSystem.IsWindows())
                    {
                        using X509Certificate2 pem = leaf;
                        leaf = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
                    }
                }
            }
            catch (CryptographicException ex)
            {
                string fix = extension is ".pfx" or ".p12"
                    ? "Check the file and its password (serve.https.password_env names the environment variable that holds it)."
                    : keyFile == null
                        ? "Name the private key file with serve.https.key, or put the key in the same PEM file."
                        : "Check that the key file holds the private key of this certificate.";
                throw new HttpsCertificateException($"Could not read the certificate in {certFile}: {ex.Message.TrimEnd('.')}. {fix}", ex);
            }
            if (!leaf.HasPrivateKey)
                throw new HttpsCertificateException($"{certFile} has no private key. Name the key file with serve.https.key.");
            return (leaf, chain);
        }

        public void Dispose() => recheck?.Dispose();
    }

    /// <summary>A certificate kscript serve can't use, with what to do about it.</summary>
    public sealed class HttpsCertificateException : Exception
    {
        public HttpsCertificateException(string message, Exception inner = null) : base(message, inner) { }
    }
}
