using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using KScript.Output;
using KScript.Runtime;

namespace KScript.Pages
{
    /// <summary>What a URL maps to in a site folder.</summary>
    public sealed class PageRoute
    {
        public enum RouteKind { Page, Static, NotFound, Stylesheet }

        public RouteKind Kind { get; init; }

        /// <summary>The file, relative to the site folder, with forward slashes.</summary>
        public string File { get; init; }

        public string Path
        {
            get
            {
                if (File == null) return null;
                string stem = File[..^System.IO.Path.GetExtension(File).Length];
                if (stem == "index") return "/";
                if (stem.EndsWith("/index", StringComparison.Ordinal)) stem = stem[..^6];
                return "/" + string.Join("/", stem.Split('/').Select(part =>
                    part.Length > 2 && part[0] == '[' && part[^1] == ']' ? "{" + part[1..^1] + "}" : Uri.EscapeDataString(part)));
            }
        }

        /// <summary>The locale from a /fr/... path prefix, when the site has translations for it.</summary>
        public string Locale { get; init; }

        /// <summary>For a static file from the public folder (serve.public): that folder. Null means the site folder.</summary>
        public string Folder { get; init; }

        /// <summary>Values captured by [name] segments, e.g. people/[id].html.</summary>
        public ScriptMap Params { get; init; } = new ScriptMap();
    }

    /// <summary>
    /// File-based routing for a site folder: <c>/people</c> is people.html, people.md or people/index.html;
    /// <c>/people/42</c> can match people/[id].html. Files and folders starting with _ or . are never served,
    /// and KScript sources (.kscript, .ks.xml and any other .xml) and kscript.json are never sent as text.
    /// </summary>
    public sealed class PageSite
    {
        private static readonly string[] PageExtensions = { ".html", ".htm", ".md" };
        private static readonly string[] HiddenExtensions = { ".xml", ".kscript" };

        public PageSite(string root)
        {
            Root = Path.GetFullPath(root);
            if (!Directory.Exists(Root)) throw new DirectoryNotFoundException($"Site folder not found: {root}");
        }

        public string Root { get; }
        public KScript.Runtime.ConfigValue StartupConfig { get; set; }

        /// <summary>
        /// serve.public: a folder whose files are served from the site's root, as they are (/brand/logo.png is
        /// public/brand/logo.png). A file in the site folder wins, and nothing in it is ever run as a page.
        /// </summary>
        public string PublicRoot { get; set; }

        /// <summary>The most bytes of files one request may upload (http.upload_limit in kscript.json; 8 MiB by default).</summary>
        public long UploadLimit { get; set; } = PageServer.DefaultUploadLimit;

        /// <summary>The most bytes a request's body may be when it carries no files (http.body_limit).</summary>
        public long BodyLimit { get; set; } = PageServer.DefaultBodyLimit;

        internal long RequestBudget { get; set; } = MemoryGuard.DefaultBudget;

        /// <summary>How long one request may run before it is stopped with a 503 (http.timeout); null for no limit.</summary>
        public TimeSpan? RequestTimeout { get; set; } = KScript.Projects.HttpSettings.DefaultTimeout;

        /// <summary>Which addresses code answering a request may call (http.outbound): private ones only when allowed.</summary>
        public KScript.Runtime.OutboundPolicy Outbound { get; set; } = new KScript.Runtime.OutboundPolicy();

        /// <summary>
        /// The Server header every response carries (http.server_header), such as kscript or kscript/0.65.3; null, the
        /// default, sends none, so the site doesn't say what answers it.
        /// </summary>
        public string ServerHeader { get; set; }

        /// <summary>serve.https: HTTPS on its own port next to plain HTTP; null for plain HTTP only.</summary>
        public ServeHttps Https { get; set; }

        /// <summary>Headers sent with every response that doesn't set them itself (http.headers).</summary>
        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The headers every response carries unless the response or http.headers sets its own (an empty value in
        /// http.headers sends none): browsers don't guess a file's type, other sites get only this site's origin as
        /// the referrer, and other sites can't show this one in a frame.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> DefaultHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Content-Type-Options"] = "nosniff",
            ["Referrer-Policy"] = "strict-origin-when-cross-origin",
            ["X-Frame-Options"] = "SAMEORIGIN",
        };

        private static readonly Microsoft.Extensions.Primitives.StringValues NoSniff = DefaultHeaders["X-Content-Type-Options"];
        private static readonly Microsoft.Extensions.Primitives.StringValues ReferrerPolicy = DefaultHeaders["Referrer-Policy"];
        private static readonly Microsoft.Extensions.Primitives.StringValues SameOrigin = DefaultHeaders["X-Frame-Options"];

        /// <summary>
        /// Puts <see cref="HeadersFor"/>'s headers on a response without making the map: the defaults, then
        /// http.headers, then the response's own, each one replacing (or, when empty, removing) the one before.
        /// </summary>
        internal void WriteHeaders(PageResult result, Microsoft.AspNetCore.Http.IHeaderDictionary target)
        {
            if (Headers.Count == 0 && !result.HasHeaders)
            {
                // Most responses: only the defaults, put by the server's own setters rather than looked up by name.
                target.XContentTypeOptions = NoSniff;
                target["Referrer-Policy"] = ReferrerPolicy;
                target.XFrameOptions = SameOrigin;
                return;
            }
            const string Policy = "Content-Security-Policy";
            string policy = result.Headers.TryGetValue(Policy, out string own) ? own : Headers.TryGetValue(Policy, out string site) ? site : null;
            bool framing = policy != null && policy.Contains("frame-ancestors", StringComparison.OrdinalIgnoreCase);
            foreach (var h in DefaultHeaders)
                if (!(framing && h.Key == "X-Frame-Options")) Put(h.Key, h.Value);
            foreach (var h in Headers) Put(h.Key, h.Value);
            foreach (var h in result.Headers) Put(h.Key, h.Value);

            void Put(string name, string value)
            {
                if (string.IsNullOrEmpty(value)) target.Remove(name);
                else target[name] = value;
            }
        }

        /// <summary>The headers to send with a response: its own, then http.headers, then <see cref="DefaultHeaders"/>.</summary>
        internal Dictionary<string, string> HeadersFor(PageResult result)
        {
            var written = new Microsoft.AspNetCore.Http.HeaderDictionary();
            WriteHeaders(result, written);
            return written.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The page for addresses the site has nothing at.</summary>
        public const string NotFoundFile = "_404.html";

        /// <summary>The page a visitor sees in production when the site fails (a 500), instead of the plain one.</summary>
        public const string ServerErrorFile = "_500.html";

        /// <summary>
        /// True in the production environment: an error is answered with a plain 500 page, and its message, file and
        /// line go to the server log only.
        /// </summary>
        public bool HideErrorDetails { get; set; }

        /// <summary>True in production: the line logged for each request is queued and written in batches.</summary>
        public bool BatchRequestLog { get; set; }

        /// <summary>The folder of translation files that /fr/... prefixes are checked against.</summary>
        public string LocalesFolder { get; set; } = "locales";

        private bool IsLocalePrefix(string segment)
        {
            if (segment.Length < 2 || segment.Length > 12 || !segment.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_')) return false;
            if (File.Exists(Path.Combine(Root, segment)) || Directory.Exists(Path.Combine(Root, segment))) return false;
            string folder = Path.Combine(Root, LocalesFolder);
            return Directory.Exists(Path.Combine(folder, segment)) || new[] { ".json", ".yaml", ".yml" }.Any(e => File.Exists(Path.Combine(folder, segment + e)));
        }

        /// <summary>kscript.staging.json, config.json, config.staging.json, and any .yaml, .yml or .env file: never served.</summary>
        internal static bool IsConfigFile(string name)
        {
            string ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext == ".yaml" || ext == ".yml" || ext == ".env") return true;
            return ext == ".json" && (name.StartsWith("config.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("kscript.", StringComparison.OrdinalIgnoreCase));
        }

        private static readonly string[] ProjectFileNames = { "Dockerfile", "Makefile", "package.json", "package-lock.json" };
        private static readonly string[] ProjectFileExtensions = { ".sqlite", ".sqlite3", ".db", ".log" };

        /// <summary>
        /// Dockerfile (and Dockerfile.dev), Makefile, package.json, package-lock.json, and any database (.sqlite,
        /// .sqlite3, .db, with their -wal, -shm and -journal files) or .log file: never served from the site folder.
        /// A file meant to be downloaded goes in the public folder (serve.public), which is served as it is.
        /// </summary>
        internal static bool IsProjectFile(string name)
        {
            if (ProjectFileNames.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string suffix in new[] { "-wal", "-shm", "-journal" })
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) name = name[..^suffix.Length];
            return ProjectFileExtensions.Contains(Path.GetExtension(name).ToLowerInvariant());
        }

        /// <summary>
        /// Site-relative folders that are never served, such as the views folder of KScript.Http (views are only
        /// rendered by controllers, with their data).
        /// </summary>
        public HashSet<string> HiddenFolders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Site-relative private files, including the project's default database.</summary>
        public HashSet<string> HiddenFiles { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Whether KScript.Http handles this URL itself, including its middleware.</summary>
        public Func<string, bool> IsRoutedPath { get; set; }

        /// <summary>Renders file pages in the host's request and session context.</summary>
        public Func<PageRoute, ScriptMap, PageResult> RenderPage { get; set; }

        public PageRoute Resolve(string urlPath) => Resolve(urlPath, IsRoutedPath);

        public PageRoute Resolve(string urlPath, Func<string, bool> isRoutedPath) => Contained(Resolve(urlPath, isRoutedPath, localePrefix: true));

        /// <summary>
        /// The route, or not found when its file is a link (or inside a linked folder) that leads out of the site's
        /// folder, or to a part of the site that isn't served (_private, kscript.json, the database).
        /// </summary>
        private PageRoute Contained(PageRoute route)
        {
            if (route.File == null || route.Kind == PageRoute.RouteKind.NotFound) return route;
            string folder = route.Folder ?? Root;
            string real = KScript.Runtime.RealPaths.RelativeInside(Path.Combine(folder, route.File), folder);
            if (real == null) return NotFound();
            if (route.Folder == null && real != route.File.Replace('\\', '/'))
            {
                List<string> segments = real.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (IsHidden(segments, real) || IsProjectFile(segments[^1]) || HiddenExtensions.Contains(Path.GetExtension(real).ToLowerInvariant()))
                    return NotFound();
            }
            return route;
        }

        /// <summary>
        /// False for a path with a backslash or an empty part (<c>/\\host</c>, <c>//host/page</c>). Browsers read both
        /// as the start of another site's address, so such a path never names a page or a route: a link or redirect
        /// built from <c>$request.path</c> can't be made to leave the site.
        /// </summary>
        public static bool IsPlainPath(string path) =>
            path != null && path.IndexOf('\\') < 0 && !path.Contains("//", StringComparison.Ordinal);

        private PageRoute Resolve(string urlPath, Func<string, bool> isRoutedPath, bool localePrefix)
        {
            string path = Uri.UnescapeDataString((urlPath ?? "/").Split('?')[0]);
            if (!IsPlainPath(path)) return NotFound();
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();

            string relative = string.Join("/", segments);
            if (IsHidden(segments, relative)) return NotFound();

            // /fr/about is the about page in French when locales/fr.json (or .yaml, or a locales/fr folder) exists.
            // Only the first part of the path is a locale: /fr/fr/about is not another address of the page.
            if (localePrefix && segments.Count > 0 && IsLocalePrefix(segments[0]))
            {
                PageRoute inner = Resolve("/" + string.Join("/", segments.Skip(1)), isRoutedPath, localePrefix: false);
                return new PageRoute { Kind = inner.Kind, File = inner.File, Params = inner.Params, Folder = inner.Folder, Locale = segments[0] };
            }

            // Stylesheets written in KScript are served compiled (theme.css from theme.ks.css), never as written.
            if (segments.Count > 0 && KScript.Style.Stylesheets.IsStylesheet(segments[^1]))
                return NotFound();
            if (segments.Count > 0 && segments[^1].EndsWith(".css", StringComparison.OrdinalIgnoreCase))
            {
                string rel = string.Join("/", segments);
                string source = rel.Substring(0, rel.Length - 4) + ".ks.css";
                if (!File.Exists(Path.Combine(Root, rel)) && File.Exists(Path.Combine(Root, source)))
                    return new PageRoute { Kind = PageRoute.RouteKind.Stylesheet, File = source };
            }

            // Exact file
            if (segments.Count > 0)
            {
                string rel = string.Join("/", segments);
                string full = Path.Combine(Root, rel);
                // What a project is built and run with, and its databases and logs, are not part of the site.
                if (File.Exists(full) && !IsProjectFile(segments[^1]))
                {
                    string ext = Path.GetExtension(full).ToLowerInvariant();
                    if (HiddenExtensions.Contains(ext)) return NotFound();
                    return CheckPageRoute(new PageRoute { Kind = PageExtensions.Contains(ext) ? PageRoute.RouteKind.Page : PageRoute.RouteKind.Static, File = rel }, relative, isRoutedPath);
                }
                if (PublicFile(rel) is PageRoute file && (isRoutedPath == null || !isRoutedPath("/" + rel))) return file;
            }

            return CheckPageRoute(MatchPage(Root, segments, 0, new ScriptMap()) ?? NotFound(), relative, isRoutedPath);
        }

        /// <summary>A file in the public folder, served as it is, or null.</summary>
        private PageRoute PublicFile(string rel)
        {
            if (PublicRoot == null) return null;
            string full = Path.GetFullPath(Path.Combine(PublicRoot, rel));
            if (!full.StartsWith(Path.GetFullPath(PublicRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
            return File.Exists(full) ? new PageRoute { Kind = PageRoute.RouteKind.Static, File = rel, Folder = PublicRoot } : null;
        }

        private const string WellKnown = ".well-known";

        private bool IsHidden(IReadOnlyList<string> segments, string relative)
        {
            // .well-known (RFC 8615) is the one folder starting with a dot that is served: certificate challenges
            // (/.well-known/acme-challenge/), security.txt and app links live there.
            if (segments.Where((s, i) => !(i == 0 && s == WellKnown)).Any(s => s == ".." || s.StartsWith("_", StringComparison.Ordinal) || s.StartsWith(".", StringComparison.Ordinal)))
                return true;
            if (HiddenFiles.Contains(relative) || HiddenFolders.Any(folder => folder == "." ||
                    relative.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)))
                return true;
            // The project's settings file is not part of the site.
            if (segments.Count > 0 && string.Equals(segments[^1], Projects.ProjectConfig.FileName, StringComparison.OrdinalIgnoreCase))
                return true;
            // Nor are the settings $config reads (kscript.staging.json, config.json), which may hold secrets.
            if (segments.Count > 0 && IsConfigFile(segments[^1]))
                return true;
            // Nor are the packages a project's tools install.
            if (segments.Any(s => s.Equals("node_modules", StringComparison.OrdinalIgnoreCase)))
                return true;
            // Nor are the project's run environments and the providers they use (KScript.Run): how it runs, not what it serves.
            if (segments.Count > 1 && (segments[0].Equals(Projects.RunEnvironments.Folder, StringComparison.OrdinalIgnoreCase)
                    || segments[0].Equals(Projects.ProjectConfig.ProvidersFolder, StringComparison.OrdinalIgnoreCase)))
                return true;
            // Nor are the project's own notes (README.md) and the notes for coding agents (AGENTS.md, CLAUDE.md), with or without .md.
            if (segments.Count == 1 && new[] { "AGENTS", "AGENTS.md", "CLAUDE", "CLAUDE.md", "README", "README.md" }.Contains(segments[0], StringComparer.OrdinalIgnoreCase))
                return true;

            return false;
        }

        /// <summary>Canonical file-backed page patterns, with aliases collapsed and private files excluded.</summary>
        public IEnumerable<(string Path, string File, string[] Parameters)> Pages(Func<string, bool> isRoutedPath)
        {
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return Walk(Root, Array.Empty<string>());

            IEnumerable<(string Path, string File, string[] Parameters)> Walk(string directory, string[] parents)
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*", options)
                    .Where(file => PageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                    .OrderBy(file => Path.GetFileNameWithoutExtension(file).Equals("index", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(file => IsParam(Path.GetFileNameWithoutExtension(file), out _) ? -1 : Array.IndexOf(PageExtensions, Path.GetExtension(file).ToLowerInvariant()))
                    .ThenBy(file => file, StringComparer.Ordinal))
                {
                    string filename = Path.GetFileName(file);
                    string[] parts = parents.Append(filename).ToArray();
                    string relative = string.Join("/", parts);
                    if (IsHidden(parts, relative)) continue;
                    string stem = Path.GetFileNameWithoutExtension(file);
                    parts = stem.Equals("index", StringComparison.OrdinalIgnoreCase) ? parents : parents.Append(stem).ToArray();
                    var names = new List<string>();
                    string[] pattern = parts.Select(part =>
                    {
                        if (!IsParam(part, out string name)) return Uri.EscapeDataString(part);
                        names.Add(name);
                        return "{" + name + "}";
                    }).ToArray();
                    string path = "/" + string.Join("/", pattern);
                    if (names.Count == 0 && (Resolve(path, isRoutedPath) is not { Kind: PageRoute.RouteKind.Page } match || match.File != relative)) continue;
                    string shape = "/" + string.Join("/", parts.Select(part => IsParam(part, out _) ? "{}" : Uri.EscapeDataString(part)));
                    if (seen.Add(shape)) yield return (path, relative, names.ToArray());
                }
                foreach (string child in Directory.EnumerateDirectories(directory, "*", options).OrderBy(dir => dir, StringComparer.Ordinal))
                {
                    string[] parts = parents.Append(Path.GetFileName(child)).ToArray();
                    if (IsHidden(parts, string.Join("/", parts))) continue;
                    foreach (var page in Walk(child, parts)) yield return page;
                }
            }
        }

        private static PageRoute CheckPageRoute(PageRoute page, string relative, Func<string, bool> isRoutedPath)
        {
            if (page.Kind != PageRoute.RouteKind.Page || isRoutedPath == null) return page;
            // A physical page has several URLs. A protected controller owns the page at all of them,
            // including when the legacy /_ks/live endpoint resolves a posted page name.
            string file = "/" + page.File;
            foreach (var (name, value) in page.Params) file = file.Replace("[" + name + "]", value.ToString(), StringComparison.Ordinal);
            string stem = file[..^Path.GetExtension(file).Length];
            string pretty = stem.EndsWith("/index", StringComparison.OrdinalIgnoreCase) ? stem[..^6] : stem;
            var aliases = new[] { "/" + relative, file, stem, pretty.Length == 0 ? "/" : pretty };
            return aliases.Distinct(StringComparer.Ordinal).Any(isRoutedPath) ? NotFound() : page;
        }

        private static PageRoute NotFound() => new PageRoute { Kind = PageRoute.RouteKind.NotFound };

        private PageRoute MatchPage(string dir, List<string> segments, int index, ScriptMap captured)
        {
            if (index == segments.Count)
            {
                foreach (var ext in PageExtensions)
                {
                    string index_ = Path.Combine(dir, "index" + ext);
                    if (File.Exists(index_)) return Page(index_, captured);
                }
                return null;
            }

            string seg = segments[index];
            bool last = index == segments.Count - 1;

            if (last)
            {
                foreach (var ext in PageExtensions)
                {
                    string file = Path.Combine(dir, seg + ext);
                    if (File.Exists(file)) return Page(file, captured);
                }
            }

            string sub = Path.Combine(dir, seg);
            if (Directory.Exists(sub))
            {
                var found = MatchPage(sub, segments, index + 1, captured);
                if (found != null) return found;
            }

            // Dynamic segments: [name].html or a [name] folder.
            if (last)
            {
                foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (IsParam(name, out string param) && PageExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
                        return Page(file, new ScriptMap(captured) { [param] = seg });
                }
            }
            foreach (var folder in Directory.GetDirectories(dir).OrderBy(f => f, StringComparer.Ordinal))
            {
                if (IsParam(Path.GetFileName(folder), out string param))
                {
                    var found = MatchPage(folder, segments, index + 1, new ScriptMap(captured) { [param] = seg });
                    if (found != null) return found;
                }
            }
            return null;
        }

        private static bool IsParam(string name, out string param)
        {
            param = null;
            if (name.Length > 2 && name[0] == '[' && name[^1] == ']')
            {
                param = name.Substring(1, name.Length - 2);
                return true;
            }
            return false;
        }

        private PageRoute Page(string fullPath, ScriptMap captured) => new PageRoute
        {
            Kind = PageRoute.RouteKind.Page,
            File = Path.GetRelativePath(Root, fullPath).Replace('\\', '/'),
            Params = captured,
        };
    }

    /// <summary><c>kscript serve</c>: serves a site folder, rendering KScript pages on each request.</summary>
    public static class PageServer
    {
        public static Task<int> RunAsync(string siteFolder, int port, string host, TextWriter log, CancellationToken stop = default) =>
            RunAsync(new PageSite(siteFolder), port, host, log, handler: null, stop);

        /// <summary>
        /// Serves a site. <paramref name="handler"/> (from KScript.Http) sees each request first; when it returns
        /// null, the request goes to the site's pages and files. <paramref name="onStarted"/> gets the address once the
        /// server is listening.
        /// </summary>
        /// <summary>True to serve with Kestrel rather than <see cref="LeanServer"/>: for tests that compare the two.</summary>
        internal static bool UseKestrel;

        public static Task<int> RunAsync(PageSite site, int port, string host, TextWriter log, Func<HttpRequest, Task<PageResult>> handler, CancellationToken stop = default, Action<string> onStarted = null, string reloadRoot = null) =>
            RunRoutesAsync(site, port, host, log, handler == null ? null : request => new ValueTask<PageResult>(handler(request)), stop, onStarted, reloadRoot);

        public static async Task<int> RunRoutesAsync(PageSite site, int port, string host, TextWriter log, Func<HttpRequest, ValueTask<PageResult>> handler, CancellationToken stop = default, Action<string> onStarted = null, string reloadRoot = null)
        {
            CliOutput cli = log == null ? null : new CliOutput(log);
            // Production writes the per-request lines in batches (see BatchedLog), styled as they would be here.
            using BatchedLog batched = log != null && site.BatchRequestLog
                ? new BatchedLog(log, ReferenceEquals(log, Console.Out) ? Console.OpenStandardOutput() : null) : null;
            CliOutput requests = batched == null ? cli : new CliOutput(batched, cli.Style.Enabled, cli.Width);
            batched?.LayOut(cli.Style.Enabled, cli.Width);

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = site.Root });
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(o => ConfigureListeners(site, port, host, o));
            // kscript serve's own HTTP/1.1 server answers in Kestrel's place (see LeanServer); Kestrel stays for tests
            // that compare the two.
            if (!UseKestrel) builder.Services.AddSingleton<Microsoft.AspNetCore.Hosting.Server.IServer>(new LeanServer(host, port, site.Https));

            var app = builder.Build();
            // WebSocket handshakes (Socket routes in KScript.Http): the request is offered as one, and the route accepts it.
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
            using var reload = reloadRoot == null ? null : new BrowserReload(reloadRoot);
            var types = new FileExtensionContentTypeProvider();

            using var errors = ServerErrors.For(site, log);
            ServeHttps redirect = site.Https?.Redirect == true ? site.Https : null;
            bool supervised = Environment.GetEnvironmentVariable(SiteSupervisor.Variable) is "1" or SiteSupervisor.Restarted;
            using var memory = new ServerMemory(log, supervised ? app.Lifetime.StopApplication : null);
            var pipeline = new RequestPipeline(site, app, handler, types, redirect, reload, errors, log, batched, requests, memory);
            app.Run(pipeline.DispatchAsync);

            string url = host == "localhost" ? $"http://localhost:{port}" : $"http://{host}:{port}";
            string secureUrl = site.Https == null ? null : host == "localhost" ? $"https://localhost:{site.Https.Port}" : $"https://{host}:{site.Https.Port}";
            try
            {
                await app.StartAsync(stop);
                // Only once the port is taken: a server that could not start never says it is serving.
                LogStartup(site, onStarted, cli, url, secureUrl);
                onStarted?.Invoke(url);
                await app.WaitForShutdownAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Stopped (Ctrl+C) while the server was still starting: that is a normal stop, not an error.
            }
            await app.StopAsync();
            return memory.Recycling && !stop.IsCancellationRequested ? ExitCodes.Internal : ExitCodes.Ok;
        }

        // The delegate keeps these services for the lifetime of the server, shared by all requests.
        private sealed class RequestPipeline(PageSite site, WebApplication app, Func<HttpRequest, ValueTask<PageResult>> handler,
            FileExtensionContentTypeProvider types, ServeHttps redirect, BrowserReload reload, ServerErrors errors,
            TextWriter log, BatchedLog batched, CliOutput requests, ServerMemory memory)
        {
            public Task DispatchAsync(HttpContext http)
            {
                // A load balancer's or a container's check that the server is up: answered before anything else.
                if (http.Request.Path.Value == HealthPath)
                    return AnswerHealthAsync(http.Response);
                if (redirect != null && TryRedirect(http, redirect)) return Task.CompletedTask;
                if (!memory.Enter()) return memory.Reject(http);
                return ProcessRequestAsync(http);
            }

            private async Task ProcessRequestAsync(HttpContext http)
            {
                bool serving = true;
                try
                {
                    if (reload != null && await reload.TryHandleAsync(http, app.Lifetime.ApplicationStopping)) return;
                    var liveStream = LiveActionStream.Negotiate(http, site.ServerHeader);
                    string revision = reload?.Revision;
                    var started = DateTime.UtcNow;
                    var timings = KScript.Runtime.Timing.Timings.Recorder;
                    long timedFrom = timings != null ? KScript.Runtime.Timing.TimingRecorder.Now() : 0;
                    PageResult result;
                    // Everything that answers this request stops when its time runs out (http.timeout).
                    using var deadline = RequestDeadline.StartRequest(site.RequestTimeout, http.RequestAborted, site.RequestBudget);
                    // ...and may call only public addresses, unless http.outbound.allow lists the host.
                    KScript.Runtime.OutboundPolicy.Use(site.Outbound);
                    try
                    {
                        // The folder kscript serve started in may have been deleted or recreated since: go back to it.
                        KScript.Runtime.WorkingFolder.CheckNowAndThen();
                        result = (handler != null ? await handler(http.Request) : null) ?? await HandleAsync(site, http.Request, types);
                    }
                    catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (deadline.MemoryExceeded || ServerMemory.OutOfMemory(ex))
                    {
                        await memory.Reject(http, deadline, deadline.OutOfMemory || ServerMemory.OutOfMemory(ex));
                        return;
                    }
                    catch (Exception) when (deadline.Expired)
                    {
                        var late = new PageException(deadline.Message);
                        result = TimedOut(deadline, !site.HideErrorDetails);
                        result.Failure = late;
                        LogFailure(log, http, late);
                    }
                    catch (Exception ex)
                    {
                        result = ErrorPage(ex, !site.HideErrorDetails);
                        LogFailure(log, http, ex);
                    }

                    // Middleware and page rendering can turn a runtime failure into a PageResult.
                    // Never try to render a custom error page under memory pressure.
                    if (deadline.MemoryExceeded || deadline.Allocated > deadline.Budget || ServerMemory.OutOfMemory(result.Failure))
                    {
                        await memory.Reject(http, deadline, deadline.OutOfMemory || ServerMemory.OutOfMemory(result.Failure));
                        return;
                    }

                    // A WebSocket the route accepted: the connection is the socket's now, without the request's time limit.
                    if (result.Takeover != null)
                    {
                        deadline.Dispose();
                        serving = false;
                        memory.Leave();
                        if (requests != null) LogEnded(batched, requests, http.Request, (long)Math.Round((DateTime.UtcNow - started).TotalMilliseconds), 101);
                        try { await result.Takeover(http); }
                        catch (OperationCanceledException) { }
                        return;
                    }

                    result = ValidateResponse(site, log, http, liveStream, result);
                    if (ReportFailure(site, http, errors, liveStream, result))
                    {
                        result = await ServerErrorPageAsync(site, http.Request, log) ?? result;
                        if (deadline.MemoryExceeded)
                        {
                            await memory.Reject(http, deadline, deadline.OutOfMemory);
                            return;
                        }
                    }

                    try
                    {
                        if (liveStream?.Started == true) await liveStream.FinishAsync(result);
                        else await WriteResponseAsync(site, http, result, revision);
                    }
                    catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { return; }

                    // kscript serve --timings: each request is a span of its own, named by its method and path.
                    timings?.Detached(KScript.Runtime.Timing.TimingKind.Request, $"{http.Request.Method} {http.Request.Path}",
                        result.Status.ToString(System.Globalization.CultureInfo.InvariantCulture), timedFrom);

                    LogRequest(http, batched, requests, started, result);
                }
                catch (OutOfMemoryException)
                {
                    await memory.Reject(http, exhausted: true);
                }
                finally { if (serving) memory.Leave(); }
            }
        }

        private static bool TryRedirect(HttpContext http, ServeHttps redirect)
        {
            if (http.Request.IsHttps || http.Request.Path.StartsWithSegments("/.well-known/acme-challenge", StringComparison.Ordinal))
                return false;
            // serve.https.redirect: plain HTTP only points the way to HTTPS, apart from the answers to a
            // certificate authority's challenges, which it asks for over plain HTTP.
            http.Response.StatusCode = 308;
            http.Response.Headers.Location = redirect.RedirectTarget(http.Request.Host.Value, http.Request.PathBase, http.Request.Path, http.Request.QueryString.Value);
            http.Response.ContentLength = 0;
            return true;
        }

        private static void LogFailure(TextWriter log, HttpContext http, Exception ex)
        {
            if (log != null) KScript.Runtime.ErrorReport.Write(log, $"{http.Request.Method} {http.Request.Path} failed.", ex);
        }

        private static PageResult ValidateResponse(PageSite site, TextWriter log, HttpContext http, LiveActionStream liveStream, PageResult result)
        {
            // A status or header the server can't send is the page's mistake: say so, instead of an empty 500.
            if (liveStream?.Started != true && ResponseProblem(result) is string problem)
            {
                var unsendable = new PageException(problem);
                result = ErrorPage(unsendable, !site.HideErrorDetails);
                LogFailure(log, http, unsendable);
            }
            return result;
        }

        private static ValueTask WriteResponseAsync(PageSite site, HttpContext http, PageResult result, string revision)
        {
            if (revision != null) BrowserReload.Inject(result, http.Request, revision);
            http.Response.StatusCode = result.Status;
            if (site.ServerHeader != null) http.Response.Headers.Server = site.ServerHeader;
            site.WriteHeaders(result, http.Response.Headers);
            if (result.HasCookies)
                foreach (string cookie in result.Cookies) http.Response.Headers.Append("Set-Cookie", cookie);
            if (result.Status == 304 || (result.Status >= 300 && result.Status < 400 && result.Body.Length == 0 && result.BodyBytes == null))
                return default;

            http.Response.ContentType = result.ContentType;
            if (result.FilePath != null) return new ValueTask(http.Response.SendFileAsync(result.FilePath));
            if (result.BodyBytes is byte[] bytes) return http.Response.Body.WriteAsync(bytes, http.RequestAborted);
            return new ValueTask(WriteTextAsync(http.Response, result.Body));
        }

        private static void ConfigureListeners(PageSite site, int port, string host, Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions o)
        {
            o.AddServerHeader = false;
            if (host == "localhost") o.ListenLocalhost(port);
            else o.Listen(IPAddress.Parse(host == "*" ? "0.0.0.0" : host), port);
            if (site.Https is ServeHttps https)
            {
                // The same certificate, chain and ALPN as the lean server's, for tests that compare the two.
                void Tls(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen)
                {
                    listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                    listen.UseHttps(new Microsoft.AspNetCore.Server.Kestrel.Https.TlsHandshakeCallbackOptions
                    {
                        OnConnection = _ => ValueTask.FromResult(https.Certificates.Options),
                    });
                }
                if (host == "localhost") o.ListenLocalhost(https.Port, Tls);
                else o.Listen(IPAddress.Parse(host == "*" ? "0.0.0.0" : host), https.Port, Tls);
            }
        }

        private static bool ReportFailure(PageSite site, HttpContext http, ServerErrors errors, LiveActionStream liveStream, PageResult result)
        {
            if (result.Failure == null) return false;
            // The log providers hear about it (a webhook, Sentry, mail), away from this request.
            errors?.Report(result.Failure, http.Request.Method, http.Request.Path.Value, result.Status);
            // In production a page that failed shows the site's own _500.html, when it has one.
            return site.HideErrorDetails && result.Status == 500 && liveStream?.Started != true
                && result.ContentType.StartsWith("text/html", StringComparison.Ordinal);
        }

        private static void LogRequest(HttpContext http, BatchedLog batched, CliOutput requests, DateTime started, PageResult result)
        {
            if (requests != null)
            {
                long took = (long)Math.Round((DateTime.UtcNow - started).TotalMilliseconds);
                LogEnded(batched, requests, http.Request, took, result.Status);
            }
        }

        private static void LogStartup(PageSite site, Action<string> onStarted, CliOutput cli, string url, string secureUrl)
        {
            if (onStarted == null && cli != null)
            {
                cli.NewLine();
                cli.Info(secureUrl == null ? $"Serving [{site.Root}] on [{url}]." : $"Serving [{site.Root}] on [{url}] and [{secureUrl}].");
                if (site.Https is ServeHttps https)
                    cli.Comment(https.Certificates.Development
                        ? "  HTTPS uses a development certificate for localhost: browsers warn about it until you trust it, or name your own with serve.https.cert."
                        : https.Certificates.Waiting
                        ? $"  HTTPS waits for a provider to write {https.Certificates.CertFile}; a stand-in certificate answers until then."
                        : $"  HTTPS certificate: {HttpsCertificates.Describe(https.Certificates.Certificate)}{(https.Redirect ? "; plain HTTP redirects to it" : string.Empty)}.");
                cli.NewLine();
                cli.Comment("  Press Ctrl+C to stop the server");
                cli.NewLine();
            }
        }

        /// <summary>
        /// A request's address for the server log: a control character a request put in it (%1B, a line break) is
        /// shown as its code, so a request can't write colours, cursor moves or made-up lines into the log.
        /// </summary>
        /// <summary>The time of day as the request log shows it (HH:mm:ss), formatted once a second rather than for every line.</summary>
        private static class LogClock
        {
            private sealed record Stamp(long Second, string Text);

            private static Stamp last = new Stamp(-1, string.Empty);

            public static string Now()
            {
                // The second by UTC, so the local time (a time zone lookup) is worked out only when it changes.
                long second = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;
                Stamp seen = Volatile.Read(ref last);
                if (seen.Second == second) return seen.Text;
                var made = new Stamp(second, DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
                Volatile.Write(ref last, made);
                return made.Text;
            }
        }

        [ThreadStatic] private static StringBuilder logLine;

        /// <summary>
        /// As artisan serve: the time, the request, dots, then how long it took and the status, laid out as
        /// <see cref="CliOutput.TwoColumn"/> lays out a line, but built in one go: every request writes one.
        /// </summary>
        internal static void LogRequest(CliOutput requests, string method, string target, long took, int status, string time = null)
        {
            StringBuilder line = logLine ??= new StringBuilder(160);
            line.Clear();
            AppendRequestLine(line, requests.Style.Enabled, requests.Width, time ?? LogClock.Now(), method, target, took, status);
            string text = line.ToString();
            if (line.Capacity > 1024) logLine = null;
            requests.Line(text);
        }

        /// <summary>One request's log line (see <see cref="LogRequest"/>), without the line break, added to <paramref name="line"/>.</summary>
        internal static void AppendRequestLine(StringBuilder line, bool styled, int width, string time, string method, string target, long took, int status)
        {
            string code = status >= 500 ? "1;31" : status >= 400 ? "1;33" : status >= 300 ? "36" : "32";
            int tookDigits = Digits(took), statusDigits = Digits(status);
            int left = time.Length + 1 + method.Length + 1 + target.Length;
            int right = 2 + tookDigits + 2 + 1 + statusDigits;
            int dots = Math.Max(2, width - 4 - left - right - 1);

            line.Append("  ");
            Styled(line, styled, "90").Append(time);
            Unstyled(line, styled).Append(' ').Append(method).Append(' ').Append(target).Append(' ');
            Styled(line, styled, "90").Append('.', dots);
            Unstyled(line, styled).Append(' ');
            Styled(line, styled, "90").Append("~ ").Append(took).Append("ms");
            Unstyled(line, styled).Append(' ');
            Styled(line, styled, code).Append(status);
            Unstyled(line, styled);

            static StringBuilder Styled(StringBuilder sb, bool styled, string code) =>
                styled ? sb.Append("\u001b[").Append(code).Append('m') : sb;

            static StringBuilder Unstyled(StringBuilder sb, bool styled) => styled ? sb.Append("\u001b[0m") : sb;

            static int Digits(long number)
            {
                int digits = number < 0 ? 2 : 1;
                for (long rest = Math.Abs(number) / 10; rest > 0; rest /= 10) digits++;
                return digits;
            }
        }

        /// <summary>
        /// Logs a request that has ended: queued as it is when the log is batched, so the line is made with the next
        /// batch rather than by the thread answering requests; written at once otherwise.
        /// </summary>
        private static void LogEnded(BatchedLog batched, CliOutput requests, HttpRequest request, long took, int status)
        {
            if (batched != null)
            {
                // As the path is written in a URL (percent-encoded), as `Path + QueryString` gives it: a decoded path could
                // put spaces or direction marks from the URL into the log and make a line look like something else.
                batched.Request(LogClock.Now(), request.Method, request.Path.ToUriComponent(), request.QueryString.ToUriComponent(), took, status);
                return;
            }
            LogRequest(requests, request.Method, LogText(request.Path + request.QueryString), took, status);
        }

        public static string LogText(string text)
        {
            bool control = false;
            foreach (char c in text) control |= char.IsControl(c);
            if (!control) return text;
            var sb = new StringBuilder(text.Length + 8);
            foreach (char c in text)
            {
                if (char.IsControl(c)) sb.Append("%").Append(((int)c).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>The 503 for a request that ran out of time: the reason in development, a plain message in production.</summary>
        internal static PageResult TimedOut(KScript.Runtime.RequestDeadline deadline, bool details)
        {
            PageResult page = ErrorPage(new PageException(deadline.Message), details);
            page.Status = 503;
            page.Headers["Retry-After"] = "5";
            return page;
        }

        /// <summary>Handles one request. Separate from Kestrel so it can be tested directly.</summary>
        /// <summary>
        /// A file as it is, with Last-Modified and an ETag from its size and time, so a browser asks
        /// "has it changed?" and gets 304 Not Modified with no body when it hasn't.
        /// </summary>
        internal static PageResult StaticFile(HttpRequest request, string full, string contentType)
        {
            var info = new FileInfo(full);
            DateTimeOffset modified = new DateTimeOffset(info.LastWriteTimeUtc.Ticks - info.LastWriteTimeUtc.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            string tag = $"\"{info.Length:x}-{modified.ToUnixTimeSeconds():x}\"";
            var result = new PageResult { ContentType = contentType, FilePath = full };
            result.Headers["Last-Modified"] = modified.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            result.Headers["ETag"] = tag;
            string match = request.Headers.IfNoneMatch.ToString();
            bool unchanged = match.Length > 0
                ? match.Split(',').Any(t => t.Trim() == "*" || t.Trim().TrimStart('W', '/') == tag)
                : DateTimeOffset.TryParse(request.Headers.IfModifiedSince.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out DateTimeOffset since) && modified <= since;
            if (unchanged && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
            {
                result.Status = 304;
                result.FilePath = null;
            }
            return result;
        }

        public static async Task<PageResult> HandleAsync(PageSite site, HttpRequest request, FileExtensionContentTypeProvider types = null)
        {
            types ??= new FileExtensionContentTypeProvider();

            if (request.Path.Value == "/_ks/live.js")
                return new PageResult { ContentType = "text/javascript; charset=utf-8", Body = PageLive.Script };

            if (request.Path.Value == "/_ks/live")
            {
                if (!HttpMethods.IsPost(request.Method)) return new PageResult { Status = 405, Body = "POST only" };
                // HttpServer signs every file and controller page for its original URL.
                if (site.RenderPage != null) return new PageResult { Status = 409, Body = "Reload the page to continue." };
                var (built, error) = await ReadRouteRequestAsync(request, live: true, site.UploadLimit, site.BodyLimit);
                if (error != null) return error;
                return HandleLive(site, (string)built["body"], built);
            }

            var route = site.Resolve(request.Path.Value);
            bool live = site.RenderPage != null && IsLiveRequest(request);
            // The not-found page can hold live blocks too (a search box in its layout): they post back to the
            // missing address, which renders the same page again.
            bool hostedNotFound = route.Kind == PageRoute.RouteKind.NotFound && site.RenderPage != null &&
                File.Exists(Path.Combine(site.Root, PageSite.NotFoundFile));
            if (live && route.Kind != PageRoute.RouteKind.Page && !hostedNotFound) return new PageResult { Status = 409 };

            switch (route.Kind)
            {
                case PageRoute.RouteKind.Static:
                    {
                        string full = Path.Combine(route.Folder ?? site.Root, route.File);
                        if (!types.TryGetContentType(full, out string contentType)) contentType = "application/octet-stream";
                        return StaticFile(request, full, contentType);
                    }

                case PageRoute.RouteKind.Stylesheet:
                    return RenderStylesheet(site, route);

                case PageRoute.RouteKind.Page:
                    {
                        var (built, error) = await ReadRouteRequestAsync(request, live, site.UploadLimit, site.BodyLimit);
                        if (error != null) return error;
                        if (route.Locale != null) built[RequestFields.Locale.Name] = route.Locale;
                        PageResult rendered = site.RenderPage == null
                            ? PageRenderer.RenderFile(new PageContext(site.Root, built) { StartupConfig = site.StartupConfig }, route.File, route.Params)
                            : site.RenderPage(route, built);
                        // A page that started a session (KScript.Auth's @csrf_field(), say) sends its cookie.
                        if (KScript.Runtime.RequestHooks.FinishIfAny(built) is { Count: > 0 } cookies) rendered.Cookies.AddRange(cookies);
                        return rendered;
                    }

                default:
                    {
                        string notFound = Path.Combine(site.Root, PageSite.NotFoundFile);
                        if (File.Exists(notFound))
                        {
                            var (built, error) = await ReadRouteRequestAsync(request, live, site.UploadLimit, site.BodyLimit);
                            if (error != null) return error;
                            return RenderNotFound(site, built, live);
                        }
                        return new PageResult { Status = 404, Body = $"<!doctype html><title>Not found</title><h1>Not found</h1><p>{KScript.Runtime.Values.HtmlEscape(request.Path.Value)}</p>" };
                    }
            }
        }

        private static PageResult RenderStylesheet(PageSite site, PageRoute route)
        {
            try
            {
                string css = KScript.Style.Stylesheets.Compile(Path.Combine(site.Root, route.File), null, h =>
                {
                    h.FileRoot = site.Root;
                    h.FileRootName = "the site folder";
                    h.CanWriteFiles = false;
                });
                return new PageResult { ContentType = "text/css; charset=utf-8", Body = css };
            }
            catch (KScript.Runtime.KScriptException ex)
            {
                // The browser ignores a broken stylesheet, so the error goes into it as a comment too.
                if (site.HideErrorDetails) throw;
                return new PageResult { Status = 500, ContentType = "text/css; charset=utf-8", Body = $"/* {KScript.Runtime.ErrorReport.Format(ex).Replace("*/", "* /")} */" };
            }
        }

        private static PageResult RenderNotFound(PageSite site, ScriptMap built, bool live)
        {
            if (site.RenderPage == null)
            {
                var ctx = new PageContext(site.Root, built) { StartupConfig = site.StartupConfig };
                var page = PageRenderer.RenderFile(ctx, PageSite.NotFoundFile);
                page.Status = 404;
                return page;
            }
            PageResult rendered = site.RenderPage(new PageRoute { Kind = PageRoute.RouteKind.Page, File = PageSite.NotFoundFile }, built);
            // The page itself is a 404. A live block's redraw (or its "expired" answer) keeps its own status.
            if (!live && rendered.Status == 200) rendered.Status = 404;
            if (KScript.Runtime.RequestHooks.FinishIfAny(built) is { Count: > 0 } cookies) rendered.Cookies.AddRange(cookies);
            return rendered;
        }



        /// <summary>Re-renders one &lt;live&gt; block after a browser event.</summary>
        public static PageResult HandleLive(PageSite site, string json, ScriptMap request)
        {
            string page;
            LiveEvent ev;
            try
            {
                (page, ev) = PageLive.ParseRequest(json);
            }
            catch (LiveExpiredException ex)
            {
                return new PageResult { Status = 409, ContentType = "text/plain; charset=utf-8", Body = ex.Message };
            }

            // Rebuild the page URL and query; the scheme comes from the HTTP request.
            var uri = new Uri(new Uri("http://localhost"), page);
            request[RequestFields.Path.Name] = uri.AbsolutePath;
            request[RequestFields.Url.Name] = uri.PathAndQuery;
            request[RequestFields.Query.Name] = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)
                .ToScriptMap(q => q.Key, q => (object)q.Value.ToString());

            var route = site.Resolve(uri.AbsolutePath);
            if (route.Kind != PageRoute.RouteKind.Page) return new PageResult { Status = 404, Body = "Page not found." };
            if (route.Locale != null) request[RequestFields.Locale.Name] = route.Locale;

            var ctx = new PageContext(site.Root, request) { Live = ev, StartupConfig = site.StartupConfig };
            try
            {
                return PageRenderer.RenderFile(ctx, route.File, route.Params);
            }
            catch (LiveExpiredException ex)
            {
                return new PageResult { Status = 409, ContentType = "text/plain; charset=utf-8", Body = ex.Message };
            }
            catch (PageException ex)
            {
                return new PageResult { Status = 500, ContentType = "text/plain; charset=utf-8", Body = site.HideErrorDetails ? HiddenErrorMessage : KScript.Runtime.ErrorReport.Format(ex), Failure = ex };
            }
        }

        /// <summary>The <c>$request</c> map a page sees.</summary>
        public static async Task<ScriptMap> BuildRequestAsync(HttpRequest request) =>
            await BuildRequestAsync(request, null, DefaultUploadLimit, DefaultBodyLimit);

        public const int MaxLiveBodyBytes = 1024 * 1024;

        /// <summary>The most bytes of files one request may upload unless http.upload_limit says otherwise.</summary>
        public const long DefaultUploadLimit = 8 * 1024 * 1024;

        /// <summary>
        /// The most bytes a body without files (a form post, JSON, plain text) may be unless http.body_limit says
        /// otherwise. The whole body is held in memory as $request.body, so a few large ones at once would fill it.
        /// </summary>
        public const long DefaultBodyLimit = 1024 * 1024;
        public const string LiveFilesKey = "__kscriptLiveFiles";

        public static bool IsLiveRequest(HttpRequest request) => HttpMethods.IsPost(request.Method) && request.Headers.ContainsKey("X-KScript-Live");

        /// <summary>
        /// What stops a response being sent, or null: a status that isn't an HTTP status, or a header value with a line
        /// break, a control character or (anywhere but Location) a character outside ASCII. A Location with such
        /// characters is sent percent-encoded, as browsers expect.
        /// </summary>
        /// <summary>
        /// Sends text as UTF-8 with its length up front (so the response isn't chunked), encoded straight into the
        /// server's output buffer rather than into a byte array first.
        /// </summary>
        internal static Task WriteTextAsync(HttpResponse response, string text)
        {
            if (string.IsNullOrEmpty(text)) return Task.CompletedTask;
            // Most responses fit in a single write. Convert and check for ASCII in
            // one pass. On non-ASCII input nothing is committed before the UTF-8 path.
            if (response.ContentLength == null && text.Length <= 16 * 1024)
            {
                var writer = response.BodyWriter;
                if (System.Text.Ascii.FromUtf16(text, writer.GetSpan(text.Length), out int written) == OperationStatus.Done)
                {
                    response.ContentLength = written;
                    writer.Advance(written);
                    return writer.FlushAsync().AsTask();
                }
                writer.Advance(0);
            }
            else if (response.ContentLength == null && System.Text.Ascii.IsValid(text))
            {
                // Most pages are all ASCII: one byte a character, copied across a piece at a time, with no count first.
                response.ContentLength = text.Length;
                var writer = response.BodyWriter;
                for (int from = 0; from < text.Length;)
                {
                    Span<byte> span = writer.GetSpan(Math.Min(text.Length - from, 16 * 1024));
                    int take = Math.Min(span.Length, text.Length - from);
                    System.Text.Ascii.FromUtf16(text.AsSpan(from, take), span, out int written);
                    writer.Advance(written);
                    from += written;
                }
                return writer.FlushAsync().AsTask();
            }
            response.ContentLength ??= Encoding.UTF8.GetByteCount(text);
            Encoding.UTF8.GetBytes(text.AsSpan(), response.BodyWriter);
            return response.BodyWriter.FlushAsync().AsTask();
        }

        internal static string ResponseProblem(PageResult result)
        {
            if (result.Status < 100 || result.Status > 999)
                return $"{result.Status} isn't an HTTP status. Use a status from 100 to 999, such as 200, 302 or 404.";
            if (result.HasHeaders)
            {
                if (result.Headers.TryGetValue("Location", out string location) && location != null && !location.Any(char.IsControl))
                    result.Headers["Location"] = EncodeNonAscii(location);
                foreach (var header in result.Headers)
                    if (HeaderProblem(header.Key, header.Value) is string problem) return problem;
            }
            if (HeaderProblem("Content-Type", result.ContentType) is string type) return type;
            if (result.HasCookies)
                foreach (string cookie in result.Cookies)
                    if (HeaderProblem("Set-Cookie", cookie) is string problem) return problem;
            return null;
        }

        // Written as loops: this runs for every response.
        private static string HeaderProblem(string name, string value)
        {
            bool badName = name.Length == 0;
            foreach (char c in name) badName |= c <= ' ' || c > '~' || c == ':';
            if (badName) return $"'{name}' can't be the name of a response header. Use letters, digits and hyphens.";
            if (value == null) return null;
            bool control = false, wide = false;
            foreach (char c in value)
            {
                control |= char.IsControl(c);
                wide |= c > '~';
            }
            if (control) return $"The {name} response header has a line break or control character in its value, which HTTP doesn't allow.";
            if (wide) return $"The {name} response header has a character outside ASCII in its value, which HTTP doesn't allow. Encode the value first, for example with ->url_encode().";
            return null;
        }

        private static string EncodeNonAscii(string text)
        {
            // A backslash too: browsers read /\\host as //host, another site.
            if (text.All(c => c is > ' ' and <= '~' and not '\\')) return text;
            var sb = new StringBuilder(text.Length + 16);
            foreach (byte b in Encoding.UTF8.GetBytes(text))
            {
                if (b is > (byte)' ' and <= (byte)'~' and not (byte)'\\') sb.Append((char)b);
                else sb.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static Task<(ScriptMap Request, PageResult Error)> ReadPageRequestAsync(HttpRequest request, bool live, long uploadLimit = DefaultUploadLimit, long bodyLimit = DefaultBodyLimit) =>
            ReadRouteRequestAsync(request, live, uploadLimit, bodyLimit).AsTask();

        public static async ValueTask<(ScriptMap Request, PageResult Error)> ReadRouteRequestAsync(HttpRequest request, bool live, long uploadLimit = DefaultUploadLimit, long bodyLimit = DefaultBodyLimit)
        {
            try
            {
                if (live) return await ReadLiveRequestAsync(request, uploadLimit, bodyLimit);
                return (await BuildRequestAsync(request, null, uploadLimit, bodyLimit), null);
            }
            catch (Exception ex) when (BodyProblem(ex) is int status)
            {
                return (null, BodyError(status));
            }
        }

        /// <summary>
        /// The status for a request whose body could not be read (too large, too many fields, cut short or not what
        /// its Content-Type says), or null for any other error. These are the client's mistakes, not the site's.
        /// </summary>
        internal static int? BodyProblem(Exception ex) => ex switch
        {
            BadHttpRequestException bad => bad.StatusCode,
            InvalidDataException data => data.Message.Contains("limit", StringComparison.OrdinalIgnoreCase) ? 413 : 400,
            IOException => 400,
            _ => null,
        };

        public static string BodyErrorMessage(int status) =>
            status == 413 ? "The request is too large." : "The request body could not be read.";

        internal static PageResult BodyError(int status)
        {
            string reason = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status);
            string message = BodyErrorMessage(status);
            return new PageResult
            {
                Status = status,
                Body = $"<!doctype html><meta charset=\"utf-8\"><title>{status} {reason}</title><h1>{status} {reason}</h1><p>{message}</p>",
            };
        }

        private static async Task<(ScriptMap Request, PageResult Error)> ReadLiveRequestAsync(HttpRequest request, long uploadLimit, long bodyLimit)
        {
            if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var type))
                return (null, new PageResult { Status = 415 });
            if (string.Equals(type.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
                return await ReadLiveUploadAsync(request, uploadLimit);
            if (!string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return (null, new PageResult { Status = 415 });
            if (request.ContentLength > MaxLiveBodyBytes) return (null, new PageResult { Status = 413 });

            // Content-Length is optional for HTTP/2 and chunked requests. Bound the bytes before decoding.
            using var bytes = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, request.HttpContext.RequestAborted)) > 0)
            {
                if (bytes.Length + read > MaxLiveBodyBytes) return (null, new PageResult { Status = 413 });
                bytes.Write(buffer, 0, read);
            }
            string body = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
            return (await BuildRequestAsync(request, body, uploadLimit, bodyLimit), null);
        }

        /// <summary>
        /// The text of a body that carries no files, read only as far as <paramref name="limit"/> bytes: a longer one
        /// is refused (413) before it is held in memory.
        /// </summary>
        private static async Task<string> ReadBodyAsync(HttpRequest request, long limit)
        {
            if (request.ContentLength > limit) throw new BadHttpRequestException("The request is too large.", 413);
            var max = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (max != null && !max.IsReadOnly && (max.MaxRequestBodySize == null || max.MaxRequestBodySize > limit))
                max.MaxRequestBodySize = limit;

            // Content-Length is optional for HTTP/2 and chunked requests, so the bytes are counted as they arrive.
            // Leave one byte for the final EOF read even for exact bucket sizes.
            // Always enforce the actual byte count, including a wrong length.
            int initial = request.ContentLength is long length && length is >= 0 and < 8192 ? (int)length + 1 : 8192;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(initial);
            try
            {
                int used = 0;
                while (used < buffer.Length)
                {
                    int read = await request.Body.ReadAsync(buffer.AsMemory(used), request.HttpContext.RequestAborted);
                    if (read == 0)
                    {
                        MemoryGuard.Before((long)used * sizeof(char));
                        // Keep StreamReader's BOM detection for UTF-8, UTF-16 and UTF-32.
                        if (used == 0 || buffer[0] is not (0 or 0xEF or 0xFE or 0xFF))
                            return Encoding.UTF8.GetString(buffer, 0, used);
                        using var small = new StreamReader(new MemoryStream(buffer, 0, used), Encoding.UTF8);
                        return small.ReadToEnd();
                    }
                    used += read;
                    if (used > limit) throw new BadHttpRequestException("The request is too large.", 413);
                }

                using var bytes = new MemoryStream();
                bytes.Write(buffer, 0, used);
                int count;
                while ((count = await request.Body.ReadAsync(buffer, request.HttpContext.RequestAborted)) > 0)
                {
                    if (bytes.Length + count > limit) throw new BadHttpRequestException("The request is too large.", 413);
                    if (bytes.Length + count > bytes.Capacity) MemoryGuard.Before(Math.Max(2L * bytes.Capacity, bytes.Length + count));
                    bytes.Write(buffer, 0, count);
                }
                MemoryGuard.Before(bytes.Length * sizeof(char));
                bytes.Position = 0;
                using var reader = new StreamReader(bytes, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        /// <summary>Caps the bytes Kestrel accepts for a multipart body: the files, the other fields and some room for the parts' headers.</summary>
        private static long CapMultipartBody(HttpRequest request, long uploadLimit)
        {
            long wireLimit = uploadLimit + MaxLiveBodyBytes + 64 * 1024;
            var max = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (max != null && !max.IsReadOnly && (max.MaxRequestBodySize == null || max.MaxRequestBodySize > wireLimit))
                max.MaxRequestBodySize = wireLimit;
            return wireLimit;
        }

        /// <summary>
        /// A multipart body's files, by input name: a list of <c>{ name, type, size, bytes }</c> for each, where bytes
        /// is base64. Live uploads ($event.files) and ordinary form posts ($request.files) share this shape. Null when
        /// a file has no input name.
        /// </summary>
        private static async Task<ScriptMap> ReadFilesAsync(HttpRequest request, IFormCollection form)
        {
            var files = new ScriptMap(StringComparer.Ordinal);
            foreach (IFormFile file in form.Files)
            {
                if (string.IsNullOrEmpty(file.Name)) return null;
                // A file input left empty still sends a part with no name and no bytes: it isn't an upload.
                if (file.Length == 0 && string.IsNullOrEmpty(file.FileName)) continue;
                MemoryGuard.Before(file.Length);
                var bytes = new byte[(int)file.Length];
                using (Stream content = file.OpenReadStream())
                    await content.ReadExactlyAsync(bytes, request.HttpContext.RequestAborted);
                if (!files.TryGetValue(file.Name, out object entries)) files[file.Name] = entries = new List<object>();
                ((List<object>)entries).Add(UploadEntry(Path.GetFileName(file.FileName.Replace('\\', '/')), file.ContentType, bytes));
            }
            return files;
        }

        /// <summary>One uploaded file as scripts see it.</summary>
        public static ScriptMap UploadEntry(string name, string type, byte[] bytes) => new ScriptMap
        {
            ["name"] = name,
            ["type"] = string.IsNullOrEmpty(type) ? "application/octet-stream" : type,
            ["size"] = (double)bytes.Length,
            ["bytes"] = KScript.Runtime.Base64Type.EncodeBytes(bytes),
        };

        private static async Task<(ScriptMap Request, PageResult Error)> ReadLiveUploadAsync(HttpRequest request, long uploadLimit)
        {
            long wireLimit = CapMultipartBody(request, uploadLimit);
            if (request.ContentLength > wireLimit) return (null, new PageResult { Status = 413 });

            IFormCollection form;
            try
            {
                form = await new FormFeature(request, new FormOptions
                {
                    MultipartBodyLengthLimit = uploadLimit,
                    ValueCountLimit = 17,
                    ValueLengthLimit = MaxLiveBodyBytes,
                }).ReadFormAsync(request.HttpContext.RequestAborted);
            }
            catch (Exception ex) when (BodyProblem(ex) is int status)
            {
                return (null, new PageResult { Status = status });
            }

            if (form.Count != 1 || !form.TryGetValue("state", out var parts) || parts.Count != 1 || form.Files.Count == 0)
                return (null, new PageResult { Status = 400 });
            string body = parts[0] ?? string.Empty;
            if (Encoding.UTF8.GetByteCount(body) > MaxLiveBodyBytes || form.Files.Sum(file => file.Length) > uploadLimit)
                return (null, new PageResult { Status = 413 });

            var files = await ReadFilesAsync(request, form);
            if (files == null) return (null, new PageResult { Status = 400 });
            var result = await BuildRequestAsync(request, body, uploadLimit, DefaultBodyLimit);
            result[LiveFilesKey] = files;
            return (result, null);
        }

        // LeanServer reuses its headers. Snapshot immutable strings now, and defer the lower-case
        // lookups and mutable map until the request actually needs them.
        private sealed class HeaderSnapshot : ScriptMap.DeferredMap
        {
            private readonly string[] pairs;
            private int used;

            internal HeaderSnapshot(IHeaderDictionary source)
            {
                pairs = new string[source.Count * 2];
                if (source is LeanHeaders lean)
                {
                    foreach (var h in lean) Add(h.Key, h.Value.ToString());
                }
                else
                {
                    foreach (var h in source) Add(h.Key, h.Value.ToString());
                }
            }

            private void Add(string name, string value)
            {
                pairs[used++] = name;
                pairs[used++] = value;
            }

            internal override object ReadField(string name)
            {
                // Match the materialized map's lower-case keys and last-write wins.
                for (int i = used - 2; i >= 0; i -= 2)
                    if (string.Equals(pairs[i], name, StringComparison.OrdinalIgnoreCase)
                        && LowerHeaderName(pairs[i]) == name) return pairs[i + 1];
                return null;
            }

            internal override ScriptMap Materialize()
            {
                var headers = new ScriptMap(used / 2);
                for (int i = 0; i < used; i += 2) headers[LowerHeaderName(pairs[i])] = pairs[i + 1];
                return headers;
            }
        }

        private static ValueTask<ScriptMap> BuildRequestAsync(HttpRequest request, string readBody, long uploadLimit, long bodyLimit)
        {
            // A request with no query string or cookies doesn't make the server parse them.
            var query = request.QueryString.HasValue ? request.Query.ToScriptMap(q => q.Key, q => RequestValue(q.Value)) : null;
            var source = request.Headers;
            var headers = source.Count == 0 ? ScriptMap.EmptyMap : new HeaderSnapshot(source);
            var cookies = source.Cookie.Count == 0 ? null : request.Cookies.ToScriptMap(c => c.Key, c => (object)c.Value);

            // Only enter the body reader for forms or a possible body, regardless of HTTP method.
            if (readBody == null)
            {
                bool formContent = !string.IsNullOrEmpty(request.ContentType) && request.HasFormContentType;
                if (formContent || request.ContentLength > 0 || source.ContainsKey("Transfer-Encoding") ||
                    request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
                    return ReadWithBodyAsync(request, query, headers, cookies, formContent, uploadLimit, bodyLimit);
            }
            return ValueTask.FromResult(BuildRequest(request, query, headers, cookies, null, null, readBody ?? string.Empty));
        }

        private static async ValueTask<ScriptMap> ReadWithBodyAsync(HttpRequest request, ScriptMap query, ScriptMap.DeferredValue headers,
            ScriptMap cookies, bool formContent, long uploadLimit, long bodyLimit)
        {
            if (formContent && !IsUrlEncodedForm(request))
            {
                // A multipart post: text fields go to $request.form and files to $request.files, within http.upload_limit.
                long wireLimit = CapMultipartBody(request, uploadLimit);
                if (request.ContentLength > wireLimit) throw new BadHttpRequestException("The request is too large.", 413);
                var f = await new FormFeature(request, new FormOptions
                {
                    MultipartBodyLengthLimit = wireLimit,
                    ValueLengthLimit = MaxLiveBodyBytes,
                }).ReadFormAsync(request.HttpContext.RequestAborted);
                var form = new ScriptMap(f.Count);
                foreach (var kv in f) form[kv.Key] = RequestValue(kv.Value);
                if (f.Files.Sum(file => file.Length) > uploadLimit) throw new BadHttpRequestException("The request is too large.", 413);
                var files = await ReadFilesAsync(request, f) ?? throw new BadHttpRequestException("A file has no input name.", 400);
                return BuildRequest(request, query, headers, cookies, form, files, string.Empty);
            }

            // An ordinary form post keeps both the original text and the fields read from it.
            string body = await ReadBodyAsync(request, bodyLimit);
            return BuildRequest(request, query, headers, cookies, formContent ? UrlEncodedForm(body) : null, null, body);
        }

        private static ScriptMap BuildRequest(HttpRequest request, ScriptMap query, ScriptMap.DeferredValue headers, ScriptMap cookies,
            ScriptMap form, ScriptMap files, string body)
        {
            string path = request.Path.Value ?? "/";
            var queryString = request.QueryString;
            object[] fields = new object[RequestNames.Length];
            fields[0] = request.Method;
            fields[1] = request.Scheme;
            fields[2] = path;
            fields[3] = queryString.HasValue ? path + queryString.Value : path;
            fields[4] = (object)query ?? ScriptMap.EmptyMap;
            fields[5] = (object)form ?? ScriptMap.EmptyMap;
            fields[6] = (object)files ?? ScriptMap.EmptyMap;
            fields[7] = headers;
            fields[8] = (object)cookies ?? ScriptMap.EmptyMap;
            fields[9] = body;
            fields[10] = ScriptMap.EmptyMap;
            var built = ScriptMap.WithSharedNames(RequestNames, fields, RequestFieldCount, deferredValues: true);
            // Only a live POST can negotiate a stream. Accessing Items creates it on demand.
            if (IsLiveRequest(request)) LiveActionStream.Bind(request, built);
            return built;
        }

        /// <summary>
        /// The names of the request map's fields, shared by every request: the ones made here, then route_info, then
        /// the ones the route server adds in this order (ip, has_valid_signature, json, input, route), so adding them
        /// writes into room already made. A request whose fields come in another order just takes its own copy.
        /// </summary>
        private static readonly string[] RequestNames =
        {
            RequestFields.Method.Name, RequestFields.Scheme.Name, RequestFields.Path.Name, RequestFields.Url.Name,
            RequestFields.Query.Name, RequestFields.Form.Name, RequestFields.Files.Name, RequestFields.Headers.Name,
            RequestFields.Cookies.Name, RequestFields.Body.Name, RequestFields.Params.Name, RequestFields.RouteInfo.Name,
            "ip", "has_valid_signature", "json", "input", "route",
        };

        private const int RequestFieldCount = 12;

        // Header names as $request.headers keys them, lower case. The usual names come up on every request, so each
        // is lowered once; a name the cache hasn't room for is lowered each time.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> LowerNames = new(StringComparer.Ordinal);

        private static string LowerHeaderName(string name)
        {
            if (LowerNames.TryGetValue(name, out string lower)) return lower;
            lower = name.ToLowerInvariant();
            if (LowerNames.Count < 512) LowerNames[name] = lower;
            return lower;
        }

        private static bool IsUrlEncodedForm(HttpRequest request) => IsUrlEncodedForm(request.ContentType);

        /// <summary>Whether a Content-Type header names an ordinary form post (application/x-www-form-urlencoded).</summary>
        public static bool IsUrlEncodedForm(string contentType) =>
            System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var type) &&
            string.Equals(type.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The fields of an ordinary form post body (<c>name=Ann&amp;tag=a&amp;tag=b</c>), as $request.form holds them:
        /// text, or a list of texts for a name sent more than once. kscript serve and in-process @api both read forms here.
        /// </summary>
        public static ScriptMap UrlEncodedForm(string body)
        {
            var form = new ScriptMap();
            using var fields = new Microsoft.AspNetCore.WebUtilities.FormReader(body ?? string.Empty);
            foreach (var kv in fields.ReadForm()) form[kv.Key] = RequestValue(kv.Value);
            return form;
        }

        /// <summary>A query or form value: text, or a list of texts when the name was sent more than once (?tag=a&amp;tag=b).</summary>
        internal static object RequestValue(Microsoft.Extensions.Primitives.StringValues values) =>
            values.Count > 1 ? values.Select(v => (object)(v ?? string.Empty)).ToList() : values.ToString();

        /// <summary>
        /// The address every kscript serve answers with <c>{"status":"ok"}</c> while it is up, for a load balancer's,
        /// a container's or an uptime monitor's health check. It runs no script and isn't in the request log.
        /// </summary>
        public const string HealthPath = "/_health";

        private static readonly byte[] HealthBody = "{\"status\":\"ok\"}"u8.ToArray();

        private static Task AnswerHealthAsync(HttpResponse response)
        {
            response.StatusCode = 200;
            response.ContentType = "application/json";
            response.Headers.CacheControl = "no-store";
            response.ContentLength = HealthBody.Length;
            return HttpMethods.IsHead(response.HttpContext.Request.Method) ? Task.CompletedTask : response.Body.WriteAsync(HealthBody).AsTask();
        }

        /// <summary>
        /// The site's own _500.html, drawn as a page with its layout, with a 500 status; null when the site has none,
        /// or when drawing it failed too (that is logged), so the plain page is sent.
        /// </summary>
        internal static async Task<PageResult> ServerErrorPageAsync(PageSite site, HttpRequest request, TextWriter log)
        {
            if (!File.Exists(Path.Combine(site.Root, PageSite.ServerErrorFile))) return null;
            try
            {
                // The body was read (or refused) already: the page gets the address, query, headers and cookies.
                ScriptMap built = await BuildRequestAsync(request, string.Empty, site.UploadLimit, site.BodyLimit);
                PageResult page = site.RenderPage != null
                    ? site.RenderPage(new PageRoute { Kind = PageRoute.RouteKind.Page, File = PageSite.ServerErrorFile }, built)
                    : PageRenderer.RenderFile(new PageContext(site.Root, built) { StartupConfig = site.StartupConfig }, PageSite.ServerErrorFile);
                page.Status = 500;
                return page;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (log != null) KScript.Runtime.ErrorReport.Write(log, $"{PageSite.ServerErrorFile} failed too, so the plain error page was sent.", ex);
                return null;
            }
        }

        /// <summary>
        /// The page for an error: the KScript error (<c>file:line: Type: message</c>), never a .NET stack trace unless
        /// kscript runs with --stack-trace or KSCRIPT_STACK_TRACE.
        /// </summary>
        public static PageResult ErrorPage(Exception ex) => ErrorPage(ex, details: true);

        /// <summary>What a visitor is told about an error in production; the details are in the server log.</summary>
        public const string HiddenErrorMessage = "Something went wrong on our side. Please try again later.";

        /// <summary>
        /// The page for an error. Without <paramref name="details"/> (the production environment) the visitor gets a
        /// plain 500 page; the error's message, file and line are for the server log.
        /// </summary>
        public static PageResult ErrorPage(Exception ex, bool details)
        {
            if (!details)
                return new PageResult
                {
                    Status = 500,
                    Body = "<!doctype html><meta charset=\"utf-8\"><title>500 Internal Server Error</title>" +
                           $"<h1>500 Internal Server Error</h1><p>{HiddenErrorMessage}</p>",
                    Failure = ex,
                };
            string text = KScript.Runtime.ErrorReport.Format(ex);
            return new PageResult
            {
                Status = 500,
                Failure = ex,
                Body = "<!doctype html><meta charset=\"utf-8\"><title>KScript error</title>" +
                       "<style>body{font:15px/1.5 system-ui,sans-serif;margin:40px;color:#222}pre{background:#f6f4f1;padding:16px;border-radius:8px;white-space:pre-wrap}</style>" +
                       $"<h1>KScript error</h1><pre>{KScript.Runtime.Values.HtmlEscape(text)}</pre>",
            };
        }
    }
}
