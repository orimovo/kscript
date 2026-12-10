using System.Globalization;

using KScript.Runtime;
using KScript.Syntax.Text;

namespace KScript.Data
{
    /// <summary>
    /// Where one named Redis (or Valkey) connection goes, from <c>redis.connections.&lt;name&gt;</c> in the project's
    /// config: a url (redis://user:password@host:6379/0, or rediss:// for TLS), or host, port, username, password,
    /// database and tls. With no config, <c>main</c> is the REDIS_URL environment variable, else localhost:6379.
    /// <code>
    /// "config": {
    ///   "redis": {
    ///     "connections": { "main": { "url": "redis://localhost:6379" } },
    ///     "prefix": "shop:"
    ///   },
    ///   "cache": { "store": "redis" }
    /// }
    /// </code>
    /// </summary>
    public sealed class RedisSettings
    {
        public const string DefaultName = "main";

        public const string DefaultUrl = "redis://localhost:6379";

        public string Name { get; init; }

        public string Host { get; init; } = "localhost";

        public int Port { get; init; } = 6379;

        public string Username { get; init; }

        public string Password { get; init; }

        public int Database { get; init; }

        public bool Tls { get; init; }

        /// <summary>Put before every key KScript writes, so apps sharing a server keep apart: kscript: by default.</summary>
        public string Prefix { get; init; } = "kscript:";

        /// <summary>Where the server is, for messages (never the password).</summary>
        public string Where => (Tls ? "rediss://" : string.Empty) + Host + ":" + Port.ToString(CultureInfo.InvariantCulture) + (Database != 0 ? "/" + Database.ToString(CultureInfo.InvariantCulture) : string.Empty);

        /// <summary>What makes two settings the same server and sign-in, so they share one client.</summary>
        internal string Identity => string.Join("\n", Tls, Host, Port, Database, Username, Password);

        /// <summary>The settings of a connection, read from the config of the script in <paramref name="folder"/>.</summary>
        public static RedisSettings Resolve(KScriptHost host, string folder, string name = null)
        {
            ScriptMap config = Section(host, folder);
            string wanted = name ?? (config?.GetValueOrDefault("default") is object d && d != null ? Values.ToStr(d) : DefaultName);
            var connections = config?.GetValueOrDefault("connections") as ScriptMap;
            ScriptMap options = connections?.GetValueOrDefault(wanted) as ScriptMap;
            if (options == null)
            {
                if (connections != null && connections.Count > 0 || wanted != DefaultName)
                {
                    IEnumerable<string> known = connections?.Keys ?? Enumerable.Empty<string>();
                    string close = Spelling.Closest(wanted, known);
                    throw new KScriptException($"There is no redis connection called '{wanted}'." + (close != null ? $" Did you mean {close}?" : string.Empty)
                        + $" Add it to your config under redis.connections.{wanted}, with a url such as redis://localhost:6379.", ErrorTypes.Config);
                }
                string env = Environment.GetEnvironmentVariable("REDIS_URL");
                options = new ScriptMap { ["url"] = string.IsNullOrWhiteSpace(env) ? DefaultUrl : env };
            }
            string prefix = config?.GetValueOrDefault("prefix") is object p && p != null ? Values.ToStr(p) : "kscript:";
            return FromOptions(wanted, options, prefix);
        }

        /// <summary>The <c>redis</c> section of the project's config, or null.</summary>
        private static ScriptMap Section(KScriptHost host, string folder) =>
            host == null ? null : ConfigValue.For(host, folder).Values.GetValueOrDefault("redis") as ScriptMap;

        internal static RedisSettings FromOptions(string name, ScriptMap options, string prefix = "kscript:")
        {
            string Text(string key) => options.GetValueOrDefault(key) is object v && v != null ? Values.ToStr(v).Trim() : null;
            string url = Text("url");
            if (url != null) return Parse(name, url, prefix);
            int port = 6379;
            if (Text("port") is string p && (!int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
                throw new KScriptException($"The port of the '{name}' redis connection should be a number from 1 to 65535, not {p}.", ErrorTypes.Config);
            int database = 0;
            if (Text("database") is string db && (!int.TryParse(db, NumberStyles.Integer, CultureInfo.InvariantCulture, out database) || database < 0))
                throw new KScriptException($"The database of the '{name}' redis connection should be a number, 0 or more, not {db}.", ErrorTypes.Config);
            return new RedisSettings
            {
                Name = name,
                Host = Text("host") ?? "localhost",
                Port = port,
                Username = NonEmpty(Text("username")),
                Password = NonEmpty(options.GetValueOrDefault("password") is object pw && pw != null ? Values.ToStr(pw) : null),
                Database = database,
                Tls = options.GetValueOrDefault("tls") is true,
                Prefix = prefix,
            };
        }

        private static string NonEmpty(string text) => string.IsNullOrEmpty(text) ? null : text;

        /// <summary>A url: redis://[user[:password]@]host[:port][/database], rediss:// for TLS (valkey:// and valkeys:// too).</summary>
        internal static RedisSettings Parse(string name, string url, string prefix = "kscript:")
        {
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            string kind = scheme > 0 ? url.Substring(0, scheme).ToLowerInvariant() : null;
            if (kind is not ("redis" or "rediss" or "valkey" or "valkeys") || !Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || string.IsNullOrEmpty(uri.Host))
                throw new KScriptException($"The url of the '{name}' redis connection should look like redis://localhost:6379 (rediss:// for TLS), not '{Hidden(url)}'.", ErrorTypes.Config);
            string user = null, password = null;
            if (uri.UserInfo.Length > 0)
            {
                string[] parts = uri.UserInfo.Split(':', 2);
                if (parts.Length == 2)
                {
                    user = NonEmpty(Uri.UnescapeDataString(parts[0]));
                    password = NonEmpty(Uri.UnescapeDataString(parts[1]));
                }
                else password = NonEmpty(Uri.UnescapeDataString(parts[0]));
            }
            int database = 0;
            string path = uri.AbsolutePath.Trim('/');
            if (path.Length > 0 && (!int.TryParse(path, NumberStyles.Integer, CultureInfo.InvariantCulture, out database) || database < 0))
                throw new KScriptException($"The url of the '{name}' redis connection ends with a database number, such as /0, not /{path}.", ErrorTypes.Config);
            return new RedisSettings
            {
                Name = name,
                Host = uri.Host,
                Port = uri.IsDefaultPort || uri.Port <= 0 ? 6379 : uri.Port,
                Username = user,
                Password = password,
                Database = database,
                Tls = kind is "rediss" or "valkeys",
                Prefix = prefix,
            };
        }

        /// <summary>A url with its password hidden, for messages.</summary>
        private static string Hidden(string url)
        {
            int at = url.LastIndexOf('@');
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            return at > 0 && scheme >= 0 && at > scheme ? url.Substring(0, scheme + 3) + "***" + url.Substring(at) : url;
        }
    }
}
