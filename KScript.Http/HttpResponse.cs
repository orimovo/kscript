using KScript.Metadata;
using KScript.Runtime;

namespace KScript.Http
{
    /// <summary>
    /// What a controller or middleware answers with: a status, headers, a content type and a body. Made by
    /// <c>@response()</c>, <c>@view()</c> and <c>@redirect()</c>, and by <c>$next($request)</c> in middleware, which
    /// can change it with <c>->with(headers:, status:)</c> before passing it on.
    /// </summary>
    public sealed class HttpResponse : IKObject
    {
        public HttpResponse(int status = 200, string body = "", string contentType = "text/html; charset=utf-8")
        {
            Status = status;
            Body = body ?? string.Empty;
            ContentType = contentType;
        }

        public int Status { get; set; }
        public string Body { get; set; }
        public byte[] BodyBytes { get; init; }
        public string ContentType { get; set; }
        private ScriptMap headers;
        internal bool HasHeaders => headers?.Count > 0;
        public ScriptMap Headers => headers ??= new ScriptMap(StringComparer.OrdinalIgnoreCase);

        public string TypeName => KType.HttpResponse;

        public string ToText() => Body;

        public override string ToString() => $"{Status} {ContentType}";

        /// <summary>A response holding JSON.</summary>
        public static HttpResponse Json(object value, int status = 200) =>
            new HttpResponse(status, Values.ToJson(value), "application/json; charset=utf-8");

        public static HttpResponse Text(string text, int status = 200) =>
            new HttpResponse(status, text, "text/plain; charset=utf-8");

        /// <summary>
        /// Turns what a controller returned into a response: a response stays as it is, nothing is 204 No Content,
        /// text is HTML, and maps, lists, numbers and yes/no are JSON.
        /// </summary>
        public static HttpResponse From(object value) => Values.Unwrap(value) switch
        {
            HttpResponse r => r,
            null => new HttpResponse(204, string.Empty, null),
            string s => new HttpResponse(200, s),
            IKObject o => new HttpResponse(200, o.ToText()),
            ICallable => throw new KScriptException("A controller returned a function. Return a value, a map (sent as JSON) or @view(...).", ErrorTypes.Http),
            _ => Json(value),
        };

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "status" => (double)Status,
                "body" => Body,
                "type" => ContentType,
                "headers" => Headers,
                "is_ok" => Status >= 200 && Status < 300,
                _ => null,
            };
            return value != null;
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            switch (name)
            {
                case "header":
                    result = Headers.TryGetValue(call.Str(0), out object h) ? (Values.Unwrap(h) is List<object> all ? all.FirstOrDefault() : h) : null;
                    return true;
                case "with":
                    With(call);
                    result = this;
                    return true;
                case "without":
                    Without(call);
                    result = this;
                    return true;
                default:
                    result = null;
                    return false;
            }
        }

        /// <summary>
        /// ->with(status:, type:, headers:, cookie:, etag, weak, etag_from:, cache:): every change to a response in one
        /// call, applied in that order so the ETag is a hash of the final body and headers.
        /// </summary>
        private void With(CallContext call)
        {
            if (call.Arg(0, "status") is object status && status != null) Status = Values.ToInt(status, "status");
            if (call.Arg(1, "type") is object type && type != null) ContentType = Values.ToStr(type);
            if (call.Arg(2, "headers") is object headers && headers != null)
            {
                if (Values.Unwrap(headers) is not IDictionary<string, object> map)
                    throw call.Error("headers: takes a map of names and values: headers: { 'X-Frame-Options': 'DENY' }.", ErrorTypes.Argument);
                foreach (var (name, value) in map) SetHeader(name, Values.ToStr(value));
            }
            foreach (IDictionary<string, object> cookie in Cookies(call, call.Arg(3, "cookie"), name: false))
                AddCookie(CookieHeader(call, cookie, clear: false));
            bool weak = Values.Truthy(call.Arg(5, "weak"));
            if (call.Arg(6, "etag_from") is object from && from != null) Headers["ETag"] = HttpCaching.TagFor(from, weak);
            else if (Values.Truthy(call.Arg(4, "etag"))) Headers["ETag"] = HttpCaching.Tag(this, weak);
            else if (weak) throw call.Error("weak is for an ETag: write ->with(etag, weak).", ErrorTypes.Argument);
            if (call.Arg(7, "cache") is object cache && cache != null) Headers["Cache-Control"] = HttpCaching.CacheControl(Values.ToStr(cache));
        }

        /// <summary>->without(cookie:, headers:): tells the browser to delete cookies, and drops headers.</summary>
        private void Without(CallContext call)
        {
            foreach (IDictionary<string, object> cookie in Cookies(call, call.Arg(0, "cookie"), name: true))
                AddCookie(CookieHeader(call, cookie, clear: true));
            if (call.Arg(1, "headers") is object headers && headers != null)
            {
                IEnumerable<object> names = Values.Unwrap(headers) is IEnumerable<object> list && headers is not string ? list : new object[] { headers };
                foreach (object name in names)
                {
                    string key = Headers.Keys.FirstOrDefault(k => string.Equals(k, Values.ToStr(name), StringComparison.OrdinalIgnoreCase));
                    if (key != null) Headers.Remove(key);
                }
            }
        }

        /// <summary>Sets a header. Set-Cookie is the header that repeats: each one adds a cookie rather than replacing the last.</summary>
        private void SetHeader(string header, string text)
        {
            if (string.Equals(header, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
            {
                AddCookie(text);
                return;
            }
            string key = Headers.Keys.FirstOrDefault(k => string.Equals(k, header, StringComparison.OrdinalIgnoreCase)) ?? header;
            Headers[key] = text;
        }

        /// <summary>
        /// The cookies given to cookie:, each a map from @cookie(). One cookie or a list of them; ->without() also
        /// takes a cookie's name on its own.
        /// </summary>
        private static IEnumerable<IDictionary<string, object>> Cookies(CallContext call, object given, bool name)
        {
            if (given == null) yield break;
            IEnumerable<object> all = Values.Unwrap(given) is List<object> list ? list : new[] { given };
            foreach (object one in all)
            {
                if (Values.Unwrap(one) is IDictionary<string, object> cookie) yield return cookie;
                else if (name && Values.Unwrap(one) is string text) yield return new ScriptMap { ["name"] = text };
                else throw call.Error(name
                    ? "cookie: takes a cookie's name, or a cookie from @cookie(name, path:, domain:) when it was set with a path or domain."
                    : "cookie: takes a cookie made with @cookie(name, value, expires?: duration, ...): ->with(cookie: @cookie('theme', 'dark', expires: 30d)).", ErrorTypes.Argument);
            }
        }

        private void AddCookie(string cookie)
        {
            if (Headers.TryGetValue("Set-Cookie", out object set))
                Headers["Set-Cookie"] = Values.Unwrap(set) is List<object> list ? new List<object>(list) { cookie } : new List<object> { set, cookie };
            else Headers["Set-Cookie"] = cookie;
        }

        /// <summary>
        /// A cookie from @cookie(name, value, expires:, path:, domain:, http_only, secure, same_site:), as a map that
        /// ->with(cookie:) turns into a Set-Cookie header.
        /// </summary>
        internal static ScriptMap MakeCookie(CallContext call)
        {
            var cookie = new ScriptMap { ["name"] = call.Str(0), ["value"] = Values.ToStr(call.Arg(1, "value") ?? string.Empty) };
            foreach (var (option, at) in new[] { ("expires", 2), ("path", 3), ("domain", 4), ("http_only", 5), ("secure", 6), ("same_site", 7) })
                if (call.Arg(at, option) is object value && value != null) cookie[option] = value;
            return cookie;
        }

        /// <summary>
        /// A Set-Cookie header from a cookie map. The value is URL-encoded. Cookies are HttpOnly and SameSite=Lax unless
        /// told otherwise, and Secure on https requests (and always with same_site: none, which browsers require).
        /// </summary>
        private static string CookieHeader(CallContext call, IDictionary<string, object> cookie, bool clear)
        {
            object Option(string option) => cookie.TryGetValue(option, out object v) ? v : null;
            string name = Values.ToStr(Option("name") ?? string.Empty);
            string value = clear ? string.Empty : Values.ToStr(Option("value") ?? string.Empty);
            if (name.Length == 0 || name.Any(c => c <= ' ' || c >= 127 || "()<>@,;:\\\"/[]?={}".Contains(c)))
                throw call.Error($"'{name}' can't be a cookie name. Use letters, digits, - and _.", ErrorTypes.Argument);
            var header = new System.Text.StringBuilder(name).Append('=').Append(Uri.EscapeDataString(value));
            string path = Option("path") is object p && p != null ? Values.ToStr(p) : "/";
            string domain = Option("domain") is object d && d != null ? Values.ToStr(d) : null;
            if (path.Any(c => char.IsControl(c) || c == ';') || (domain != null && domain.Any(c => char.IsControl(c) || c == ';')))
                throw call.Error("A cookie's path and domain can't hold ; or control characters.", ErrorTypes.Argument);
            header.Append("; Path=").Append(path);
            if (domain != null) header.Append("; Domain=").Append(domain);
            if (clear)
            {
                header.Append("; Max-Age=0; Expires=Thu, 01 Jan 1970 00:00:00 GMT");
                return header.ToString();
            }
            AppendCookiePolicy(call, header);
            return header.ToString();

            void AppendCookiePolicy(CallContext call, System.Text.StringBuilder header)
            {
                if (Option("expires") is object expires && expires != null)
                {
                    double seconds = Duration.Seconds(expires, "expires");
                    header.Append("; Max-Age=").Append(((long)Math.Max(0, seconds)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                bool httpOnly = Option("http_only") is not object h || h == null || Values.Truthy(h);
                if (httpOnly) header.Append("; HttpOnly");
                string sameSite = Option("same_site") is object ss && ss != null ? Values.ToStr(ss).Trim().ToLowerInvariant() : "lax";
                if (sameSite is not ("lax" or "strict" or "none")) throw call.Error($"same_site must be lax, strict or none, not '{sameSite}'.", ErrorTypes.Argument);
                header.Append("; SameSite=").Append(char.ToUpperInvariant(sameSite[0])).Append(sameSite, 1, sameSite.Length - 1);
                bool https = RequestContext.Current(call.Host)?.Request?.GetValueOrDefault("scheme") is string scheme && scheme == "https";
                bool secure = Option("secure") is object sec && sec != null ? Values.Truthy(sec) : https;
                if (secure || sameSite == "none") header.Append("; Secure");
            }
        }

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("status", KType.Number, "The HTTP status code, such as 200 or 404."),
            ("body", KType.String, "The body as text."),
            ("type", KType.String, "The Content-Type."),
            ("headers", KType.Map, "The headers as a map."),
            ("is_ok", KType.Bool, "True when the status is 2xx."),
        };

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("header", "name", "One header (or null). For Set-Cookie set more than once, the first; .headers has them all.", KType.String),
            ("with", "status?: int, type?: string, headers?: map, cookie?: any, etag?: bool, weak?: bool, etag_from?: any, cache?: any",
                "The response with changes, in one call: a status, a Content-Type, headers, cookies from @cookie(), an ETag (etag for a hash of the body, etag_from: for a hash of a value, weak for a weak one) and Cache-Control (cache: 'public, max-age=300', or seconds). $next($request)->with(headers: { 'X-Frame-Options': 'DENY' }).", KType.HttpResponse),
            ("without", "cookie?: any, headers?: any",
                "The response telling the browser to delete cookies (a name, a list of names, or @cookie(name, path:, domain:) for one set with a path or domain), and without some headers: ->without(cookie: 'theme').", KType.HttpResponse),
        };
    }

    /// <summary>
    /// Thrown by <c>@abort(404)</c>: ends the request with that status. It isn't a KScript error, so
    /// <c>&lt;try&gt;</c> doesn't catch it.
    /// </summary>
    public sealed class HttpAbortSignal : ControlSignal
    {
        public HttpAbortSignal(HttpResponse response) : base("abort") => Response = response;

        public HttpResponse Response { get; }
    }
}
