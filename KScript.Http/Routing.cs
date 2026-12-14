using System.Text;
using System.Text.RegularExpressions;

using KScript.Runtime;
using KScript.Syntax.Markup;
using KScript.Syntax.Text;

namespace KScript.Http
{
    /// <summary>
    /// A route path such as <c>/people/{id}</c>: literal segments, <c>{name}</c> parameters, optional
    /// <c>{name?}</c> parameters and a final catch-all <c>{name*}</c>, with optional constraints from
    /// <c>where="id: number"</c>.
    /// </summary>
    public sealed class RoutePattern
    {
        private sealed class Segment
        {
            public string Literal;
            public string Param;
            public bool Optional;
            public bool CatchAll;
            /// <summary>Whether a value fits the parameter's <c>where</c> rule; null when it has none.</summary>
            public Func<ReadOnlySpan<char>, bool> Constraint;
        }

        /// <summary>Words that name a common constraint in <c>where</c>.</summary>
        public static readonly IReadOnlyDictionary<string, string> NamedConstraints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["number"] = @"-?[0-9]+(\.[0-9]+)?",
            ["int"] = @"-?[0-9]+",
            ["alpha"] = @"[A-Za-z]+",
            ["alnum"] = @"[A-Za-z0-9]+",
            ["slug"] = @"[a-z0-9]+(-[a-z0-9]+)*",
            ["uuid"] = @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        };

        /// <summary>
        /// Checks for the named constraints that match just as their patterns above do, without a regular
        /// expression: a route such as /users/{id} with <c>where: 'id: int'</c> checks every request.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, Func<ReadOnlySpan<char>, bool>> SpanChecks = new Dictionary<string, Func<ReadOnlySpan<char>, bool>>(StringComparer.OrdinalIgnoreCase)
        {
            ["number"] = NamedMatch.Number,
            ["int"] = NamedMatch.Int,
            ["alpha"] = NamedMatch.Alpha,
            ["alnum"] = NamedMatch.Alnum,
            ["slug"] = NamedMatch.Slug,
            ["uuid"] = NamedMatch.Uuid,
        };

        internal static readonly IReadOnlyDictionary<string, Func<string, bool>> NamedChecks =
            SpanChecks.ToDictionary(pair => pair.Key, pair => new Func<string, bool>(text => pair.Value(text)), StringComparer.OrdinalIgnoreCase);

        private readonly string[] singleCapture;
        private readonly List<Segment> segments = new List<Segment>();

        public RoutePattern(string path, string where = null)
        {
            Path = Normalise(path);
            Dictionary<string, Func<ReadOnlySpan<char>, bool>> constraints = ParseWhere(where, rules);
            var parts = Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length > 2 && part[0] == '{' && part[^1] == '}')
                {
                    string name = part.Substring(1, part.Length - 2).Trim();
                    var seg = new Segment();
                    if (name.EndsWith("?", StringComparison.Ordinal)) { seg.Optional = true; name = name[..^1]; }
                    else if (name.EndsWith("*", StringComparison.Ordinal)) { seg.CatchAll = true; name = name[..^1]; }
                    if (name.Length == 0 || !name.All(c => char.IsLetterOrDigit(c) || c == '_'))
                        throw new KScriptException($"'{part}' in the route {Path} isn't a parameter. Write {{name}}, {{name?}} or {{name*}}.", ErrorTypes.Http);
                    if (seg.CatchAll && i != parts.Length - 1)
                        throw new KScriptException($"{{{name}*}} takes the rest of the path, so it must come last in {Path}.", ErrorTypes.Http);
                    if (seg.Optional && parts.Skip(i + 1).Any(p => !p.EndsWith("?}", StringComparison.Ordinal)))
                        throw new KScriptException($"Only the last parts of {Path} can be optional.", ErrorTypes.Http);
                    if (Parameters.Contains(name))
                        throw new KScriptException($"{{{name}}} is used twice in {Path}.", ErrorTypes.Http);
                    seg.Param = name;
                    seg.Constraint = constraints.TryGetValue(name, out Func<ReadOnlySpan<char>, bool> check) ? check : null;
                    Parameters.Add(name);
                    segments.Add(seg);
                }
                else
                {
                    if (part.Contains('{') || part.Contains('}'))
                        throw new KScriptException($"'{part}' in the route {Path}: a parameter is a whole part of the path, such as /people/{{id}}.", ErrorTypes.Http);
                    segments.Add(new Segment { Literal = part });
                }
            }
            if (Parameters.Count == 1) singleCapture = [Parameters[0]];
            foreach (string name in constraints.Keys.Where(k => !Parameters.Contains(k)))
                throw new KScriptException($"where names '{name}', but {Path} has no {{{name}}}.", ErrorTypes.Http);
        }

        public string Path { get; }

        public List<string> Parameters { get; } = new List<string>();

        private readonly Dictionary<string, string> rules = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>The <c>where</c> rule of each parameter that has one, as written: int, slug or a regular expression.</summary>
        public IReadOnlyDictionary<string, string> Rules => rules;

        /// <summary>True for <c>{name?}</c>.</summary>
        public bool IsOptional(string name) => segments.Any(s => s.Param == name && s.Optional);

        /// <summary>True for <c>{name*}</c>, which takes the rest of the path.</summary>
        public bool IsCatchAll(string name) => segments.Any(s => s.Param == name && s.CatchAll);

        public static string Normalise(string path)
        {
            path = (path ?? "/").Trim().Replace('\\', '/');
            path = "/" + string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries));
            return path;
        }

        /// <summary>Joins a group prefix and a path: /admin + /people = /admin/people, /admin + / = /admin.</summary>
        public static string Join(string prefix, string path)
        {
            string a = Normalise(prefix), b = Normalise(path);
            if (a == "/") return b;
            if (b == "/") return a;
            return a + b;
        }

        /// <summary>Checks route constraints without registering or running a route.</summary>
        public static void ValidateWhere(string path, string where)
        {
            if (path == null) ParseWhere(where, new Dictionary<string, string>(StringComparer.Ordinal));
            else _ = new RoutePattern(path, where);
        }

        private static Dictionary<string, Func<ReadOnlySpan<char>, bool>> ParseWhere(string where, Dictionary<string, string> rules)
        {
            var result = new Dictionary<string, Func<ReadOnlySpan<char>, bool>>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(where)) return result;
            string text = where.Trim();
            if (text.StartsWith('{') && text.EndsWith('}')) text = text[1..^1];
            // A comma inside a regular expression can be kept together with quotes.
            foreach (string entry in SplitTopLevel(text))
            {
                int colon = entry.IndexOf(':');
                string name = colon < 0 ? string.Empty : entry[..colon].Trim();
                string rule = colon < 0 ? string.Empty : entry[(colon + 1)..].Trim().Trim('\'', '"');
                if (name.Length == 0 || !name.All(c => char.IsLetterOrDigit(c) || c == '_') || rule.Length == 0)
                    throw new KScriptException($"Invalid route constraint '{entry.Trim()}'. Write name: rule pairs such as where: {{ id: int }}.", ErrorTypes.Http);
                if (rules.ContainsKey(name))
                    throw new KScriptException($"where has more than one rule for '{name}'.", ErrorTypes.Http);
                string pattern = NamedConstraints.TryGetValue(rule, out string named) ? named : rule;
                rules[name] = rule;
                try
                {
                    var regex = new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                    result[name] = SpanChecks.TryGetValue(rule, out Func<ReadOnlySpan<char>, bool> check) ? check : regex.IsMatch;
                }
                catch (ArgumentException ex)
                {
                    throw new KScriptException($"where: '{rule}' for {name} isn't a valid pattern ({ex.Message}). Use number, int, alpha, alnum, slug, uuid or a regular expression.", ErrorTypes.Http);
                }
            }
            return result;
        }

        private static IEnumerable<string> SplitTopLevel(string text)
        {
            var sb = new StringBuilder();
            char quote = '\0';
            int depth = 0;
            foreach (char c in text)
            {
                if (quote != '\0') { if (c == quote) quote = '\0'; sb.Append(c); continue; }
                if (c == '\'' || c == '"') { quote = c; sb.Append(c); continue; }
                if (c == '[' || c == '(' || c == '{') depth++;
                if (c == ']' || c == ')' || c == '}') depth--;
                if (c == ',' && depth == 0) { yield return sb.ToString(); sb.Clear(); continue; }
                sb.Append(c);
            }
            if (sb.ToString().Trim().Length > 0) yield return sb.ToString();
        }

        /// <summary>Matches a request path, giving the parameter values (missing optional ones are null).</summary>
        public bool TryMatch(string requestPath, out ScriptMap values) => TryMatch(PartsOf(requestPath), out values);

        /// <summary>A request path's segments, as <see cref="Normalise"/> would leave them: split once for every route tried.</summary>
        internal static string[] PartsOf(string requestPath)
        {
            string path = requestPath ?? "/";
            // The usual path (no spaces at its ends, no backslash) is cut here, without Split's separator list.
            if (path.Length == 0 || char.IsWhiteSpace(path[0]) || char.IsWhiteSpace(path[^1]) || path.Contains('\\'))
                return path.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            int count = 0;
            for (int i = 0; i < path.Length; i++)
                if (path[i] != '/' && (i == 0 || path[i - 1] == '/')) count++;
            if (count == 0) return Array.Empty<string>();
            var parts = new string[count];
            int at = 0, start = -1;
            for (int i = 0; i <= path.Length; i++)
            {
                if (i < path.Length && path[i] != '/')
                {
                    if (start < 0) start = i;
                    continue;
                }
                if (start >= 0) parts[at++] = path.Substring(start, i - start);
                start = -1;
            }
            return parts;
        }

        // Scan the original path. Only captured values escape the request span.
        // Plain paths cannot contain repeated separators or backslashes.
        internal bool MatchPlain(ReadOnlySpan<char> path, out ScriptMap values)
        {
            values = null;
            foreach (Segment segment in segments)
            {
                if (path.IsEmpty && !segment.Optional && !segment.CatchAll) return false;
                int slash = segment.CatchAll ? -1 : path.IndexOf('/');
                ReadOnlySpan<char> part = slash < 0 ? path : path[..slash];
                path = slash < 0 ? default : path[(slash + 1)..];
                if (segment.Literal != null)
                {
                    if (!part.Equals(segment.Literal, StringComparison.OrdinalIgnoreCase)) return false;
                    continue;
                }
                bool absent = part.IsEmpty && segment.Optional;
                if (!absent && segment.Constraint != null && !segment.Constraint(part)) return false;
                string value = absent ? null : part.ToString();
                if (singleCapture != null) values = ScriptMap.WithInlineRow(singleCapture, value);
                else (values ??= new ScriptMap(Parameters.Count))[segment.Param] = value;
            }
            return path.IsEmpty;
        }

        internal bool TryMatch(string[] parts, out ScriptMap values)
        {
            values = null;
            // A path that can't match (too few or too many parts) is turned away before anything is made.
            if (parts.Length > segments.Count && (segments.Count == 0 || !segments[^1].CatchAll)) return false;
            // Made once a parameter is found: most routes tried don't match, and an app tries each in turn.
            ScriptMap found = null;
            int i = 0;
            foreach (Segment seg in segments)
            {
                if (seg.CatchAll)
                {
                    string rest = string.Join("/", parts.Skip(i));
                    if (seg.Constraint != null && !seg.Constraint(rest)) return false;
                    (found ??= new ScriptMap(segments.Count))[seg.Param] = rest;
                    i = parts.Length;
                    continue;
                }
                if (i >= parts.Length)
                {
                    if (!seg.Optional) return false;
                    (found ??= new ScriptMap(segments.Count))[seg.Param] = null;
                    continue;
                }
                string part = parts[i];
                if (seg.Literal != null)
                {
                    if (!string.Equals(seg.Literal, part, StringComparison.OrdinalIgnoreCase)) return false;
                }
                else
                {
                    if (seg.Constraint != null && !seg.Constraint(part)) return false;
                    (found ??= new ScriptMap(segments.Count))[seg.Param] = part;
                }
                i++;
            }
            if (i != parts.Length) return false;
            values = found ?? new ScriptMap();
            return true;
        }

        /// <summary>Fills in the parameters: /people/{id} with id 3 is /people/3. Values that aren't parameters become the query.</summary>
        public string Url(IReadOnlyDictionary<string, object> values)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var sb = new StringBuilder();
            foreach (Segment seg in segments)
            {
                if (seg.Literal != null)
                {
                    sb.Append('/').Append(seg.Literal);
                    continue;
                }
                used.Add(seg.Param);
                if (values == null || !values.TryGetValue(seg.Param, out object v) || v == null)
                {
                    if (seg.Optional || seg.CatchAll) continue;
                    throw new KScriptException($"The route {Path} needs a value for {seg.Param}.", ErrorTypes.Argument);
                }
                string text = Values.ToStr(v);
                sb.Append('/').Append(seg.CatchAll ? string.Join("/", text.Split('/').Select(Uri.EscapeDataString)) : Uri.EscapeDataString(text));
            }
            string url = sb.Length == 0 ? "/" : sb.ToString();
            var query = values?.Where(kv => !used.Contains(kv.Key) && kv.Value != null).ToList();
            if (query != null && query.Count > 0)
                url += "?" + string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(Values.ToStr(kv.Value))));
            return url;
        }

        public override string ToString() => Path;
    }

    /// <summary>One piece of middleware: a built-in (log, cors, auth, throttle) with an optional argument, or a function.</summary>
    public sealed class MiddlewareRef
    {
        public MiddlewareRef(string name, string argument, ICallable function)
        {
            Name = name;
            Argument = argument;
            Function = function;
        }

        public string Name { get; }
        public string Argument { get; }

        /// <summary>The function, or null for a built-in.</summary>
        public ICallable Function { get; }

        public override string ToString() => Argument != null ? Name + ":" + Argument : Name;
    }

    /// <summary>One route: the HTTP methods and path it answers, and what answers it.</summary>
    public sealed class Route
    {
        /// <summary>Upper case: GET, POST... Empty means any method.</summary>
        public IReadOnlyList<string> Methods { get; init; }
        public RoutePattern Pattern { get; init; }
        public string Name { get; init; }
        public IReadOnlyList<MiddlewareRef> Middleware { get; init; }

        /// <summary>The controller function, or null when the route has a view, a redirect or an inline body.</summary>
        public ICallable Controller { get; init; }

        /// <summary>How the controller was written, such as people.show.</summary>
        public string ControllerName { get; init; }

        public string View { get; init; }
        public string LabelKey { get; init; }
        public Record Data { get; init; }

        public string RedirectTo { get; init; }
        public int RedirectStatus { get; init; } = 302;

        /// <summary>The element whose content is the controller (<c>&lt;Get path="/ping"&gt;&lt;return value="'pong'" /&gt;&lt;/Get&gt;</c>).</summary>
        public MarkupElement Inline { get; init; }

        /// <summary>The element that declared the route (Get, Route...); null for the routes of a Resource.</summary>
        public MarkupElement Element { get; init; }
        public Module Module { get; init; }
        public Scope Scope { get; init; }

        /// <summary>The ability the model's policy must allow before the controller runs (<c>can: update</c>), or null.</summary>
        /// <summary>For a Socket route: the functions that answer its WebSocket's open, messages and close.</summary>
        public SocketHandlers Socket { get; init; }

        public string Can { get; init; }

        /// <summary>For a Resource with a model: the model the ability is asked about, and the path parameter that holds its key.</summary>
        public RecordType CanModel { get; init; }
        public string CanParameter { get; init; }

        /// <summary>True for routes from an API route file: errors are JSON.</summary>
        public bool Api { get; init; }

        public string File { get; init; }
        public int Line { get; init; }

        /// <summary>The route's $request.route_info, made once; each request gets a copy (see RouteCatalog.RequestInfo).</summary>
        internal RouteCatalog.RequestInfoTemplate KeptInfo;

        /// <summary>
        /// For an inline route: which of the request's parts (see HttpApp.ControllerNames) its code could name, worked
        /// out once. A part whose name appears nowhere in the code is never declared, so it isn't looked up either.
        /// </summary>
        internal HttpApp.InlineBindings Bindings;

        public bool Allows(string method)
        {
            if (Methods.Count == 0) return true;
            bool head = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
            for (int i = 0; i < Methods.Count; i++)
                if (string.Equals(Methods[i], method, StringComparison.OrdinalIgnoreCase)
                    || (head && Methods[i] == "GET")) return true;
            return false;
        }

        /// <summary>What answers the route, for <c>kscript routes</c>.</summary>
        public string Target =>
            Socket != null ? Socket.Describe() : ControllerName ?? (View != null ? "view " + View : RedirectTo != null ? "redirect " + RedirectTo : Inline != null ? "inline" : "-");

        /// <summary>The methods as <c>kscript routes</c> shows them: GET|POST, ANY, or SOCKET for a WebSocket route.</summary>
        public string MethodText => Socket != null ? "SOCKET" : Methods.Count == 0 ? "ANY" : string.Join("|", Methods);

        public override string ToString() => $"{MethodText} {Pattern.Path}";
    }

    /// <summary>The result of looking up a request in a route table.</summary>
    public sealed class RouteMatch
    {
        public Route Route { get; init; }
        public ScriptMap Parameters { get; init; }

        /// <summary>When the path matched but not the method: the methods it allows (for 405 and OPTIONS).</summary>
        public IReadOnlyList<string> Allowed { get; init; }

        /// <summary>The first route whose path matched, even if its method didn't.</summary>
        public Route PathRoute { get; init; }

        /// <summary>
        /// Where <see cref="Route"/> is in its table's routes: a table built from the same route files has the same
        /// route there, so a match need not be searched for twice.
        /// </summary>
        public int Index { get; init; } = -1;
    }

    /// <summary>The routes of a site, in the order they were declared. The first route that matches wins.</summary>
    public sealed class RouteTable
    {
        // Public Match must always give callers a fresh mutable parameter map.
        private readonly List<RouteMatch> literals = new();
        private readonly List<Route> routes = new List<Route>();
        private readonly Dictionary<string, Route> named = new Dictionary<string, Route>(StringComparer.Ordinal);

        public IReadOnlyList<Route> Routes => routes;

        public void Add(Route route)
        {
            if (route.Name != null)
            {
                if (named.TryGetValue(route.Name, out Route other))
                    throw new KScriptException($"Two routes are named {route.Name}: {other} and {route}. Route names must be unique.", ErrorTypes.Http);
                named[route.Name] = route;
            }
            literals.Add(route.Pattern.Parameters.Count == 0
                ? new RouteMatch { Route = route, PathRoute = route, Index = routes.Count } : null);
            routes.Add(route);
        }

        internal RouteMatch MatchRequest(string method, string path)
        {
            if (!KScript.Pages.PageSite.IsPlainPath(path)) return null;
            ReadOnlySpan<char> plain = path.AsSpan().Trim().Trim('/');
            bool otherMethod = false;
            for (int i = 0; i < routes.Count; i++)
            {
                Route route = routes[i];
                if (!route.Pattern.MatchPlain(plain, out ScriptMap parameters)) continue;
                if (route.Allows(method))
                    return literals[i] ?? new RouteMatch { Route = route, PathRoute = route, Parameters = parameters, Index = i };
                otherMethod = true;
            }
            // Collect allowed methods only on the OPTIONS / 405 path.
            return otherMethod ? Match(method, path) : null;
        }

        public RouteMatch Match(string method, string path)
        {
            // /\\host and //host are never a route's address (see PageSite.IsPlainPath).
            if (!KScript.Pages.PageSite.IsPlainPath(path)) return null;
            Route pathRoute = null;
            ScriptMap pathParams = null;
            List<string> allowed = null;
            string[] parts = RoutePattern.PartsOf(path);
            for (int i = 0; i < routes.Count; i++)
            {
                Route route = routes[i];
                if (!route.Pattern.TryMatch(parts, out ScriptMap values)) continue;
                if (route.Allows(method)) return new RouteMatch { Route = route, Parameters = values, PathRoute = route, Index = i };
                if (pathRoute == null)
                {
                    pathRoute = route;
                    pathParams = values;
                }
                allowed ??= new List<string>();
                foreach (string m in route.Methods) if (!allowed.Contains(m)) allowed.Add(m);
            }
            if (pathRoute == null) return null;
            allowed ??= new List<string>();
            if (allowed.Contains("GET") && !allowed.Contains("HEAD")) allowed.Add("HEAD");
            return new RouteMatch { Allowed = allowed, PathRoute = pathRoute, Parameters = pathParams };
        }

        /// <summary>
        /// <paramref name="found"/>, a match in <paramref name="from"/>, as this table's: the route at the same place.
        /// Null unless this table was built from the same route files (as many routes, the same path there).
        /// </summary>
        internal RouteMatch Same(RouteMatch found, RouteTable from)
        {
            if (found?.Route == null || from == null || from.routes.Count != routes.Count) return null;
            Route route = routes[found.Index];
            if (route.Pattern.Path != found.Route.Pattern.Path) return null;
            if (found.Parameters == null) return literals[found.Index];
            return new RouteMatch { Route = route, Parameters = found.Parameters, PathRoute = route, Index = found.Index };
        }

        /// <summary>True when a route has this name.</summary>
        public bool Has(string name) => name != null && named.ContainsKey(name);

        public string Url(string name, IReadOnlyDictionary<string, object> values)
        {
            if (!named.TryGetValue(name, out Route route))
            {
                string close = Spelling.Closest(name, named.Keys);
                throw new KScriptException($"There is no route named '{name}'." + (close != null ? $" Did you mean {close}?" : string.Empty), ErrorTypes.Argument);
            }
            return route.Pattern.Url(values);
        }
    }
}
