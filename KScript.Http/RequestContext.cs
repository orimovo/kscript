using KScript.Auth;
using KScript.Pages;
using KScript.Projects;
using KScript.Runtime;

namespace KScript.Http
{
    /// <summary>
    /// One request (or one listing of the routes): the route table the route files build, the group stack while they
    /// run, and the request itself. Kept in <see cref="KScriptHost.Items"/> under <see cref="HttpPackage.ContextKey"/>.
    /// </summary>
    internal sealed class RequestContext
    {
        internal sealed class Frame
        {
            public string Prefix = "/";
            public List<MiddlewareRef> Middleware = new List<MiddlewareRef>();
            public string NamePrefix = string.Empty;
            public bool? Api;

            /// <summary>
            /// Middleware names not looked up yet. They are resolved at the first route inside, after the file's
            /// imports have run, so <c>&lt;KScript.Routes middleware="my_check"&gt;</c> can use an imported function.
            /// </summary>
            public string Pending;
        }

        private List<Frame> Frames => field ??= new List<Frame>();

        public RequestContext(HttpApp app, ScriptMap request)
        {
            App = app;
            Request = request;
        }

        public static RequestContext Current(KScriptHost host) =>
            host != null && host.Items.TryGetValue(HttpPackage.ContextKey, out object value) ? value as RequestContext : null;

        public HttpApp App { get; }

        private AuthRequest auth;

        /// <summary>The request's session and signed-in user (KScript.Auth), read when first needed.</summary>
        public AuthRequest Auth => auth ??= AuthRequest.For(Request, App.Auth);

        private Func<AuthRequest> authSource;

        /// <summary>
        /// What a script's host holds for <see cref="Auth"/>: it is made the first time a script asks for it, so a
        /// request that never touches the session keeps nothing for it.
        /// </summary>
        public Func<AuthRequest> AuthSource => authSource ??= () => Auth;
        public HttpSettings Settings => App.Settings;
        /// <summary>The routes: built by this context's run of the route files, or a warm worker's, which this request uses.</summary>
        public RouteTable Table { get => field ??= new RouteTable(); set; }
        public ScriptMap Request { get; }

        /// <summary>True for a WebSocket handshake to a Socket route: its middleware decide whether the socket opens.</summary>
        public bool Upgrading { get; init; }

        /// <summary>Headers for the controller's answer, set before it exists: @etag() puts the ETag here.</summary>
        public ScriptMap ResponseHeaders => responseHeaders ??= new ScriptMap(StringComparer.OrdinalIgnoreCase);
        private ScriptMap responseHeaders;

        internal HttpResponse Answer(object value)
        {
            HttpResponse response = HttpResponse.From(value);
            if (responseHeaders != null)
                foreach (var header in responseHeaders) response.Headers.TryAdd(header.Key, header.Value);
            return response;
        }

        /// <summary>The records the route's path parameters name, once found: a typed controller parameter or @inject() finds each once.</summary>
        public Dictionary<string, Record> Bound => field ??= new Dictionary<string, Record>(StringComparer.Ordinal);

        /// <summary>
        /// The route's source for <see cref="Injection"/>: the record already found under the name, else the record
        /// the path parameter of that name is the key of, else (when no name was written) the route's one record of
        /// the model.
        /// </summary>
        public static bool Inject(InjectRequest request, out object record)
        {
            record = null;
            RequestContext ctx = Current(request.Call.Host);
            if (ctx?.Route == null) return false;
            string model = request.Type.Name;
            string name = request.Name;
            var parameters = (ScriptMap)ctx.Request["params"];
            if (ctx.Bound.TryGetValue(name, out Record held) && !SameModel(held.Type, request.Type))
                throw request.Call.Error($"The route's {{{name}}} is a {held.Type.Name}, not a {model}.", ErrorTypes.Context);
            if (held == null && !parameters.ContainsKey(name))
            {
                if (request.Named)
                    throw request.Call.Error($"The route {ctx.Route.Pattern} has no {{{name}}} to take a {model} from.", ErrorTypes.Context);
                var same = ctx.Bound.Where(b => SameModel(b.Value.Type, request.Type)).ToList();
                if (same.Count != 1)
                {
                    throw request.Call.Error(same.Count > 1
                        ? $"The route {ctx.Route.Pattern} holds more than one {model} ({string.Join(", ", same.Select(b => b.Key))}). Say which with @inject(from: {same[0].Key})."
                        : $"The route {ctx.Route.Pattern} holds no {model}: it has no {{{name}}}, and no parameter typed {model}. Pass one, such as {model}->find($id).", ErrorTypes.Context);
                }
                (name, held) = (same[0].Key, same[0].Value);
            }
            // A view runs apart from its controller, so there the model is declared again: the record is found for it.
            if (held != null && held.Type.IsA(request.Type)) record = held;
            else if (ctx.Found.TryGetValue((name, request.Type), out Record again)) record = again;
            else
            {
                record = request.Find(parameters[name]);
                ctx.Found[(name, request.Type)] = (Record)record;
                ctx.Bound.TryAdd(name, (Record)record);
            }
            return true;
        }

        private Dictionary<(string, RecordType), Record> Found => field ??= new Dictionary<(string, RecordType), Record>();

        /// <summary>True for one model, also when a view's own run declared it again from the same file.</summary>
        private static bool SameModel(RecordType held, RecordType wanted) =>
            held.IsA(wanted) || (held.Name == wanted.Name && held.Module?.Path != null && held.Module.Path == wanted.Module?.Path);

        /// <summary>The route being answered, once one matched.</summary>
        public Route Route { get; set; }

        /// <summary>The route file being run, with its prefix and whether it holds API routes.</summary>
        public HttpApp.RouteFileInfo File { get; set; }

        private PageContext page;

        public LiveEvent Live { get; set; }

        /// <summary>The page engine's state for this request, for @view().</summary>
        /// <summary>The page runtime the worker's last request left, for this one's views to use again.</summary>
        internal object KeptPageRuntime { get; set; }

        /// <summary>The page runtime for the worker's next request (see <see cref="PageContext.TakeRuntime"/>).</summary>
        internal object TakePageRuntime() => page == null ? KeptPageRuntime : page.TakeRuntime();

        public PageContext Page
        {
            get
            {
                if (page != null) return page;
                page = new PageContext(App.SiteRoot, Request)
                {
                    KeptRuntime = KeptPageRuntime,
                    Live = Live,
                    HostItems = { [HttpPackage.ContextKey] = this, [AuthRequest.HostKey] = AuthSource },
                    StartupConfig = App.StartupConfig,
                    RoutedLiveProof = () => PageLive.Sign(new ScriptMap(), LiveProofScope),
                    LiveUnavailable = LiveUnavailable,
                };
                // The page has it now. A new runtime's host holds this request, so kept here too it would hold the last one.
                KeptPageRuntime = null;
                return page;
            }
        }

        /// <summary>True for a page file answered by its address: any method renders it, so a GET can always render it again.</summary>
        public bool FilePage { get; init; }

        /// <summary>
        /// A live block calls back by rendering the page's GET again. Why that can't work for this request, or null:
        /// a view answered for a POST (or PUT, DELETE...) at an address with no GET route has nothing to render again.
        /// </summary>
        private string LiveUnavailable()
        {
            string method = Values.ToStr(Request.GetValueOrDefault("method"));
            string path = Values.ToStr(Request.GetValueOrDefault("path"));
            if (FilePage || method is "GET" or "HEAD" || Table.Match("GET", path)?.Route != null) return null;
            return $"This page answers {method} {path}, and <live> blocks call back with GET {path}, which has no route. " +
                   $"Redirect to a GET page after handling the {method}, or add a GET route for {path} that shows the same view.";
        }

        internal string LiveProofScope => "GET\0" + App.SiteRoot + "\0" + Values.ToStr(Request["url"]) + "\0" + Auth.CsrfToken;

        public Frame Top => Frames.Count > 0 ? Frames[^1] : throw new KScriptException($"Routes must be inside <KScript.Routes>.", ErrorTypes.Http);

        public void Push(string prefix, string middleware, string namePrefix, bool? api)
        {
            if (Frames.Count == 0)
            {
                // The file itself: api.* files sit under /api and answer errors with JSON. The middleware in
                // kscript.json's http.middleware runs first, for every route.
                Frames.Add(new Frame { Prefix = RoutePattern.Normalise(File?.Prefix), Api = File?.Api, Pending = string.Join(",", Settings.Middleware) });
            }
            Frames.Add(new Frame
            {
                Prefix = RoutePattern.Join(Frames.Count > 0 ? Top.Prefix : "/", prefix ?? "/"),
                Pending = middleware,
                NamePrefix = (Frames.Count > 0 ? Top.NamePrefix : string.Empty) + (namePrefix?.Trim() ?? string.Empty),
                Api = api,
            });
        }

        public void Pop()
        {
            Frames.RemoveAt(Frames.Count - 1);
            if (Frames.Count == 1) Frames.Clear();
        }

        public string Prefix => Top.Prefix;

        public string NamePrefix => Top.NamePrefix;

        /// <summary>The middleware of every enclosing file and group, outermost first.</summary>
        public IEnumerable<MiddlewareRef> MiddlewareFor(ElementRun run)
        {
            foreach (Frame frame in Frames.Where(f => f.Pending != null))
            {
                string names = frame.Pending;
                frame.Pending = null;
                frame.Middleware.InsertRange(0, HttpPackage.ResolveMiddleware(run, names));
            }
            return Frames.SelectMany(f => f.Middleware).ToList();
        }

        public bool Api => Frames.AsEnumerable().Reverse().Select(f => f.Api).FirstOrDefault(a => a != null) ?? false;

        public void Add(ElementRun run, Route route)
        {
            try
            {
                Table.Add(route);
            }
            catch (KScriptException ex)
            {
                throw run.Error(ex.Words, route.Name != null ? "name" : null, ErrorTypes.Http);
            }
        }

        /// <summary>
        /// Renders a view: <c>people/show</c> is views/people/show.html (or .md), else people/show.html in the site
        /// folder. The data become the page's variables; the page still sees <c>$request</c>. A <paramref name="locale"/>
        /// (the controller's locale(set:)) is the one the page is drawn in, ahead of the request's.
        /// </summary>
        public HttpResponse RenderView(string name, IReadOnlyDictionary<string, object> data, bool fromController = false, string locale = null)
        {
            string file = App.FindView(name)
                ?? throw new KScriptException($"There is no view '{name}'. Looked for {string.Join(", ", App.ViewCandidates(name))} in the site folder.", ErrorTypes.FileNotFound);
            Page.CanWriteLiveFiles = fromController && Settings.WriteFiles;
            object pathLocale = Page.Request.GetValueOrDefault("locale");
            if (locale != null) Page.Request["locale"] = locale;
            PageResult result;
            try
            {
                result = PageRenderer.RenderFile(Page, file, Route == null ? null : (Request["params"] as ScriptMap), data);
            }
            finally
            {
                if (locale != null)
                {
                    if (pathLocale != null) Page.Request["locale"] = pathLocale;
                    else Page.Request.Remove("locale");
                }
            }
            var response = new HttpResponse(result.Status, result.Body, result.ContentType) { BodyBytes = result.BodyBytes };
            foreach (var h in result.Headers) response.Headers[h.Key] = h.Value;
            return response;
        }

        /// <summary>An error answer: JSON for API routes, a short HTML page otherwise.</summary>
        public HttpResponse ErrorResponse(int status, string message)
        {
            bool api = Route?.Api ?? App.IsApiPath(Values.ToStr(Request.TryGetValue("path", out object p) ? p : "/"));
            string text = message ?? HttpPackage.ReasonPhrase(status);
            if (api)
                return HttpResponse.Json(new ScriptMap { ["error"] = text, ["status"] = (double)status }, status);
            return new HttpResponse(status,
                "<!doctype html><meta charset=\"utf-8\"><title>" + Values.HtmlEscape(HttpPackage.ReasonPhrase(status)) + "</title>"
                + "<style>body{font:15px/1.5 system-ui,sans-serif;margin:40px;color:#222}</style>"
                + $"<h1>{status} {Values.HtmlEscape(HttpPackage.ReasonPhrase(status))}</h1>"
                + (message != null ? $"<p>{Values.HtmlEscape(message)}</p>" : string.Empty));
        }
    }
}
