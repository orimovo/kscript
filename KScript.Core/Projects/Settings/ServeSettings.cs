using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KScript.Projects
{
    /// <summary>The <c>serve</c> section: what <c>kscript serve</c> uses when no options are given.</summary>
    public sealed class ServeSettings
    {
        /// <summary>The site folder, relative to kscript.json.</summary>
        public string Root { get; set; } = ".";

        /// <summary>A folder, relative to kscript.json, whose files are served from the site's root as they are; null for none.</summary>
        public string Public { get; set; }
        public int Port { get; set; } = 8080;
        public string Host { get; set; } = "localhost";

        /// <summary>True to serve the docs, with a page about this project, next to the site (as <c>--with-docs</c> does).</summary>
        public bool Docs { get; set; }

        /// <summary>The port the docs are served on; null picks 4180, or a free port if that is in use.</summary>
        public int? DocsPort { get; set; }
        public DockerServeSettings Docker { get; } = new DockerServeSettings();

        /// <summary>
        /// serve.restart: on_failure runs the site in a child process and starts it again when it crashes; no serves it
        /// in kscript's own process. Null (not set) is on_failure in production and no elsewhere.
        /// </summary>
        public string Restart { get; set; }

        public const string OnFailure = "on_failure";

        public const string No = "no";
        /// <summary>serve.https: HTTPS served by kscript serve itself, next to the plain port.</summary>
        public HttpsServeSettings Https { get; } = new HttpsServeSettings();
    }

    /// <summary>
    /// serve.https: kscript serve answers HTTPS on its own port, with a certificate from files (PEM or PKCS#12), or a
    /// development certificate it makes for localhost when no files are named.
    /// </summary>
    public sealed class HttpsServeSettings
    {
        /// <summary>The port HTTPS is served on when serve.https.port isn't set.</summary>
        public const int DefaultPort = 8443;

        /// <summary>True to serve HTTPS (serve.https: true, or an object without enabled: false).</summary>
        public bool Enabled { get; set; }

        public int Port { get; set; } = DefaultPort;

        /// <summary>The certificate file, as written in kscript.json: .pem/.crt (with key) or .pfx/.p12. Null makes a development certificate.</summary>
        public string Cert { get; set; }

        /// <summary>The private key file for a PEM certificate; null when the key is in the certificate file.</summary>
        public string Key { get; set; }

        /// <summary>The environment variable holding the password of a .pfx/.p12 file or an encrypted PEM key.</summary>
        public string PasswordEnv { get; set; }

        /// <summary>True to answer every plain HTTP request with a redirect to the same address over HTTPS.</summary>
        public bool Redirect { get; set; }
    }

    /// <summary>How kscript serve launches the project's Docker Compose service.</summary>
    public sealed class DockerServeSettings
    {
        /// <summary>Null means detect a Compose file for local serving.</summary>
        public bool? Enabled { get; set; }
        public string ComposeFile { get; set; }
        public string Service { get; set; } = "app";
        public bool Build { get; set; } = true;

        /// <summary>Container directory for the read-only project mount. Null uses the image's files.</summary>
        public string Mount { get; set; } = "/app";
    }
}
