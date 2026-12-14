using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

using KScript.Auth;
using KScript.Pages;
using KScript.Projects;
using KScript.Runtime;
using KScript.Runtime.Dependencies;
using KScript.Syntax.Markup;

using Microsoft.AspNetCore.Http;

namespace KScript.Http
{
    /// <summary>
    /// The routes of a site and how a request is answered. Each request gets a fresh interpreter that runs the route
    /// files (so their imports and functions are new for every request, like pages), matches the route, runs its
    /// middleware and calls its controller. The route table is also kept between requests, so requests that no route
    /// matches (static files, pages) go straight to the pages without running anything.
    /// </summary>
    public sealed partial class HttpApp
    {
        /// <summary>A route file, where its routes are mounted, and whether they are API routes.</summary>
        public sealed class RouteFileInfo
        {
            public string Path { get; init; }
            public string Prefix { get; init; } = string.Empty;
            public bool Api { get; init; }
        }

        private static readonly string[] RouteExtensions = { ".kscript", ".ks.xml" };
        private static readonly string[] ViewExtensions = { ".html", ".htm", ".md" };

        private readonly object gate = new object();
        private volatile RouteTable cached;
        private long nextCheck;
        private Dictionary<string, DateTime> stamps;

        // The error the route files last failed to load with, until they change: every request gets it meanwhile,
        // rather than some getting the routes from before the change (their old answers, or a 404 for a new route).
        private volatile System.Runtime.ExceptionServices.ExceptionDispatchInfo loadFailure;
        private readonly Dictionary<string, (DateTime Start, int Count)> throttle = new Dictionary<string, (DateTime, int)>(StringComparer.Ordinal);
        private DateTime throttlePruned;
        private double longestThrottle;

        /// <summary>How many throttle counts are kept. Tests read it.</summary>
        internal int ThrottleEntries { get { lock (throttle) return throttle.Count; } }

        public HttpApp(string siteRoot, ProjectConfig project = null, TextWriter log = null)
        {
            SiteRoot = Path.GetFullPath(siteRoot);
            Settings = project?.Http ?? new HttpSettings();
            Project = project;
            projectRoot = project?.FilePath != null ? Path.GetDirectoryName(Path.GetFullPath(project.FilePath)) : SiteRoot;
            Log = log;
            Files = FindRouteFiles();
            EnvironmentName = project?.ConfigOptions().Environment ?? System.Environment.GetEnvironmentVariable(KScript.Runtime.EnvironmentVariables.Environment);
        }

        public string SiteRoot { get; }

        /// <summary>
        /// The environment the app runs in (kscript --env, else KSCRIPT_ENV), for settings that differ by environment
        /// such as http.server_header. Null when none was picked.
        /// </summary>
        public string EnvironmentName { get; set; }

        /// <summary>The Server header its responses carry (http.server_header), or null for none.</summary>
        public string ServerHeader => Settings.ServerHeader.ValueFor(EnvironmentName);

        /// <summary>Served with --env production: the API docs are off unless http.openapi turns them on.</summary>
        public bool Production { get; set; }

        /// <summary>Whether /_openapi.json, /_openapi.yaml and /_api are answered.</summary>
        public bool ServesOpenApi => Settings.OpenApi.ServedIn(Production);

        private readonly string projectRoot;
        private AuthApp auth;

        /// <summary>The app's users, sessions and tokens (KScript.Auth), with http.auth's settings.</summary>
        public AuthApp Auth => AppFolders.TestHost != null
            ? AuthApp.For(projectRoot, Settings.Auth)
            : auth ??= AuthApp.For(projectRoot, Settings.Auth);
        public HttpSettings Settings { get; }

        /// <summary>The project, or null; the OpenAPI document takes its title and version from it.</summary>
        public ProjectConfig Project { get; }
        public TextWriter Log { get; }
        private PageSite pageSite;

        internal PageSite PageSite => LazyInitializer.EnsureInitialized(ref pageSite, CreatePageSite);

        private PageSite CreatePageSite()
        {
            if (StartupConfig == null) LoadStartupConfig();
            var site = new PageSite(SiteRoot) { StartupConfig = StartupConfig, UploadLimit = Settings.UploadLimit, BodyLimit = Settings.BodyLimit, PublicRoot = Project?.PublicRoot };
            if (StartupConfig != null)
                foreach (string path in StartupConfig.FileSources)
                    site.HiddenFiles.Add(Path.GetRelativePath(site.Root, path).Replace('\\', '/'));
            if (ViewsFolder is string views) site.HiddenFolders.Add(views.Split('/', '\\')[0]);
            HttpServer.ProtectStorage(site, projectRoot, Settings.Auth, StartupConfig);
            if (HasRoutes) site.IsRoutedPath = path => Table().Match("GET", path) != null || IsApiPath(path);
            return site;
        }
        internal ConfigValue StartupConfig { get; private set; }
        public IReadOnlyList<RouteFileInfo> Files { get; }
        public bool HasRoutes => Files.Count > 0;

        internal void LoadStartupConfig()
        {
            if (Project?.FilePath == null) return;
            var host = new KScriptHost(Log ?? TextWriter.Null, Console.Error)
            {
                WorkingDirectory = projectRoot,
                FileRoot = projectRoot,
                FileRootName = "the project folder",
                CanWriteFiles = false,
                Config = Project.ConfigOptions(),
            };
            ConfigValue config = ConfigValue.For(host, projectRoot);
            _ = config.Values;
            StartupConfig = config;
        }

        /// <summary>Reads environment variables (the auth middleware's token). Tests replace it.</summary>
        public Func<string, string> Environment { get; set; } = System.Environment.GetEnvironmentVariable;

        /// <summary>The clock for the throttle middleware and for when a signed link runs out. Tests replace it.</summary>
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

        /// <summary>The steps one request may take, so an endless loop can't hang the server.</summary>
        public long MaxSteps { get; set; } = 5_000_000;

        private List<RouteFileInfo> FindRouteFiles()
        {
            var files = new List<RouteFileInfo>();
            if (Settings.Routes != null)
            {
                foreach (HttpSettings.RouteFile r in Settings.Routes)
                {
                    string full = Path.GetFullPath(Path.Combine(SiteRoot, r.File));
                    if (!File.Exists(full)) throw new FileNotFoundException($"http.routes: there is no route file {r.File} in {SiteRoot}.");
                    bool api = r.Api || IsApiName(full);
                    files.Add(new RouteFileInfo { Path = full, Prefix = r.Prefix ?? (api ? Settings.ApiPrefix : string.Empty), Api = api });
                }
                return files;
            }
            foreach (string name in HttpSettings.DefaultRouteNames)
            {
                string found = RouteExtensions.Select(ext => Path.Combine(SiteRoot, name + ext)).FirstOrDefault(File.Exists);
                if (found == null) continue;
                bool api = name == "api" || name.EndsWith("/api", StringComparison.Ordinal);
                files.Add(new RouteFileInfo { Path = found, Prefix = api ? Settings.ApiPrefix : string.Empty, Api = api });
            }
            return files;
        }

        private static bool IsApiName(string path)
        {
            string name = Path.GetFileName(path);
            return RouteExtensions.Any(ext => string.Equals(name, "api" + ext, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>True if the path is under an API route file's prefix.</summary>
        public bool IsApiPath(string path) =>
            Files.Any(f => f.Api && RoutePattern.Normalise(f.Prefix) != "/" &&
                           (RoutePattern.Normalise(path) + "/").StartsWith(RoutePattern.Normalise(f.Prefix) + "/", StringComparison.OrdinalIgnoreCase));

        #region Views

        /// <summary>The views folder, relative to the site folder, if it exists.</summary>
        public string ViewsFolder
        {
            get
            {
                string views = (Settings.Views ?? "views").Trim().Trim('/', '\\');
                return views.Length > 0 && Directory.Exists(Path.Combine(SiteRoot, views)) ? views : null;
            }
        }

        internal IEnumerable<string> ViewCandidates(string name)
        {
            name = (name ?? string.Empty).Replace('\\', '/').TrimStart('/');
            bool hasExtension = ViewExtensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            IEnumerable<string> names = hasExtension ? new[] { name } : ViewExtensions.Select(e => name + e);
            string views = (Settings.Views ?? "views").Trim().Trim('/', '\\');
            return (views.Length > 0 ? names.Select(n => views + "/" + n) : Enumerable.Empty<string>()).Concat(names);
        }

        internal string FindView(string name)
        {
            long now = Production ? System.Environment.TickCount64 : 0;
            // Only a name that passed the check below is kept, so one found here needs no checking again.
            if (now > 0 && name != null && foundViews.TryGetValue(name, out var known) && now < known.Checked + 1000) return known.File;
            if (string.IsNullOrWhiteSpace(name) || name.Replace('\\', '/').Split('/').Any(s => s == ".."))
                throw new KScriptException($"'{name}' isn't a view name. Views are paths inside the site folder, such as people/show.", ErrorTypes.Argument);
            string file = ViewCandidates(name).FirstOrDefault(c => File.Exists(Path.Combine(SiteRoot, c)));
            if (now > 0)
            {
                if (foundViews.Count >= 2000) foundViews.Clear();
                foundViews[name] = (file, now);
            }
            return file;
        }

        // In production, where each view name was found, looked for again at most once a second (see Table).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string File, long Checked)> foundViews = new(StringComparer.Ordinal);

        #endregion

        #region Route table

        /// <summary>
        /// Runs the route files to build the route table, without a request. Used by <c>kscript routes</c> and to
        /// decide quickly whether a request is for a route at all. Throws <see cref="KScriptException"/> for mistakes.
        /// </summary>
        public RouteTable LoadRoutes()
        {
            var request = new ScriptMap();
            Complete(request);
            request[RouteRequestFields.Json.Name] = null;
            request[RouteRequestFields.Input.Name] = new ScriptMap();
            RouteTable table = null;
            BigStacks.Run(() =>
            {
                var ctx = new RequestContext(this, request);
                RunRouteFiles(ctx, NewInterpreter(ctx));
                table = ctx.Table;
            });
            return table;
        }

        /// <summary>
        /// The route table, built again when a route file changes, or any script or file building it reached (a
        /// controller, a group of routes made by a function in another script, config).
        /// </summary>
        public RouteTable Table()
        {
            // In production the files are looked at again at most once a second, as PHP's opcache does by default:
            // looking at every file on every request costs more than the request.
            RouteTable known = cached;
            if (Production && (known != null || loadFailure != null) && System.Environment.TickCount64 < nextCheck)
            {
                loadFailure?.Throw();
                return known;
            }
            lock (gate)
            {
                nextCheck = System.Environment.TickCount64 + 1000;
                if (cached == null || stamps == null || Files.Any(f => !stamps.ContainsKey(f.Path)) || stamps.Any(s => Stamp(s.Key) != s.Value))
                {
                    DependencySet outer = DependencyTrace.Current;
                    var reached = new DependencySet();
                    DependencyTrace.Current = reached;
                    try
                    {
                        cached = LoadRoutes();
                        loadFailure = null;
                    }
                    catch (Exception ex)
                    {
                        // A transient memory failure says nothing about the route files.
                        // Retry on the next request, even when production caches file errors.
                        cached = null;
                        loadFailure = RequestDeadline.Current?.MemoryExceeded == true || ex.GetBaseException() is OutOfMemoryException
                            ? null : System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        throw;
                    }
                    finally
                    {
                        DependencyTrace.Current = outer;
                        outer?.AddAll(reached);
                        stamps = Files.Select(f => f.Path).Concat(reached.Files.Keys).Distinct(StringComparer.Ordinal).ToDictionary(p => p, Stamp, StringComparer.Ordinal);
                    }
                }
                loadFailure?.Throw();
                return cached;
            }
        }

        private static DateTime Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

        private Interpreter NewInterpreter(RequestContext ctx)
        {
            // Controllers write what they echo to the server's log; files stay inside the site folder.
            var host = new KScriptHost(Log ?? TextWriter.Null, Console.Error)
            {
                WorkingDirectory = SiteRoot,
                FileRoot = SiteRoot,
                FileRootName = "the site folder",
                CanWriteFiles = Settings.WriteFiles,
            };
            host.Items[HttpPackage.ContextKey] = ctx;
            host.Items[AuthRequest.HostKey] = ctx.AuthSource;
            StartupConfig?.CopyTo(host);
            // Each request has its own interpreter, but scripts are parsed once for the whole server, and again only when they change.
            return new Interpreter(host, options: new InterpreterOptions { MaxSteps = MaxSteps, MaxCallDepth = 200, Scripts = KScript.Runtime.Dependencies.ScriptCache.Server, ShortLived = true, Cancellation = RequestDeadline.TokenOr(default) });
        }

        private static void RunRouteFiles(RequestContext ctx, Interpreter interpreter)
        {
            foreach (RouteFileInfo file in ctx.App.Files)
            {
                Module module = interpreter.Load(file.Path);
                if (module.MainElementName != "Routes")
                {
                    throw new KScriptException($"{Path.GetFileName(file.Path)} is a route file, so it holds Routes {{ }} after import KScript.Http (or <KScript.Routes> in an XML file), not {(module.MainElement ?? module.Root).Name}.", ErrorTypes.Http)
                    { File = file.Path, Line = 1 };
                }
                ctx.File = file;
                try
                {
                    interpreter.RunModule(module);
                }
                catch (KScriptException ex)
                {
                    throw Interpreter.WithLocation(ex, module);
                }
                finally
                {
                    ctx.File = null;
                }
            }
        }


        #endregion

        #region Requests

        /// <summary>
        /// Answers a request if a route matches it (or it is under an API prefix); returns null to let the pages answer.
        /// </summary>
        public Task<PageResult> HandleAsync(HttpRequest request) => HandleRouteAsync(request).AsTask();

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<PageResult> HandleRouteAsync(HttpRequest request)
        {
            string path = request.Path.Value ?? "/";
            if (path.StartsWith(PasskeyEndpoints.Prefix, StringComparison.Ordinal))
                return await PasskeyEndpoints.HandleAsync(this, request);
            if (ProviderEndpoints.Handles(this, path))
                return await ProviderEndpoints.HandleAsync(this, request);
            if (!HasRoutes) return null;
            if (path.StartsWith("/_ks/", StringComparison.Ordinal)) return null;

            RouteTable table;
            try
            {
                table = Table();
            }
            catch (KScriptException ex)
            {
                if (PageSite.HideErrorDetails) Log?.WriteLine("  error: " + (ex.Location != null ? $"{ex.Location}: {ex.Message}" : ex.Message));
                return ErrorPage(ex);
            }

            if (ServesOpenApi && OpenApiPage(path, table) is PageResult docs) return docs;

            bool live = PageServer.IsLiveRequest(request);
            string matchedMethod = live ? "GET" : request.Method;
            RouteMatch found = table.MatchRequest(matchedMethod, path);
            if (found == null && !IsApiPath(path)) return null;
            if (found?.Route?.Socket != null && !live) return await SocketHandshakeAsync(request, found, table, path);

            var (map, error) = await PageServer.ReadRouteRequestAsync(request, live, Settings.UploadLimit, Settings.BodyLimit);
            // A body that could not be read (too large, cut short): API paths say so in JSON, like their other errors.
            if (error != null && error.Body.Length > 0 && IsApiPath(path))
                return ToPage(HttpResponse.Json(new ScriptMap
                {
                    ["error"] = PageServer.BodyErrorMessage(error.Status), ["status"] = (double)error.Status,
                }, error.Status), request.Method);
            if (error != null) return error;
            map[RouteRequestFields.Ip.Name] = ClientIp(request);
            return await HandleOnBigStackAsync(map, new MatchHint(found, table, matchedMethod, path), fromServer: true);
        }

        /// <summary>The client's address: the connection's, or the one a trusted reverse proxy forwards (http.proxy).</summary>
        internal string ClientIp(HttpRequest request)
        {
            string peer = request.HttpContext?.Connection?.RemoteIpAddress?.ToString();
            if (Settings.ProxySecretEnv is not string variable) return peer ?? "127.0.0.1";
            return Forwarded(peer, request, Settings.ProxyHeader, System.Environment.GetEnvironmentVariable(variable));

            // Only allocate a header reader for an app configured to trust a proxy.
            static string Forwarded(string peer, HttpRequest request, string header, string secret) =>
                ClientAddress.Of(peer, h => request.Headers.TryGetValue(h, out var v) ? v.ToString() : null, header, secret);
        }

        /// <summary>A page of the site drawn for the OpenID provider (its logout or error page), with the provider's values as variables.</summary>
        internal PageResult RenderProviderPage(string file, ScriptMap request, ScriptMap values)
        {
            request[RequestFields.RouteInfo.Name] = RouteCatalog.PageInfo("/" + file, Array.Empty<string>(), RouteCatalog.PageLabelKey(this, file));
            var ctx = new RequestContext(this, request) { FilePage = true };
            PageResult result = null;
            BigStacks.Run(() => result = PageRenderer.RenderFile(ctx.Page, file, null, values));
            return result;
        }

        internal PageResult RenderFilePage(PageRoute route, ScriptMap request)
        {
            request[RequestFields.RouteInfo.Name] = RouteCatalog.PageInfo(route.Path, route.Params.Keys, RouteCatalog.PageLabelKey(this, route.File));
            var ctx = new RequestContext(this, request) { FilePage = true };
            try
            {
                return RestoreLiveRequest(ctx) ?? PageRenderer.RenderFile(ctx.Page, route.File, route.Params);
            }
            catch (LiveExpiredException ex)
            {
                return Expired(ex);
            }
        }

        private static PageResult Expired(LiveExpiredException ex) =>
            new PageResult { Status = 409, Body = ex.Message, ContentType = "text/plain; charset=utf-8" };

        private static PageResult RestoreLiveRequest(RequestContext ctx)
        {
            var request = ctx.Request;
            if (Values.ToStr(request["method"]) != "POST" || BuiltInMiddleware.Header(request, "x-kscript-live") is not string proof)
                return null;
            if (ctx.Auth.SessionId == null) throw new LiveExpiredException();
            PageLive.Verify(proof, ctx.LiveProofScope);
            request.Remove(PageServer.LiveFilesKey, out object uploads);
            string type = BuiltInMiddleware.Header(request, "content-type");
            if (uploads == null && !string.Equals(type?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                return new PageResult { Status = 415 };
            string body = Values.ToStr(request["body"]);
            if (Encoding.UTF8.GetByteCount(body) > PageServer.MaxLiveBodyBytes) return new PageResult { Status = 413 };
            try { ctx.Live = PageLive.ParseRequest(body, routed: true).Event; }
            catch (PageException) { return new PageResult { Status = 400 }; }
            ctx.Live.Files = uploads as ScriptMap;
            // Render the original GET again. Event payloads reach only the signed component.
            request["method"] = "GET";
            request["body"] = string.Empty;
            request["form"] = new ScriptMap();
            request[RequestFields.Files.Name] = new ScriptMap();
            return null;
        }

        /// <summary>
        /// Answers a request given as the <c>$request</c> map (method, path, query, form, headers, cookies, body).
        /// Returns null when no route matches and the path isn't under an API prefix.
        /// </summary>
        public PageResult Handle(ScriptMap request) => WaitForResponse(HandleOnBigStackAsync(request));

        // Pooled ValueTasks cannot block in GetResult. Only adapt an unfinished operation.
        private static PageResult WaitForResponse(ValueTask<PageResult> pending) =>
            pending.IsCompleted ? pending.GetAwaiter().GetResult() : pending.AsTask().GetAwaiter().GetResult();

        /// <summary>
        /// As <see cref="Handle"/>, without holding the caller's thread while a big-stack thread answers: the server's
        /// thread pool keeps taking requests.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<PageResult> HandleOnBigStackAsync(ScriptMap request, MatchHint hint = default, bool upgrading = false, bool fromServer = false)
        {
            // BuildRequestAsync already supplied every field and a fresh parameters map.
            if (fromServer) Normalize(request);
            else Complete(request);
            string path = Values.ToStr(request["path"]);
            // HandleAsync already checked these endpoints before reading the body.
            if (!fromServer || path != hint.Path)
            {
                if (path.StartsWith(PasskeyEndpoints.Prefix, StringComparison.Ordinal))
                    return PasskeyEndpoints.Handle(this, request);
                if (ProviderEndpoints.Handles(this, path))
                    return ProviderEndpoints.Handle(this, request);
            }
            PageResult result;
            bool slot = fromServer && await WorkerSlots.WaitAsync(WorkerWaitMs, RequestDeadline.TokenOr(default));
            try
            {
                result = BigStacks.PoolStacksBig ? await HandleHere(request, hint, upgrading, allowAsync: fromServer)
                    : await OnDedicatedStack(request, hint, upgrading);
            }
            finally
            {
                if (slot) WorkerSlots.Release();
            }
            // The session (KScript.Auth) is saved once the request is answered, and its cookie sent.
            if (RequestHooks.FinishIfAny(request) is { Count: > 0 } cookies) result?.Cookies.AddRange(cookies);
            return result;
        }

        private async Task<PageResult> OnDedicatedStack(ScriptMap request, MatchHint hint, bool upgrading)
        {
            PageResult result = null;
            await BigStacks.RunAsync(() => result = HandleHere(request, hint, upgrading, allowAsync: false).GetAwaiter().GetResult());
            return result;
        }

        private static readonly string[] MapFields =
        {
            RequestFields.Query.Name, RequestFields.Form.Name, RequestFields.Files.Name, RequestFields.Headers.Name, RequestFields.Cookies.Name,
        };

        private void Complete(ScriptMap request)
        {
            request.TryAdd(RequestFields.Method.Name, "GET");
            request.TryAdd(RequestFields.Scheme.Name, "http");
            request.TryAdd(RequestFields.Path.Name, "/");
            request.TryAdd(RequestFields.Url.Name, request[RequestFields.Path.Name]);
            // An empty map only for a field the server didn't fill (a test's or a tool's request).
            foreach (string field in MapFields)
                if (!request.ContainsKey(field)) request.SetDeferred(field, ScriptMap.EmptyMap);
            request.TryAdd(RequestFields.Body.Name, string.Empty);
            request.TryAdd(RouteRequestFields.Ip.Name, "127.0.0.1");
            // The route's parameters go in a map of their own (one the server made empty is used as it is).
            if (!(request.TryGetValue(RequestFields.Params.Name, out object made) && made is ScriptMap { Count: 0 } empty && empty.GetType() == typeof(ScriptMap)))
                request.SetDeferred(RequestFields.Params.Name, ScriptMap.EmptyMap);
            Normalize(request);
        }

        private void Normalize(ScriptMap request)
        {
            request[RequestFields.Method.Name] = Values.ToStr(request[RequestFields.Method.Name]).ToUpperInvariant();
            request[RouteRequestFields.HasValidSignature.Name] = Boxes.Of(SignedUrls.IsValid(request, Clock));
        }

        /// <summary>
        /// An interpreter that has run the route files once and answers one request after another (Kyle chose warm
        /// workers over a fresh run per request: route files and the scripts they import keep their top-level values
        /// between requests). Each is used by one request at a time.
        /// </summary>
        private sealed class Worker
        {
            public Interpreter Interpreter;

            /// <summary>The route table its run of the route files built: its routes call its own functions.</summary>
            public RouteTable Routes;

            /// <summary>The route table <see cref="Table"/> gave when it was made: once that changes, so has a file.</summary>
            public RouteTable BuiltFor;

            /// <summary>The host's items once the route files had run, put back before each request.</summary>
            public KeyValuePair<string, object>[] Items;

            /// <summary>The page runtime its last request's views used, used again by the next (see PageContext.TakeRuntime).</summary>
            public object PageRuntime;

            /// <summary>True until its first request: the route files have only just run, so their statements needn't run again.</summary>
            public bool Fresh = true;

            /// <summary>When it last finished a request (System.Environment.TickCount64).</summary>
            public long LastUsed;
        }

        /// <summary>How many idle workers are always kept: a burst of requests makes more, and they go once idle.</summary>
        internal static int KeptWorkers = Math.Max(4, System.Environment.ProcessorCount * 2);

        /// <summary>How long a worker past <see cref="KeptWorkers"/> may stay idle before it is let go.</summary>
        internal static long IdleWorkerMs = 3_000;

        // Once enough requests are in flight to keep the CPUs busy, give a returning
        // worker a chance before building another interpreter. The timeout lets slow
        // handlers and requests back into this same server continue to make progress.
        internal readonly WorkerGate WorkerSlots = new(Math.Clamp(System.Environment.ProcessorCount * 64, 64, 512));
        internal const int WorkerWaitMs = 200;

        // Keep the queue lock off the usual request path. At zero, enqueue and
        // handoff use the same lock so a returning slot cannot miss a waiter.
        internal sealed class WorkerGate(int capacity)
        {
            private int available = capacity;
            private readonly LinkedList<TaskCompletionSource> waiting = new();
            internal int CurrentCount => Volatile.Read(ref available);

            private bool TryTake()
            {
                int count = CurrentCount;
                while (count > 0)
                {
                    int seen = Interlocked.CompareExchange(ref available, count - 1, count);
                    if (seen == count) return true;
                    count = seen;
                }
                return false;
            }

            internal ValueTask<bool> WaitAsync(int milliseconds = Timeout.Infinite, CancellationToken stop = default)
            {
                stop.ThrowIfCancellationRequested();
                if (TryTake()) return new(true);
                lock (waiting)
                {
                    if (TryTake()) return new(true);
                    var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return WaitForSlot(waiting.AddLast(waiter), milliseconds, stop);
                }
            }

            private async ValueTask<bool> WaitForSlot(LinkedListNode<TaskCompletionSource> node, int milliseconds, CancellationToken stop)
            {
                try
                {
                    await node.Value.Task.WaitAsync(TimeSpan.FromMilliseconds(milliseconds), stop).ConfigureAwait(false);
                    return true;
                }
                catch (Exception error) when (error is TimeoutException or OperationCanceledException)
                {
                    lock (waiting)
                    {
                        // If release already took this node, pass its slot on.
                        if (node.List == null) Release();
                        else waiting.Remove(node);
                    }
                    if (error is OperationCanceledException) throw;
                    return false;
                }
            }

            internal void Release()
            {
                int count = CurrentCount;
                while (count > 0)
                {
                    int seen = Interlocked.CompareExchange(ref available, count + 1, count);
                    if (seen == count) return;
                    count = seen;
                }
                lock (waiting)
                {
                    if (waiting.First is not { } first)
                    {
                        Interlocked.Increment(ref available);
                        return;
                    }
                    waiting.RemoveFirst();
                    first.Value.SetResult();
                }
            }
        }

        private System.Threading.Timer workerTrim;

        /// <summary>
        /// Where a thread keeps the worker it last used, for its next request. Suspended requests return to the shared pool. For synchronous handlers,
        /// under steady load each thread takes its own worker back and the shared bag and its count, which every core
        /// would otherwise write to on each request, are left alone.
        /// </summary>
        private sealed class WorkerSlot
        {
            public Worker Worker;
        }

        private readonly ThreadLocal<WorkerSlot> slots = new ThreadLocal<WorkerSlot>(() => new WorkerSlot(), trackAllValues: true);

        // Suspended requests resume on different threads. Spread their handoffs
        // across processors so unrelated completions need not update one slot.
        // The number of cached workers remains bounded even on a large host.
        // A second slot reduces overflow but can increase time spent searching for
        // an idle interpreter. Keep the wider cache opt-in for host experiments.
        private static readonly bool DoubleHandoff = UseDoubleHandoff();
        private static bool UseDoubleHandoff() =>
            AppContext.TryGetSwitch("KScript.Http.DoubleHandoff", out bool enabled) && enabled;
        private readonly WorkerSlot[] handoffs = Enumerable.Range(0, (DoubleHandoff ? 2 : 1) * Math.Min(System.Environment.ProcessorCount, 8))
            .Select(_ => new WorkerSlot()).ToArray();

        private int HandoffIndex => DoubleHandoff
            ? 2 * (Thread.GetCurrentProcessorId() % (handoffs.Length / 2))
            : Thread.GetCurrentProcessorId() % handoffs.Length;

        /// <summary>A worker is done with a request and goes back for the next one.</summary>
        private void ReturnWorker(Worker worker, bool suspended = false)
        {
            worker.LastUsed = System.Environment.TickCount64;
            // Exchanged, not set: TrimWorkers may be taking it from another thread.
            if (suspended)
            {
                int index = HandoffIndex;
                if (Interlocked.CompareExchange(ref handoffs[index].Worker, worker, null) == null ||
                    (DoubleHandoff && Interlocked.CompareExchange(ref handoffs[index + 1].Worker, worker, null) == null)) return;
            }
            else if (Interlocked.CompareExchange(ref slots.Value.Worker, worker, null) == null) return;
            workers.Add(worker);
            // Counted here: a ConcurrentBag counts by stopping every thread's list.
            if (Interlocked.Increment(ref idleWorkers) > KeptWorkers && workerTrim == null)
            {
                var timer = new System.Threading.Timer(_ => TrimWorkers(), null, Timeout.Infinite, Timeout.Infinite);
                if (Interlocked.CompareExchange(ref workerTrim, timer, null) == null) timer.Change(IdleWorkerMs / 3, IdleWorkerMs / 3);
                else timer.Dispose();
            }
        }

        /// <summary>
        /// Lets go of workers past <see cref="KeptWorkers"/> that have been idle too long, so memory a burst of
        /// requests took is given back rather than kept for good.
        /// </summary>
        internal void TrimWorkers()
        {
            long now = System.Environment.TickCount64;
            var keep = new List<Worker>();
            // Do not chase workers returning during a busy interval.
            int remaining = Volatile.Read(ref idleWorkers);
            while (remaining-- > 0 && workers.TryTake(out Worker worker))
            {
                Interlocked.Decrement(ref idleWorkers);
                keep.Add(worker);
            }
            foreach (var slot in handoffs)
                if (Interlocked.Exchange(ref slot.Worker, null) is Worker ready) keep.Add(ready);
            // The ones threads keep for themselves too, so a thread that answers no more requests doesn't keep one for good.
            foreach (WorkerSlot slot in slots.Values)
            {
                if (Interlocked.Exchange(ref slot.Worker, null) is Worker kept) keep.Add(kept);
            }
            // Most recently used first: those are kept, the long idle ones past the limit go.
            keep.Sort((a, b) => b.LastUsed.CompareTo(a.LastUsed));
            for (int i = 0; i < keep.Count; i++)
            {
                if (i < KeptWorkers || now - keep[i].LastUsed < IdleWorkerMs)
                {
                    workers.Add(keep[i]);
                    Interlocked.Increment(ref idleWorkers);
                }
            }
            if (workers.Count <= KeptWorkers)
            {
                // Nothing left to trim until the next burst.
                System.Threading.Timer timer = Interlocked.Exchange(ref workerTrim, null);
                timer?.Dispose();
            }
        }

        /// <summary>How many idle workers are kept: for tests.</summary>
        internal int IdleWorkers => workers.Count + handoffs.Count(slot => Volatile.Read(ref slot.Worker) != null)
            + slots.Values.Count(slot => Volatile.Read(ref slot.Worker) != null);

        private readonly System.Collections.Concurrent.ConcurrentBag<Worker> workers = new System.Collections.Concurrent.ConcurrentBag<Worker>();

        // How many workers are in the bag, kept beside it.
        private int idleWorkers;

        /// <summary>A warm worker for the current route files: a kept one, or a new one that has just run them.</summary>
        private Worker TakeWorker()
        {
            static Worker TakeHandoff(WorkerSlot slot, RouteTable table) =>
                Volatile.Read(ref slot.Worker) != null && Interlocked.Exchange(ref slot.Worker, null) is Worker worker
                    && worker.BuiltFor == table ? worker : null;

            RouteTable current = Table();
            if (Interlocked.Exchange(ref slots.Value.Worker, null) is Worker mine && mine.BuiltFor == current) return mine;
            int index = HandoffIndex;
            if (TakeHandoff(handoffs[index], current) is Worker first) return first;
            if (DoubleHandoff && TakeHandoff(handoffs[index + 1], current) is Worker second) return second;
            while (workers.TryTake(out Worker kept))
            {
                Interlocked.Decrement(ref idleWorkers);
                if (kept.BuiltFor == current) return kept;
            }
            // Reclaim idle workers from other processors before building one.
            foreach (var slot in handoffs)
                if (TakeHandoff(slot, current) is Worker other) return other;
            // Built like LoadRoutes, without the request: the route files run once for every request it will answer.
            var empty = new ScriptMap();
            Complete(empty);
            empty[RouteRequestFields.Json.Name] = null;
            empty[RouteRequestFields.Input.Name] = new ScriptMap();
            var built = new RequestContext(this, empty);
            Interpreter interpreter = NewInterpreter(built);
            RunRouteFiles(built, interpreter);
            return new Worker
            {
                Interpreter = interpreter,
                Routes = built.Table,
                BuiltFor = current,
                Items = interpreter.Host.Items.ToArray(),
            };
        }

        /// <summary>Gets a worker ready for a request: the host's items as they were after the route files ran, and fresh limits.</summary>
        private static void Begin(Worker worker, RequestContext ctx)
        {
            KScriptHost host = worker.Interpreter.Host;
            host.Items.Clear();
            foreach (var kv in worker.Items) host.Items[kv.Key] = kv.Value;
            host.Items[HttpPackage.ContextKey] = ctx;
            host.Items[AuthRequest.HostKey] = ctx.AuthSource;
            ctx.KeptPageRuntime = worker.PageRuntime;
            worker.PageRuntime = null;
            worker.Interpreter.BeginRequest(RequestDeadline.TokenOr(default));
            // Only const values are kept from one request to the next: every $name is made again for this one.
            if (!worker.Fresh) worker.Interpreter.RunPerRequestStatements();
            worker.Fresh = false;
        }

        /// <summary>The route <see cref="HandleAsync"/> already found for a request, so it isn't searched for again.</summary>
        private readonly record struct MatchHint(RouteMatch Match, RouteTable Table, string Method, string Path)
        {
            /// <summary>The match in a worker's table, when it was built from the same route files and the request is the one matched.</summary>
            public RouteMatch For(Worker worker, string method, string path) =>
                Match != null && ReferenceEquals(Table, worker.BuiltFor) && Method == method && Path == path ? worker.Routes.Same(Match, Table) : null;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<PageResult> HandleHere(ScriptMap request, MatchHint hint, bool upgrading, bool allowAsync)
        {
            string method = (string)request["method"];
            string path = Values.ToStr(request["path"]);
            Worker worker = null;
            // A worker goes back for the next request only when this one ended as expected; after anything else a new
            // one runs the route files again, so nothing a failure left half done is seen twice.
            bool keep = false, suspended = false;
            var ctx = new RequestContext(this, request) { Upgrading = upgrading };
            try
            {
                if (RestoreLiveRequest(ctx) is PageResult error) return error;
                method = (string)request["method"];
                worker = TakeWorker();
                ctx.Table = worker.Routes;
                Begin(worker, ctx);
                Interpreter interpreter = worker.Interpreter;
                keep = true;

                RouteMatch match = hint.For(worker, method, path) ?? ctx.Table.MatchRequest(method, path);
                if (match == null)
                {
                    return IsApiPath(path) ? ToPage(ctx.ErrorResponse(404, $"No route for {method} {path}."), method) : null;
                }

                if (!ReadJson(ctx, request, out HttpResponse bad)) return ToPage(bad, method);

                Route route = match.Route ?? match.PathRoute;
                ctx.Route = route;
                if (match.Parameters != null) BindParameters(request, match.Parameters);
                request[RouteRequestFields.Route.Name] = route.Name;
                request.SetDeferred(RequestFields.RouteInfo.Name, RouteCatalog.RequestTemplate(route));

                // A direct controller has no next function or middleware closures to construct.
                HttpResponse response;
                if (match.Route != null && route.Middleware.Count == 0)
                {
                    var pending = CallController(ctx, interpreter, route, request, allowAsync);
                    suspended = !pending.IsCompleted;
                    response = ctx.Answer(await pending);
                }
                else if (match.Route != null && allowAsync && route.Middleware[0].Function is UserFunction)
                {
                    var pending = PipelineAsync(ctx, interpreter, route, 0, request);
                    suspended = !pending.IsCompleted;
                    response = await pending;
                }
                else response = Dispatch(ctx, interpreter, match, route, request, method, path);
                return ToPage(response, method);
            }
            catch (HttpAbortSignal abort)
            {
                return ToPage(abort.Response, method);
            }
            catch (LiveExpiredException ex)
            {
                return Expired(ex);
            }
            catch (KScriptException ex) when (ErrorTypes.StatusOf(ex) is int status)
            {
                return ToPage(StatusAnswer(ctx, request, ex, status), method);
            }
            catch (KScriptException ex)
            {
                keep = false;
                return Failed(ToPage(Failure(ctx, ex.Location != null ? $"{ex.Location}: {ex.Message}" : ex.Message), method), ex);
            }
            catch (PageException ex) when (StatusError(ex) is KScriptException inner)
            {
                // An error with a status raised while a view was drawn is the client's answer there too.
                return ToPage(StatusAnswer(ctx, request, inner, ErrorTypes.StatusOf(inner).Value), method);
            }
            catch (PageException ex)
            {
                keep = false;
                return Failed(ToPage(Failure(ctx, (ex.Location != null ? ex.Location + ": " : string.Empty) + ex.Message), method), ex);
            }
            catch
            {
                keep = false;
                throw;
            }
            finally
            {
                if (worker != null && keep && RequestDeadline.Current?.MemoryExceeded != true)
                {
                    worker.PageRuntime = ctx.TakePageRuntime();
                    ReturnWorker(worker, suspended);
                }
            }
        }

        /// <summary>
        /// An error whose type carries a status (<c>error NotFound(status: 404)</c>, or a built-in such as Validation) is
        /// the client's answer, not a crash: that status and the message, without the file and line. API routes answer
        /// JSON with the error's type and fields too: <c>{ "error": "...", "status": 404, "type": "NotFound", "id": 42 }</c>.
        /// </summary>
        private HttpResponse ErrorAnswer(RequestContext ctx, KScriptException ex, int status)
        {
            Log?.WriteLine($"  {status} {ex.Type}: {ex.Message}");
            HttpResponse response = ctx.ErrorResponse(status, ex.Message);
            if (response.ContentType.StartsWith("application/json", StringComparison.Ordinal))
            {
                var body = new ScriptMap { ["error"] = ex.Message, ["status"] = (double)status, ["type"] = ex.Type };
                foreach (var kv in ex.Fields) body.TryAdd(kv.Key, kv.Value);
                response = HttpResponse.Json(body, status);
            }
            // A TooManyRequests error with retry_after says when to come back; a 401 says how to sign in.
            if (ex.Fields.TryGetValue("retry_after", out object wait)) response.Headers["Retry-After"] = Values.ToStr(wait);
            if (status == 401) response.Headers["WWW-Authenticate"] = "Bearer";
            return response;
        }

        /// <summary>The error with a status that a page error wraps, however deep, or null.</summary>
        private static KScriptException StatusError(Exception ex)
        {
            for (Exception e = ex.InnerException; e != null; e = e.InnerException)
            {
                if (e is KScriptException inner && ErrorTypes.StatusOf(inner) != null) return inner;
            }
            return null;
        }

        /// <summary>
        /// The answer for an error with a status. A guest a policy turned away is treated as the auth middleware
        /// treats one: a person in a browser is sent to sign in, and anything else gets the 401.
        /// </summary>
        private HttpResponse StatusAnswer(RequestContext ctx, ScriptMap request, KScriptException ex, int status) =>
            status == 401 && ex.Message == Policies.SignIn && BuiltInMiddleware.SignIn(ctx, request) is HttpResponse signIn
                ? signIn : ErrorAnswer(ctx, ex, status);

        /// <summary>Marks an answer as the site's failure, so the server reports it (and, in production, shows _500.html).</summary>
        private static PageResult Failed(PageResult page, Exception ex)
        {
            page.Failure = ex;
            return page;
        }

        private HttpResponse Failure(RequestContext ctx, string message)
        {
            Log?.WriteLine("  error: " + message);
            return ctx.ErrorResponse(500, PageSite.HideErrorDetails ? PageServer.HiddenErrorMessage : message);
        }

        /// <summary>A JSON body is read into <c>$request.json</c>; <c>$request.input</c> holds the query, form and JSON fields together.</summary>
        private static bool ReadJson(RequestContext ctx, ScriptMap request, out HttpResponse bad)
        {
            bad = null;
            object json = null;
            string body = Values.ToStr(request.TryGetValue("body", out object b) ? b : string.Empty);
            if (!string.IsNullOrEmpty(body) && HasJsonContentType(request) && !string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    json = Values.ParseJson(body);
                }
                catch (KScriptException ex)
                {
                    bad = ctx.ErrorResponse(400, "The request body isn't valid JSON: " + ex.Message);
                    return false;
                }
            }
            request[RouteRequestFields.Json.Name] = json;
            var query = request.ReadUnlessEmptyMap("query") as ScriptMap;
            var form = request.ReadUnlessEmptyMap("form") as ScriptMap;
            var fields = json as ScriptMap;
            int size = (query?.Count ?? 0) + (form?.Count ?? 0) + (fields?.Count ?? 0);
            if (size == 0)
            {
                request.SetDeferred(RouteRequestFields.Input.Name, ScriptMap.EmptyMap);
                return true;
            }
            request.SetDeferred(RouteRequestFields.Input.Name, new InputSnapshot(query, form, fields, size));
            return true;
        }

        internal static void BindParameters(ScriptMap request, ScriptMap captures)
        {
            // Parameterised matches own their captures. Only literal matches are cached.
            // Preserve the identity of a map already observed by the caller.
            string key = RequestFields.Params.Name;
            object existing = request.ReadUnlessEmptyMap(key, ScriptMap.EmptyMap);
            if (ReferenceEquals(existing, ScriptMap.EmptyMap))
                request[key] = captures;
            else
                foreach (var pair in captures) ((ScriptMap)existing)[pair.Key] = pair.Value;
        }

        private static bool HasJsonContentType(ScriptMap request)
        {
            object type = request.MemberReceiver("headers") switch
            {
                ScriptMap.DeferredMap pending => pending.ReadField("content-type"),
                ScriptMap map when map.TryGetValue("content-type", out var found) => found,
                _ => null,
            };
            return type != null && Values.ToStr(type).Contains("json", StringComparison.OrdinalIgnoreCase);
        }

        // Snapshot the original top-level pairs before middleware can change
        // them. Nested values remain shared, as with the eager shallow merge.
        private sealed class InputSnapshot : ScriptMap.DeferredMap
        {
            private readonly KeyValuePair<string, object>[] pairs;

            internal InputSnapshot(ScriptMap query, ScriptMap form, ScriptMap fields, int size)
            {
                pairs = new KeyValuePair<string, object>[size];
                int at = 0;
                if (query != null) foreach (var pair in query) pairs[at++] = pair;
                if (form != null) foreach (var pair in form) pairs[at++] = pair;
                if (fields != null) foreach (var pair in fields) pairs[at++] = pair;
            }

            internal override object ReadField(string name)
            {
                for (int i = pairs.Length - 1; i >= 0; i--)
                    if (pairs[i].Key == name) return pairs[i].Value;
                return null;
            }

            internal override ScriptMap Materialize()
            {
                var input = new ScriptMap(pairs.Length);
                foreach (var pair in pairs) input[pair.Key] = pair.Value;
                return input;
            }
        }

        private HttpResponse Dispatch(RequestContext ctx, Interpreter interpreter, RouteMatch match, Route route,
            ScriptMap request, string method, string path)
        {
            Func<ScriptMap, object> answer;
            if (match.Route != null)
            {
                // A script can invoke next synchronously, even repeatedly. Stay on its stack.
                answer = req => CallController(ctx, interpreter, route, req, allowAsync: false).GetAwaiter().GetResult();
            }
            else if (method == "OPTIONS")
            {
                // A preflight or OPTIONS request to a path that has routes for other methods.
                answer = req =>
                {
                    var r = new HttpResponse(204, string.Empty, null);
                    r.Headers["Allow"] = string.Join(", ", match.Allowed.Append("OPTIONS"));
                    return r;
                };
            }
            else
            {
                HttpResponse notAllowed = ctx.ErrorResponse(405, $"{path} answers {string.Join(", ", match.Allowed)}, not {method}.");
                notAllowed.Headers["Allow"] = string.Join(", ", match.Allowed);
                return notAllowed;
            }
            return Pipeline(ctx, interpreter, route.Middleware, 0, request, answer);
        }

        // Only a tail call to next can carry an asynchronous controller result.
        // At the first wrapper that can inspect or repeat next, run the remaining
        // chain on its stack exactly as for a synchronous request.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<HttpResponse> PipelineAsync(RequestContext ctx, Interpreter interpreter, Route route,
            int index, ScriptMap request)
        {
            try
            {
                if (index == route.Middleware.Count)
                    return ctx.Answer(await CallController(ctx, interpreter, route, request, allowAsync: true));

                MiddlewareRef middleware = route.Middleware[index];
                var next = new RequestContinuation(this, ctx, interpreter, route, index + 1, request);
                if (middleware.Function is UserFunction fn)
                {
                    object[] args = [request, next];
                    if (fn.NextPlan(interpreter, args) is { } plan)
                        return MiddlewareResponse(middleware, await fn.RunRequest(interpreter, args, plan));
                }
                return Pipeline(ctx, interpreter, route.Middleware, index, request, next.Answer);
            }
            catch (HttpAbortSignal abort) { return abort.Response; }
        }

        // One request-owned callable replaces the captured closure and its
        // delegates. Only the synchronous fallback needs an answer delegate.
        private sealed class RequestContinuation(HttpApp app, RequestContext ctx, Interpreter interpreter,
            Route route, int index, ScriptMap request) : IRequestForward
        {
            public string Name => "next";
            public override string ToString() => "@next";

            internal object Answer(ScriptMap req) =>
                CallController(ctx, interpreter, route, req, allowAsync: false).GetAwaiter().GetResult();

            public object Call(CallContext call)
            {
                var result = app.Pipeline(ctx, interpreter, route.Middleware, index, call.Arg(0) as ScriptMap ?? request, Answer);
                Ownership.AfterCall(call);
                return result;
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            public async ValueTask<object> ForwardAsync(object argument)
            {
                ScriptMap forwarded = argument as ScriptMap ?? request;
                if (index < route.Middleware.Count)
                    return await app.PipelineAsync(ctx, interpreter, route, index, forwarded);
                try { return ctx.Answer(await CallController(ctx, interpreter, route, forwarded, allowAsync: true)); }
                catch (HttpAbortSignal abort) { return abort.Response; }
            }
        }

        private static HttpResponse MiddlewareResponse(MiddlewareRef middleware, object result)
        {
            if (result == null)
                throw new KScriptException($"The middleware {middleware.Name} returned nothing. Return $next($request) to carry on, or a response to stop here.", ErrorTypes.Http);
            return HttpResponse.From(result);
        }

        /// <summary>Runs middleware <paramref name="index"/> and the rest after it; the last step answers the request.</summary>
        private HttpResponse Pipeline(RequestContext ctx, Interpreter interpreter, IReadOnlyList<MiddlewareRef> chain, int index,
            ScriptMap request, Func<ScriptMap, object> answer)
        {
            try
            {
                if (index == chain.Count)
                {
                    return ctx.Answer(answer(request));
                }

                MiddlewareRef middleware = chain[index];
                HttpResponse Next(ScriptMap req) => Pipeline(ctx, interpreter, chain, index + 1, req ?? request, answer);

                if (middleware.Function == null) return BuiltInMiddleware.Run(middleware, ctx, request, () => Next(request));

                var next = new NativeFunction("next", call => Next(call.Count > 0 ? call.Arg(0) as ScriptMap : null));
                return MiddlewareResponse(middleware, interpreter.Call(middleware.Function, [request, next]));
            }
            catch (HttpAbortSignal abort)
            {
                // @abort() answers here, so the middleware around it still sees (and can change) the response.
                return abort.Response;
            }
        }

        /// <summary>The parameter names a controller can ask for, besides the route's {parameters}.</summary>
        public static readonly string[] RequestParameters = { "request", "json", "body", "query", "form", "files", "input", "headers", "cookies" };

        /// <summary>The names a route's code is given besides its path parameters, in the order CallController fills them.</summary>
        private static readonly string[] ControllerNames = { "request", "json", "body", "query", "form", "files", "input", "headers", "cookies" };

        /// <summary>
        /// Which of <see cref="ControllerNames"/> appear anywhere in an inline route's code: in its elements' and
        /// attributes' names, attribute values and text, its block functions' included. Any mention counts (in a
        /// string, a comment or a longer name too), so a name the code reads is never left out.
        /// </summary>
        internal static bool[] NamesIn(MarkupElement inline)
        {
            var used = new bool[ControllerNames.Length];
            var seen = new HashSet<MarkupElement>();
            Visit(inline);
            return used;

            void Look(string text)
            {
                if (string.IsNullOrEmpty(text)) return;
                for (int i = 0; i < ControllerNames.Length; i++)
                    used[i] |= text.Contains(ControllerNames[i], StringComparison.OrdinalIgnoreCase);
            }

            void Visit(MarkupElement element)
            {
                if (!seen.Add(element)) return;
                Look(element.Name);
                foreach (MarkupAttribute attribute in element.Attributes)
                {
                    Look(attribute.Name);
                    Look(attribute.Value?.Value);
                }
                foreach (MarkupNode child in element.Children)
                {
                    if (child is MarkupElement inner) Visit(inner);
                    else if (child is MarkupText text) Look(text.Value);
                    else if (child is MarkupComment) continue;
                    // Anything else (a node this doesn't know): every part counts as named.
                    else Array.Fill(used, true);
                }
                foreach (MarkupElement block in element.FunctionBlocks) Visit(block);
            }
        }

        /// <summary>The value of <see cref="ControllerNames"/>[<paramref name="at"/>] for a request.</summary>
        private static object ControllerValue(ScriptMap request, int at) => at switch
        {
            0 => request,
            1 => request[RouteRequestFields.Json.Name],
            2 => request["json"] ?? request["body"],
            3 => request["query"],
            4 => request["form"],
            5 => request.GetValueOrDefault(RequestFields.Files.Name) ?? new ScriptMap(),
            6 => request[RouteRequestFields.Input.Name],
            7 => request["headers"],
            _ => request["cookies"],
        };

        // Cache indexes and names only. A scope can escape via a closure, so
        // its value array must always belong to that invocation.
        internal sealed class InlineBindings
        {
            private readonly string[] names;
            private readonly int[] sources;
            private readonly string[] pathNames;

            internal InlineBindings(Route route, ScriptMap parameters)
            {
                bool[] used = NamesIn(route.Inline);
                pathNames = parameters.Keys.ToArray();
                var keys = new List<string>();
                var indexes = new List<int>();
                for (int i = 0; i < used.Length; i++)
                    if (used[i])
                    {
                        keys.Add(ControllerNames[i]);
                        indexes.Add(i);
                    }
                foreach (var key in pathNames)
                {
                    int at = keys.IndexOf(key);
                    if (at >= 0) indexes[at] = -1;
                    else
                    {
                        keys.Add(key);
                        indexes.Add(-1);
                    }
                }
                names = keys.ToArray();
                sources = indexes.ToArray();
            }

            internal bool Fits(ScriptMap parameters)
            {
                if (parameters.Count != pathNames.Length) return false;
                int i = 0;
                foreach (var pair in parameters)
                    if (pair.Key != pathNames[i++]) return false;
                return true;
            }

            internal void Bind(Scope scope, ScriptMap request, ScriptMap parameters)
            {
                if (names.Length == 0) return;
                var values = new object[names.Length];
                for (int i = 0; i < values.Length; i++)
                    values[i] = sources[i] < 0 ? parameters[names[i]] : ControllerValue(request, sources[i]);
                scope.DeclareFresh(names, values);
            }
        }

        // Only for internal lookups. Views and scripts always receive the request's own map.
        private static readonly ScriptMap NoParameters = new ScriptMap();

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<object> CallController(RequestContext ctx, Interpreter interpreter, Route route, ScriptMap request, bool allowAsync)
        {
            var parameters = (ScriptMap)request.ReadUnlessEmptyMap("params", NoParameters);
            if (route.Socket != null) return ctx.Upgrading ? SocketAccepted : ctx.App.UpgradeRequired(ctx);
            if (route.View != null) return ctx.RenderView(route.View, (ScriptMap)request["params"]);
            if (route.RedirectTo != null) return HttpPackage.Redirect(route.RedirectTo, route.RedirectStatus);

            if (route.Inline != null)
            {
                var plan = route.Bindings ??= new InlineBindings(route, parameters);
                // Middleware may have replaced the parameters or changed their keys.
                if (!plan.Fits(parameters)) plan = new InlineBindings(route, parameters);
                Scope scope = route.Scope.Child();
                plan.Bind(scope, request, parameters);
                try
                {
                    var body = route.Inline.Children;
                    ControlSignal signal;
                    if (allowAsync && interpreter.PlanFor(body, route.Module) is { } execution)
                    {
                        // Direct returns need no ReturnSignal, even when the value is null.
                        var result = await execution.RunBody(scope);
                        if (result.Returned) return result.Value;
                        signal = result.Signal;
                    }
                    else signal = interpreter.ExecuteNodesSignalled(body, scope, route.Module);
                    if (signal is ReturnSignal returned) return returned.Value;
                    if (signal != null) throw signal;
                }
                catch (ReturnSignal r)
                {
                    return r.Value;
                }
                return null;
            }

            // The controller's parameters that name a path parameter (which wins a clash) or a part of the request, in
            // its order. Only those are read: most controllers name one or two, or none.
            // A plain positional call can bind directly from the captured path or an untyped request field.
            // Conversion failures and record lookup still use the diagnostic path below.
            if (route.Controller is UserFunction single && single.Parameters.Count <= 1 &&
                route.Can == null && interpreter.Options.Debugger == null)
            {
                object[] args = Array.Empty<object>();
                if (single.Parameters.Count == 1)
                {
                    Parameter parameter = single.Parameters[0];
                    object value = null;
                    if (parameters.TryGetValue(parameter.Name, out object raw))
                        value = parameter.Type == null ? raw : Shapes.PlainRequestId(raw, TypeRef.Parse(parameter.Type), single.Module);
                    else if (parameter.Type == null && Array.IndexOf(ControllerNames, parameter.Name) is int at and >= 0)
                        value = ControllerValue(request, at);
                    args = value == null ? null : [value];
                }
                if (args != null && single.CanCallPlain(args))
                    return allowAsync ? await interpreter.CallPlainAsync(single, args) : interpreter.CallPlain(single, args);
            }
            ScriptMap named = null;
            if (route.Controller is UserFunction or Lambda)
            {
                named = new ScriptMap(route.Controller is UserFunction f ? f.Parameters.Count : ((Lambda)route.Controller).Parameters.Count);
                if (route.Controller is UserFunction fn)
                    foreach (Parameter parameter in fn.Parameters) Take(parameter.Name);
                else
                    foreach (string name in ((Lambda)route.Controller).Parameters) Take(name);

                void Take(string name)
                {
                    if (parameters.TryGetValue(name, out object fromPath)) named.TryAdd(name, fromPath);
                    else if (Array.IndexOf(ControllerNames, name) is int at and >= 0) named.TryAdd(name, ControllerValue(request, at));
                }
            }
            if (route.Controller is UserFunction typed) CheckTypedParameters(ctx, interpreter, typed, named, parameters);
            CheckCan(ctx, interpreter, route, parameters);
            if (named != null && route.Controller is UserFunction whole && PlainArguments(whole, named) is object[] inOrder && interpreter.Options.Debugger == null && whole.CanCallPlain(inOrder))
                return allowAsync ? await interpreter.CallPlainAsync(whole, inOrder) : interpreter.CallPlain(whole, inOrder);
            return named == null ? interpreter.Call(route.Controller, new object[] { request }) : interpreter.Call(route.Controller, Array.Empty<object>(), named);
        }

        /// <summary>
        /// The usual controller (<c>fn user(id: int)</c>) gets a value for every parameter: those values in its order, to
        /// call it the way a script calls a function. Null when any parameter has none (it takes its default the usual way).
        /// </summary>
        private static object[] PlainArguments(UserFunction fn, ScriptMap named)
        {
            if (named.Count != fn.Parameters.Count) return null;
            var values = new object[named.Count];
            int i = 0;
            foreach (var kv in named)
            {
                if (!string.Equals(kv.Key, fn.Parameters[i].Name, StringComparison.Ordinal)) return null;
                values[i++] = kv.Value;
            }
            return values;
        }

        /// <summary>
        /// A route's <c>can:</c>, asked before the controller runs: about the one record its typed path parameters
        /// name, or for a Resource with a model about the record its key names (the model itself for create).
        /// </summary>
        private static void CheckCan(RequestContext ctx, Interpreter interpreter, Route route, ScriptMap pathParams)
        {
            if (route.Can == null) return;
            var call = new CallContext(interpreter, "authorize", Array.Empty<object>(), scope: route.Scope, module: route.Module);
            object target;
            if (route.CanModel != null && route.CanParameter == null)
            {
                target = route.CanModel;
            }
            else if (route.CanModel != null && ctx.Bound.TryGetValue(route.CanParameter, out Record held) && held.Type.IsA(route.CanModel))
            {
                target = held;
            }
            else if (route.CanModel != null)
            {
                ((IRecordKind)route.CanModel.Tag).TryFind(call, route.CanModel, pathParams[route.CanParameter], out target);
                ctx.Bound[route.CanParameter] = (Record)target;
            }
            else
            {
                var records = ctx.Bound.Values.Distinct().ToList();
                if (records.Count != 1)
                {
                    throw new KScriptException(records.Count == 0
                        ? $"can: {route.Can} needs a model in the route {route.Pattern}: type a path parameter of the controller, such as fn {route.Can}(post: Post)."
                        : $"can: {route.Can} can't tell which record to ask about: the route {route.Pattern} holds {string.Join(" and ", ctx.Bound.Keys)}. Call @authorize({route.Can}, ...) in the controller for the one you mean.", ErrorTypes.Http);
                }
                target = records[0];
            }
            Policies.Authorize(call, route.Can, target);
        }

        /// <summary>
        /// Maps request data into a controller's typed parameters before it runs: <c>params="json: NewPerson"</c>
        /// turns the body into a NewPerson record. Data that doesn't fit is the client's mistake, so it is answered
        /// with 422 and every problem (or 404 for a path parameter), instead of a 500 from inside the controller.
        /// </summary>
        private static void CheckTypedParameters(RequestContext ctx, Interpreter interpreter, UserFunction fn, ScriptMap named, ScriptMap pathParams)
        {
            foreach (Parameter p in fn.Parameters)
            {
                if (p.Type == null || !named.TryGetValue(p.Name, out object value)) continue;
                bool fromPath = pathParams.ContainsKey(p.Name);
                TypeRef parsed = TypeRef.Parse(p.Type);
                // The usual typed path parameter, an id: its digits are the number, with nothing to describe or look up.
                if (fromPath && Shapes.PlainRequestId(value, parsed, fn.Module) is double id)
                {
                    named[p.Name] = id;
                    continue;
                }
                string what = fromPath ? $"The {{{p.Name}}} in the path" : p.Name switch
                {
                    "json" or "body" => "The request body",
                    "query" => "The query string",
                    "form" => "The form",
                    "files" => "The uploaded files",
                    "input" => "The request's input",
                    _ => $"The request's {p.Name}",
                };
                // A path parameter typed with a model is the record its key names: fn show(post: Post) on /posts/{post}.
                if (fromPath && parsed is { IsSimple: true, IsBuiltIn: false } t && Shapes.Resolve(t, fn.Closure, fn.Module) is RecordType { Tag: IRecordKind kind } type
                    && kind.TryFind(new CallContext(interpreter, p.Name, Array.Empty<object>(), scope: fn.Closure, module: fn.Module), type, value, out object found))
                {
                    named[p.Name] = found;
                    if (found is Record record) ctx.Bound[p.Name] = record;
                    continue;
                }
                try
                {
                    named[p.Name] = Shapes.ConvertRequest(interpreter, value, p.Type, what, fn.Closure, fn.Module);
                }
                catch (KScriptException ex) when (ex.Type == "Shape" || ex.Type == "Type" || ex.Type == "Argument")
                {
                    if (fromPath) throw new HttpAbortSignal(ctx.ErrorResponse(404, ex.Message));
                    HttpResponse response = ctx.ErrorResponse(422, ex.Message);
                    if (response.ContentType.StartsWith("application/json", StringComparison.Ordinal))
                    {
                        var body = new ScriptMap { ["error"] = ex.Message, ["status"] = 422.0 };
                        if (ex.Fields.TryGetValue("problems", out object problems)) body["problems"] = problems;
                        response = HttpResponse.Json(body, 422);
                    }
                    throw new HttpAbortSignal(response);
                }
            }
        }

        private static PageResult ToPage(HttpResponse response, string method)
        {
            var page = new PageResult
            {
                Status = response.Status,
                Body = method == "HEAD" ? string.Empty : response.Body ?? string.Empty,
                BodyBytes = method == "HEAD" ? null : response.BodyBytes,
                ContentType = response.ContentType ?? "text/plain; charset=utf-8",
            };
            if (!response.HasHeaders) return page;
            foreach (var h in response.Headers)
            {
                // Set-Cookie goes out once per cookie, so it joins the cookies the session adds.
                if (string.Equals(h.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    page.Cookies.AddRange(Values.Unwrap(h.Value) is List<object> list ? list.Select(Values.ToStr) : new[] { Values.ToStr(h.Value) });
                else page.Headers[h.Key] = Values.ToStr(h.Value);
            }
            return page;
        }

        /// <summary>The paths of the OpenAPI document and its page, served while <see cref="ServesOpenApi"/>.</summary>
        public static readonly string[] OpenApiPaths = { "/_openapi.json", "/_openapi.yaml", "/_api" };

        /// <summary>/_openapi.json, /_openapi.yaml or the /_api page; null for any other path.</summary>
        public PageResult OpenApiPage(string path, RouteTable table)
        {
            path = path.TrimEnd('/');
            if (!OpenApiPaths.Contains(path, StringComparer.Ordinal)) return null;
            if (path == "/_api") return new PageResult { Body = OpenApiViewer.Page(Settings.OpenApi.Title ?? Project?.Name) };
            ScriptMap document = OpenApi.Document(this, table, Project);
            var result = path.EndsWith(".json", StringComparison.Ordinal)
                ? new PageResult { ContentType = "application/json; charset=utf-8", Body = OpenApi.ToJson(document) }
                : new PageResult { ContentType = "application/yaml; charset=utf-8", Body = OpenApi.ToYaml(document) };
            result.Headers["Access-Control-Allow-Origin"] = "*";
            result.Headers["Cache-Control"] = "no-cache";
            return result;
        }

        private PageResult ErrorPage(KScriptException ex) =>
            Failed(PageServer.ErrorPage(new PageException(ex.Location != null ? $"{ex.Location}: {ex.Message}" : ex.Message), !PageSite.HideErrorDetails), ex);

        private KScript.Caching.CacheStore throttleStore;

        /// <summary>
        /// The cache store the throttle middleware counts in when http.throttle.store is file, database or redis, so the
        /// counts last across restarts or are shared by every server. Null for memory: the counts below.
        /// </summary>
        internal KScript.Caching.CacheStore ThrottleStore
        {
            get
            {
                if (Settings.ThrottleStore is not ("file" or "database" or "redis")) return null;
                lock (throttle)
                {
                    if (throttleStore != null) return throttleStore;
                    string app = AppFolders.CleanName(AppFolders.AppNameFor(projectRoot, null));
                    return throttleStore = Settings.ThrottleStore switch
                    {
                        "file" => new KScript.Caching.FileCacheStore("throttle", Path.Combine(AppFolders.Folder(app, "cache"), "kscript-cache", "throttle")),
                        "redis" => KScript.Caching.RedisCacheStore.For(AppFolders.TestHost ?? new KScriptHost(null) { WorkingDirectory = projectRoot }, projectRoot, app, "throttle"),
                        _ => KScript.Caching.DatabaseCacheStore.For(projectRoot, app, "throttle"),
                    };
                }
            }
        }

        internal bool Throttle(string key, int limit, double seconds, out int remaining, out double retryAfter)
        {
            if (ThrottleStore is KScript.Caching.CacheStore store)
            {
                DateTime at = Clock();
                var (count, expires) = store.Hit("throttle:" + key, at.AddSeconds(seconds));
                remaining = (int)Math.Max(0, limit - count);
                retryAfter = expires is DateTime ends ? Math.Max(0, (ends - at).TotalSeconds) : 0;
                return count <= limit;
            }
            lock (throttle)
            {
                DateTime now = Clock();
                // Counts whose window ended are dropped now and then, so one entry per visitor doesn't stay forever.
                longestThrottle = Math.Max(longestThrottle, seconds);
                if ((now - throttlePruned).TotalSeconds >= 60 || now < throttlePruned)
                {
                    throttlePruned = now;
                    foreach (string old in throttle.Where(e => (now - e.Value.Start).TotalSeconds >= longestThrottle).Select(e => e.Key).ToList())
                        throttle.Remove(old);
                }
                if (!throttle.TryGetValue(key, out var entry) || (now - entry.Start).TotalSeconds >= seconds) entry = (now, 0);
                entry.Count++;
                throttle[key] = entry;
                remaining = Math.Max(0, limit - entry.Count);
                retryAfter = Math.Max(0, seconds - (now - entry.Start).TotalSeconds);
                return entry.Count <= limit;
            }
        }

        #endregion

        #region Listing

        /// <summary>The route table as a plain table (method, path, name, what answers it, middleware, file), for coding agents' docs.</summary>
        public static string Describe(RouteTable table, string siteRoot)
        {
            var rows = table.Routes.Select(r => new[]
            {
                r.MethodText,
                r.Pattern.Path,
                r.Name ?? string.Empty,
                r.Target,
                string.Join(", ", r.Middleware),
                r.File != null ? Path.GetRelativePath(siteRoot, r.File).Replace('\\', '/') + ":" + r.Line : string.Empty,
            }).ToList();
            var header = new[] { "METHOD", "PATH", "NAME", "ANSWERED BY", "MIDDLEWARE", "FILE" };
            int[] widths = header.Select((h, i) => Math.Max(h.Length, rows.Count == 0 ? 0 : rows.Max(r => r[i].Length))).ToArray();
            var sb = new StringBuilder();
            void Line(string[] cells) => sb.AppendLine(string.Join("  ", cells.Select((c, i) => i == cells.Length - 1 ? c : c.PadRight(widths[i]))).TrimEnd());
            Line(header);
            foreach (var row in rows) Line(row);
            return sb.ToString();
        }

        /// <summary>
        /// The route table as text, for <c>kscript routes</c>, laid out like artisan route:list: the method, the path,
        /// dots, then the route's name and what answers it. <paramref name="verbose"/> adds each route's middleware and
        /// the file and line it is declared on.
        /// </summary>
        public static string Print(RouteTable table, string siteRoot, KScript.Output.CliOutput cli = null, bool verbose = true)
        {
            var text = new StringWriter { NewLine = "\n" };
            cli = cli == null ? new KScript.Output.CliOutput(text, colour: false) : new KScript.Output.CliOutput(text, cli.Style.Enabled, cli.Width);
            var style = cli.Style;
            string Methods(Route r) => r.MethodText;
            int methodWidth = table.Routes.Count == 0 ? 3 : table.Routes.Max(r => Methods(r).Length);

            string Colour(string method) => method switch
            {
                "GET" => style.Blue(method),
                "HEAD" or "OPTIONS" => style.Gray(method),
                "SOCKET" => style.Magenta(method),
                "POST" or "PUT" or "PATCH" => style.Yellow(method),
                _ => style.Red(method),
            };

            cli.NewLine();
            foreach (Route r in table.Routes)
            {
                string methods = KScript.Output.CliStyle.Pad(string.Join(style.Gray("|"), Methods(r).Split('|').Select(Colour)), methodWidth);
                string path = Regex.Replace(r.Pattern.Path, @"\{[^}]+\}", m => style.Yellow(m.Value));
                string answer = r.Name != null ? $"{r.Name} {style.Gray("›")} {style.Gray(r.Target)}" : style.Gray(r.Target);
                cli.TwoColumn($"{methods}  {path}", answer);
                if (!verbose) continue;
                string pad = new string(' ', methodWidth + 4);
                if (r.Middleware.Count > 0) cli.Line($"{pad}{style.Gray("⇂ " + string.Join(", ", r.Middleware))}");
                if (r.File != null) cli.Line($"{pad}{style.Gray("⇂ " + Path.GetRelativePath(siteRoot, r.File).Replace('\\', '/') + ":" + r.Line)}");
            }
            cli.NewLine();
            string count = $"Showing [{table.Routes.Count}] route{(table.Routes.Count == 1 ? string.Empty : "s")}";
            cli.Line(KScript.Output.CliStyle.PadLeft(style.Bold(count), cli.Width - 2));
            return text.ToString();
        }

        #endregion
    }
}
