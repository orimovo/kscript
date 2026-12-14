using System.Globalization;
using System.Runtime.CompilerServices;

using KScript.Projects;
using KScript.Runtime;

namespace KScript.Auth
{
    /// <summary>
    /// The sign-in state of one request: its session (read from the session cookie the first time something needs it),
    /// the user, and the cookie to send back. It is kept beside the request's <c>$request</c> map, so a route's
    /// controller and the view it renders share it. When the request is answered, <see cref="Finish"/> saves the
    /// session and returns the Set-Cookie header.
    /// </summary>
    public sealed class AuthRequest
    {
        /// <summary>Where a route's interpreter keeps the request's <see cref="AuthRequest"/>.</summary>
        public const string HostKey = "KScript.Auth.Request";

        /// <summary>The session's keys for the user, the CSRF token and flashed values.</summary>
        private const string UserId = "user_id", UserCopy = "user", Csrf = "csrf", Data = "data", Flashed = "flash", Remember = "remember", Expires = "expires", Seen = "last_seen",
            AuthTime = "auth_time", Methods = "amr";

        /// <summary>The authentication methods (RFC 8176) a user-verified passkey counts as: a key held, and a second factor (the device's lock).</summary>
        public static readonly string[] PasskeyMethods = { "pop", "mfa" };

        private static readonly string[] PasswordMethods = { "pwd" };

        private static readonly ConditionalWeakTable<ScriptMap, AuthRequest> Requests = new ConditionalWeakTable<ScriptMap, AuthRequest>();

        private bool loaded;
        private string sessionId;
        private ScriptMap session;
        private List<string> aging = new List<string>();
        private bool dirty, sendCookie, clearCookie, started;

        /// <summary>
        /// True once the session has a record in the store. A session that holds nothing yet (a visitor who only
        /// loaded a page with a form or a live block) has none: its id is signed, and its CSRF token is made from the
        /// id, so the server keeps nothing for it until something is put in it.
        /// </summary>
        private bool kept;
        private bool tokenLoaded;
        private ScriptMap tokenUser;
        private ScriptMap freshUser;
        private bool freshLoaded;
        private string guestId;
        private bool guestLoaded, sendGuest, clearGuest;

        private AuthRequest(AuthApp app, ScriptMap request)
        {
            App = app;
            Request = request;
        }

        public AuthApp App { get; }

        public ScriptMap Request { get; }

        public UserStore Users => new UserStore(App);

        /// <summary>The request's sign-in state, made the first time it is asked for.</summary>
        public static AuthRequest For(ScriptMap request, AuthApp app)
        {
            lock (Requests)
            {
                if (Requests.TryGetValue(request, out AuthRequest existing)) return existing;
                var created = new AuthRequest(app, request);
                Requests.Add(request, created);
                RequestHooks.OnFinish(request, created.Finish);
                RequestHooks.BeforeCommitHeaders(request, created.CheckPendingCookie);
                return created;
            }
        }

        /// <summary>
        /// The sign-in state of the request a script is answering: a route's (set by KScript.Http) or a page's. Null
        /// outside kscript serve.
        /// </summary>
        public static AuthRequest Current(KScriptHost host)
        {
            if (host.Items.TryGetValue(HostKey, out object value))
            {
                if (value is AuthRequest auth) return auth;
                // A server that makes the request's sign-in state only when a script first asks for it.
                if (value is Func<AuthRequest> make) return make();
            }
            if (host.Items.TryGetValue(Translator.RequestKey, out object request) && request is ScriptMap map)
                return For(map, AuthApp.ForFolder(host.FileRoot ?? host.WorkingDirectory));
            return null;
        }

        #region Request data

        private string RequestField(string field, string name) => Request.MemberReceiver(field) switch
        {
            ScriptMap.DeferredMap snapshot => AuthApp.Text(snapshot.ReadField(name)),
            ScriptMap map when map.TryGetValue(name, out object value) => AuthApp.Text(value),
            _ => null,
        };

        internal string Header(string name) => RequestField("headers", name);

        private string Cookie(string name) => RequestField("cookies", name);

        /// <summary>The token in an <c>Authorization: Bearer</c> header, or null.</summary>
        public string BearerToken
        {
            get
            {
                string header = Header("authorization") ?? string.Empty;
                return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header.AsSpan(7).Trim().ToString() : null;
            }
        }

        private bool Https =>
            App.Settings.Secure ?? (string.Equals(AuthApp.Text(Request.GetValueOrDefault("scheme")), "https", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(Header("x-forwarded-proto"), "https", StringComparison.OrdinalIgnoreCase));

        #endregion

        #region Session

        /// <summary>The session, read from the cookie. With <paramref name="create"/>, a new one is started when there isn't one.</summary>
        private ScriptMap Session(bool create)
        {
            if (!loaded)
            {
                loaded = true;
                string id = Cookie(App.Settings.Cookie);

                ScriptMap found = string.IsNullOrEmpty(id) || id.Length > 128 ? null : App.Sessions.Get(AuthApp.KeyOf(id));
                if (found != null && Number(found, Expires) > AuthApp.Now())
                {
                    sessionId = id;
                    session = found;
                    kept = true;
                    // Values flashed by the last request are seen by this one, then removed.
                    aging = Keys(found);
                    found[Flashed] = new List<object>();
                    if (aging.Count > 0) dirty = true;
                }
                else if (found != null)
                {
                    App.Sessions.Delete(AuthApp.KeyOf(id));
                }
                else if (AuthApp.IsSessionId(id))
                {
                    // An id this app made, with nothing kept under it: a session that holds nothing yet.
                    sessionId = id;
                    session = Empty(id, new ScriptMap(StringComparer.Ordinal));
                }
                // A cookie for a session that has ended is taken away.
                if (session == null && id != null) clearCookie = true;
            }
            if (session == null && create) Start(new ScriptMap(StringComparer.Ordinal));
            return session;
        }

        private static List<string> Keys(ScriptMap s) =>
            s.TryGetValue(Flashed, out object f) && f is List<object> keys ? keys.Select(Values.ToStr).ToList() : new List<string>();

        private static double Number(ScriptMap map, string key) =>
            map.TryGetValue(key, out object v) && v is double d ? d : 0;

        /// <summary>Starts a new session with a new id (keeping <paramref name="data"/>), and drops the old one.</summary>
        private void Start(ScriptMap data)
        {
            RequestHooks.RequireWritableCookies(Request);
            if (sessionId != null && kept) App.Sessions.Delete(AuthApp.KeyOf(sessionId));
            sessionId = AuthApp.NewSessionId();
            session = Empty(sessionId, data);
            kept = false;
            // Nothing is written for a session that holds nothing: its cookie is all there is of it.
            dirty = data.Count > 0;
            sendCookie = started = true;
            clearCookie = false;
        }

        private static ScriptMap Empty(string id, ScriptMap data) => new ScriptMap(StringComparer.Ordinal)
        {
            [Data] = data,
            [Flashed] = new List<object>(),
            [Csrf] = AuthApp.CsrfFor(id),
            ["created_at"] = AuthApp.Stamp(),
        };

        private ScriptMap DataOf(ScriptMap s)
        {
            if (s[Data] is not ScriptMap data) s[Data] = data = new ScriptMap(StringComparer.Ordinal);
            return data;
        }

        /// <summary>The session's id, or null when the request has none.</summary>
        public string SessionId => Session(create: false) != null ? sessionId : null;

        public object Get(string key) =>
            Session(create: false) is { } s && DataOf(s).TryGetValue(key, out object v) ? v : null;

        public bool Has(string key) => Session(create: false) is { } s && DataOf(s).ContainsKey(key);

        public void Put(string key, object value)
        {
            ScriptMap s = Session(create: true);
            DataOf(s)[key] = Stored(value);
            aging.Remove(key);
            dirty = true;
        }

        /// <summary>Keeps a value for this request and the next one only, such as a message after a redirect.</summary>
        public void Flash(string key, object value)
        {
            Put(key, value);
            var keys = (List<object>)session[Flashed];
            if (!keys.Contains(key)) keys.Add(key);
        }

        public bool Forget(string key)
        {
            if (Session(create: false) is not { } s || !DataOf(s).Remove(key)) return false;
            dirty = true;
            return true;
        }

        /// <summary>Removes every value the script kept, leaving the session itself (its id, CSRF token and sign-in).</summary>
        public int Clear()
        {
            if (Session(create: false) is not { } s) return 0;
            var data = DataOf(s);
            int count = data.Count;
            if (count == 0) return 0;
            data.Clear();
            aging.Clear();
            if (s[Flashed] is List<object> flashed) flashed.Clear();
            dirty = true;
            return count;
        }

        public ScriptMap All() =>
            Session(create: false) is { } s ? new ScriptMap(DataOf(s), StringComparer.Ordinal) : new ScriptMap();

        /// <summary>Values go through JSON, so they are kept the way they will come back; passwords are never kept.</summary>
        private static object Stored(object value)
        {
            if (Contains(value, v => v is PasswordValue))
                throw new KScriptException("A password can't be kept in the session. Keep the fields you need without it.", ErrorTypes.Argument);
            return Values.ParseJson(Values.ToJson(value));
        }

        private static bool Contains(object value, Func<object, bool> test) => test(value) || value switch
        {
            ScriptMap map => map.Values.Any(v => Contains(v, test)),
            List<object> list => list.Any(v => Contains(v, test)),
            _ => false,
        };

        /// <summary>A new session id with the same data: after signing in, so an id someone saw before can't be used.</summary>
        public void Regenerate()
        {
            ScriptMap old = Session(create: true);
            if (started) return;
            Start(DataOf(old));
            foreach (string key in new[] { UserId, UserCopy, Remember, "stored", AuthTime, Methods }) if (old.TryGetValue(key, out object v)) session[key] = v;
            session[Flashed] = old[Flashed];
            if (session.ContainsKey(UserId)) dirty = true;
        }

        internal string PasskeySessionKey(bool create) => Session(create) == null ? null : AuthApp.KeyOf(sessionId);

        /// <summary>The CSRF token forms send back as _token (and scripts as an X-CSRF-Token header). It starts a session if there isn't one.</summary>
        public string CsrfToken => AuthApp.Text(Session(create: true)[Csrf]);

        /// <summary>
        /// True when a request that changes something carries the session's CSRF token, in the _token field or the
        /// X-CSRF-Token (or X-XSRF-Token) header. Requests with a bearer token and no session cookie don't need one,
        /// since a browser never adds that header by itself.
        /// </summary>
        public bool CsrfValid()
        {
            string method = AuthApp.Text(Request.GetValueOrDefault("method"))?.ToUpperInvariant();
            if (method is "GET" or "HEAD" or "OPTIONS") return true;
            if (BearerToken != null && Cookie(App.Settings.Cookie) == null) return true;
            string sent = Header("x-csrf-token") ?? Header("x-xsrf-token")
                ?? (Request.GetValueOrDefault("form") is ScriptMap form && form.TryGetValue("_token", out object f) ? AuthApp.Text(f) : null)
                ?? (Request.GetValueOrDefault("json") is ScriptMap json && json.TryGetValue("_token", out object j) ? AuthApp.Text(j) : null);
            ScriptMap s = Session(create: false);
            return s != null && AuthApp.SameSecret(sent, AuthApp.Text(s.GetValueOrDefault(Csrf)));
        }

        #endregion

        #region Users

        /// <summary>The signed-in user: from the session, else from an API token. Null for a guest.</summary>
        public ScriptMap User => SessionUser ?? TokenUser;

        /// <summary>
        /// Whether a test's <c>@acting_as()</c> names who this request is from (an in-process <c>@api()</c> call made
        /// while acting as someone). That user stands in for both the session's and the token's user; null is a guest.
        /// </summary>
        private bool Acting(out ScriptMap user)
        {
            user = null;
            if (!Request.TryGetValue(Policies.ActingKey, out object acting)) return false;
            user = Values.Unwrap(acting) as ScriptMap;
            return true;
        }

        /// <summary>
        /// The session's user, read again from the users so changes show at once. A user who isn't in the app's
        /// users (one signed in with @login() from a store of your own) is the copy made at sign-in.
        /// </summary>
        public ScriptMap SessionUser
        {
            get
            {
                if (Acting(out ScriptMap acting)) return acting;
                if (freshLoaded) return freshUser;
                freshLoaded = true;
                ScriptMap s = Session(create: false);
                string id = s != null ? AuthApp.Text(s.GetValueOrDefault(UserId)) : null;
                if (id == null) return null;
                bool stored = Values.Truthy(s.GetValueOrDefault("stored"));
                if (!stored && PasskeyStore.IsUserId(id))
                {
                    Logout(everywhere: false);
                    return null;
                }
                ScriptMap record = Users.Find(id);
                if (record == null && s.GetValueOrDefault(UserCopy) is ScriptMap copy && !stored)
                    record = copy;
                if (record == null)
                {
                    // The user was deleted: the session ends.
                    Logout(everywhere: false);
                    return null;
                }
                return freshUser = record;
            }
        }

        /// <summary>The user of the request's API token (Authorization: Bearer), or null.</summary>
        public ScriptMap TokenUser
        {
            get
            {
                if (Acting(out ScriptMap acting)) return acting;
                if (tokenLoaded) return tokenUser;
                tokenLoaded = true;
                string token = BearerToken;
                if (string.IsNullOrEmpty(token) || token.Length > 256) return null;
                string key = AuthApp.KeyOf(token);
                ScriptMap record = App.Tokens.Get(key);
                if (record == null || (record.GetValueOrDefault("expires") is double ends && ends <= AuthApp.Now())) return null;
                tokenUser = Users.Find(AuthApp.Text(record.GetValueOrDefault("user_id")));
                if (tokenUser != null && AuthApp.Now() - Number(record, "last_used") >= 60)
                {
                    record["last_used"] = AuthApp.Now();
                    record["last_used_at"] = AuthApp.Stamp();
                    App.Tokens.Put(key, record);
                }
                return tokenUser;
            }
        }

        /// <summary>
        /// Signs a user in: a new session id (so one seen before can't be used), the user's id, and a copy of their
        /// fields for users from a store of your own. With <paramref name="remember"/> the cookie lasts for
        /// http.auth.remember (30 days) instead of ending with the browser.
        /// </summary>
        public ScriptMap Login(object user, bool remember) => Login(user, remember, passkeyVerified: false, Array.Empty<string>());

        /// <summary>A sign-in with a checked password: as <see cref="Login(object, bool)"/>, noting the password as how they signed in.</summary>
        public ScriptMap LoginPassword(object user, bool remember) => Login(user, remember, passkeyVerified: false, PasswordMethods);

        internal ScriptMap LoginPasskey(string id) => Login(id, remember: App.Settings.PasskeyRemember, passkeyVerified: true, PasskeyMethods);

        /// <summary>When the session's user last proved who they are (signed in, or checked a passkey), in seconds since 1970; null when nobody is signed in.</summary>
        public double? SignedInAt => Session(create: false) is { } s && s.GetValueOrDefault(UserId) != null ? Number(s, AuthTime) is double t && t > 0 ? t : null : null;

        /// <summary>How the session's user last proved who they are (RFC 8176 values): ["pop", "mfa"] for a passkey, ["pwd"] for a password.</summary>
        public List<string> SignInMethods => Session(create: false)?.GetValueOrDefault(Methods) is List<object> m ? m.Select(Values.ToStr).ToList() : new List<string>();

        /// <summary>True when the session's user signed in or checked a passkey within <paramref name="seconds"/>.</summary>
        public bool ConfirmedWithin(double seconds) => SignedInAt is double t && AuthApp.Now() - t <= seconds;

        /// <summary>A passkey check by the user who is already signed in: the session's sign-in time moves to now, and its id changes.</summary>
        internal void ConfirmPasskey()
        {
            RequestHooks.RequireWritableCookies(Request);
            Regenerate();
            session[AuthTime] = AuthApp.Now();
            session[Methods] = PasskeyMethods.Cast<object>().ToList();
            dirty = sendCookie = true;
        }

        private ScriptMap Login(object user, bool remember, bool passkeyVerified, string[] methods)
        {
            RequestHooks.RequireWritableCookies(Request);
            string id = UserStore.IdOf(user, "@login()");
            if (!passkeyVerified && Users.PasskeyOnly(id))
                throw new KScriptException("This account signs in with a verified passkey.", ErrorTypes.Unauthorized);
            ScriptMap record = Users.Find(id);
            ScriptMap copy = record ?? (user is ScriptMap map ? UserStore.Public(map) : null)
                ?? throw new KScriptException($"There is no user with the id '{id}'. Give @login() a user map, such as what @register() or @users()->find() return.", ErrorTypes.NotFound);
            Regenerate();
            session[UserId] = id;
            session[UserCopy] = Stored(copy);
            session["stored"] = record != null;
            session[Remember] = remember;
            session[AuthTime] = AuthApp.Now();
            session[Methods] = methods.Cast<object>().ToList();
            session[Csrf] = AuthApp.NewSecret();
            NoteAdoption();
            freshLoaded = true;
            freshUser = copy;
            dirty = sendCookie = true;
            return copy;
        }

        /// <summary>Signs out: the session ends and its cookie is taken away. <paramref name="everywhere"/> ends the user's other sessions too.</summary>
        public void Logout(bool everywhere)
        {
            RequestHooks.RequireWritableCookies(Request);
            ScriptMap s = Session(create: false);
            if (s != null)
            {
                string id = AuthApp.Text(s.GetValueOrDefault(UserId));
                if (everywhere && id != null) UserStore.Forget(App.Sessions, id);
                if (kept) App.Sessions.Delete(AuthApp.KeyOf(sessionId));
            }
            session = null;
            sessionId = null;
            freshLoaded = true;
            freshUser = null;
            dirty = sendCookie = false;
            clearCookie = true;
        }

        /// <summary>
        /// The browser's guest id, from its guest cookie, when <paramref name="valid"/> says it is one. With
        /// <paramref name="create"/>, a browser without one is given a new one from <paramref name="make"/>, sent in a
        /// long-lived cookie when the request is answered. A test's @acting_as_guest() id wins.
        /// </summary>
        public string Guest(bool create, Func<string> make = null, Func<string, bool> valid = null)
        {
            if (Request.TryGetValue(Policies.GuestKey, out object acting) && acting is string id) return id;
            if (!guestLoaded)
            {
                guestLoaded = true;
                string known = Cookie(App.Settings.GuestCookie);
                if (!string.IsNullOrEmpty(known) && known.Length <= 200 && (valid ?? (t => Guid.TryParse(t, out _)))(known)) guestId = known;
            }
            if (guestId == null && create)
            {
                RequestHooks.RequireWritableCookies(Request);
                guestId = make?.Invoke() ?? Guid.NewGuid().ToString("D");
                sendGuest = true;
                clearGuest = false;
            }
            return guestId;
        }

        /// <summary>The session key holding the guest whose rows wait to be moved to the signed-in user.</summary>
        private const string Adopt = "adopt_guest", Adopted = "adopted";

        /// <summary>
        /// At sign-in, with http.auth.adopt_guest: remembers the browser's guest so its rows of Ownable models move to
        /// the user, and takes the guest cookie away.
        /// </summary>
        private void NoteAdoption()
        {
            if (!App.Settings.AdoptGuest || Guest(create: false) is not string guest) return;
            session[Adopt] = guest;
            session[Adopted] = new List<object>();
            guestId = null;
            sendGuest = false;
            clearGuest = true;
        }

        /// <summary>
        /// Moves the rows of the owned models this run knows from the guest who signed in to the user whose id is <paramref name="user"/>,
        /// each model once a session: models other files declare move when they are first used.
        /// </summary>
        internal void AdoptGuestRows(CallContext call, string user)
        {
            ScriptMap s = Session(create: false);
            if (s == null || s.GetValueOrDefault(Adopt) is not string from) return;
            if (s.GetValueOrDefault(Adopted) is not List<object> done) s[Adopted] = done = new List<object>();
            var tables = done.Select(Values.ToStr).ToList();
            if (KScript.Data.ModelInfo.AdoptOwner(call, Owners.Parse(call, from) ?? from, user, tables) > 0 || tables.Count != done.Count)
            {
                s[Adopted] = tables.Cast<object>().ToList();
                dirty = true;
            }
        }

        /// <summary>Remembers the address a guest wanted, for @intended() after they sign in. Only paths on this site are kept.</summary>
        public void RememberIntended(string url)
        {
            if (Safe(url)) Put("_intended", url);
        }

        /// <summary>The address remembered by the auth middleware (then forgotten), else <paramref name="fallback"/>.</summary>
        public string Intended(string fallback)
        {
            string url = AuthApp.Text(Get("_intended"));
            Forget("_intended");
            if (Safe(url)) return url;
            return Safe(fallback) ? fallback : App.Settings.Home;
        }

        /// <summary>True for a path on this site (/people?page=2), not another site (//evil.example, https://...).</summary>
        internal static bool Safe(string url) =>
            !string.IsNullOrEmpty(url) && url[0] == '/' && !url.StartsWith("//", StringComparison.Ordinal) && !url.StartsWith("/\\", StringComparison.Ordinal) && !url.Any(char.IsControl);

        #endregion

        #region Finishing

        private void CheckPendingCookie()
        {
            if (sendCookie || clearCookie || sendGuest || clearGuest)
                throw new KScriptException("An action that changes the session cookie cannot start streaming.", ErrorTypes.Context);
        }

        /// <summary>Saves the session and returns the Set-Cookie header (if the cookie changed). Run once the request is answered.</summary>
        public IEnumerable<string> Finish()
        {
            var cookies = new List<string>();
            if (session != null)
            {
                foreach (string key in aging) DataOf(session).Remove(key);
                bool remember = Values.Truthy(session.GetValueOrDefault(Remember));
                double lifetime = remember ? App.Settings.Remember : App.Settings.Lifetime;
                double now = AuthApp.Now();
                // A session is saved when it changed, or now and then so it doesn't run out while it is used. One
                // that holds nothing yet is not saved at all, so visitors who only look don't fill the store.
                if (dirty || (kept && now - Number(session, Seen) >= 60))
                {
                    session[Seen] = now;
                    session[Expires] = now + lifetime;
                    App.Sessions.Put(AuthApp.KeyOf(sessionId), session);
                    kept = true;
                    App.Wrote();
                }
                if (sendCookie) cookies.Add(CookieHeader(sessionId, remember ? lifetime : null));
            }
            else if (clearCookie)
            {
                cookies.Add(CookieHeader(string.Empty, 0));
            }
            if (clearGuest) cookies.Add(CookieHeader(string.Empty, 0, App.Settings.GuestCookie));
            else if (sendGuest) cookies.Add(CookieHeader(guestId, App.Settings.GuestLifetime, App.Settings.GuestCookie));
            return cookies;
        }

        private string CookieHeader(string value, double? maxAge, string name = null)
        {
            AuthSettings s = App.Settings;
            string header = $"{name ?? s.Cookie}={value}; Path=/; HttpOnly; SameSite={s.SameSite}";
            if (maxAge != null) header += "; Max-Age=" + ((long)maxAge.Value).ToString(CultureInfo.InvariantCulture);
            if (maxAge == 0) header += "; Expires=Thu, 01 Jan 1970 00:00:00 GMT";
            // SameSite=None only works on Secure cookies, so it makes the cookie Secure too.
            if (Https || s.SameSite == "None") header += "; Secure";
            return header;
        }

        #endregion
    }
}
