using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

using KScript.Runtime;

namespace KScript.Net
{
    /// <summary>
    /// A log provider that sends entries to Sentry, each as an event: <c>{ type: 'sentry', level: 'error' }</c> in
    /// logging.providers. The project's DSN comes from the environment variable <c>dsn_env</c> names (SENTRY_DSN by
    /// default), so the key stays out of the settings. <c>environment</c> and <c>release</c> tag the
    /// events. An entry from a failed request becomes an event with the error's type, file and line as its exception,
    /// and the request and its calls as extra data. Events are held until the run ends or the log is flushed, at most
    /// 100, and then sent one after another.
    /// </summary>
    public sealed class SentryLogProvider : ILogProvider
    {
        /// <summary>The most events held to send at once; later ones are left out until the next flush.</summary>
        internal const int MaxPending = 100;

        private readonly HttpClient client;
        private readonly Uri envelope;
        private readonly string dsn;
        private readonly string auth;
        private readonly string environment;
        private readonly string release;
        private readonly List<string> pending = new List<string>();

        public SentryLogProvider(LogProviderContext c, HttpClient client)
        {
            this.client = client;
            string variable = c.Str("dsn_env", "SENTRY_DSN");
            dsn = c.Host.EnvironmentVariable(variable)
                ?? throw new KScriptException($"{c.Where} needs the project's DSN: set the {variable} environment variable (or dsn_env to name another).", ErrorTypes.Config);
            (envelope, string key) = Parse(dsn, c.Where);
            auth = $"Sentry sentry_version=7, sentry_key={key}, sentry_client=kscript/{KScript.Runtime.Timing.TimingReport.KScriptVersion}";
            environment = c.Str("environment");
            release = c.Str("release");
        }

        /// <summary>Where a DSN's events go (https://host/api/PROJECT/envelope/) and its public key.</summary>
        internal static (Uri Envelope, string Key) Parse(string dsn, string where)
        {
            if (!Uri.TryCreate(dsn, UriKind.Absolute, out Uri uri) || (uri.Scheme != "https" && uri.Scheme != "http") || string.IsNullOrEmpty(uri.UserInfo))
                throw new KScriptException($"{where}: the Sentry DSN should look like https://KEY@o0.ingest.sentry.io/PROJECT.", ErrorTypes.Config);
            string key = uri.UserInfo.Split(':')[0];
            string path = uri.AbsolutePath.TrimEnd('/');
            int slash = path.LastIndexOf('/');
            string project = path.Substring(slash + 1);
            if (project.Length == 0)
                throw new KScriptException($"{where}: the Sentry DSN should end with the project's number, as in https://KEY@o0.ingest.sentry.io/PROJECT.", ErrorTypes.Config);
            string prefix = path.Substring(0, slash);
            var builder = new UriBuilder(uri.Scheme, uri.Host, uri.Port, $"{prefix}/api/{project}/envelope/");
            return (builder.Uri, key);
        }

        public void Write(LogEntry entry)
        {
            string body = Envelope(entry, dsn, environment, release);
            lock (pending)
            {
                if (pending.Count < MaxPending) pending.Add(body);
            }
        }

        public void Flush()
        {
            List<string> bodies;
            lock (pending)
            {
                if (pending.Count == 0) return;
                bodies = new List<string>(pending);
                pending.Clear();
            }
            foreach (string body in bodies)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, envelope) { Content = new StringContent(body, Encoding.UTF8) };
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-sentry-envelope");
                request.Headers.TryAddWithoutValidation("X-Sentry-Auth", auth);
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using HttpResponseMessage response = client.Send(request, cancel.Token);
                if (!response.IsSuccessStatusCode) throw new KScriptException($"Sentry answered {(int)response.StatusCode} {response.ReasonPhrase}.", ErrorTypes.Http);
            }
        }

        /// <summary>One event in Sentry's envelope format: a header line, an item header line and the event.</summary>
        internal static string Envelope(LogEntry entry, string dsn, string environment = null, string release = null)
        {
            string id = Guid.NewGuid().ToString("N");
            var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteString("event_id", id);
                json.WriteString("timestamp", entry.Time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                json.WriteString("platform", "other");
                json.WriteString("level", entry.Level switch
                {
                    LogLevel.Trace or LogLevel.Debug => "debug",
                    LogLevel.Info => "info",
                    LogLevel.Warn => "warning",
                    LogLevel.Fatal => "fatal",
                    _ => "error",
                });
                if (entry.Category != null) json.WriteString("logger", entry.Category);
                if (environment != null) json.WriteString("environment", environment);
                if (release != null) json.WriteString("release", release);
                ScriptMap fields = entry.Fields ?? new ScriptMap();
                string type = fields.TryGetValue("type", out object t) && t != null ? Values.ToStr(t) : null;
                if (type != null)
                {
                    // A failure: an exception with the error's type, and where it happened as its one frame.
                    json.WriteStartObject("exception");
                    json.WriteStartArray("values");
                    json.WriteStartObject();
                    json.WriteString("type", type);
                    json.WriteString("value", entry.Message);
                    if (fields.TryGetValue("file", out object file) && file != null)
                    {
                        json.WriteStartObject("stacktrace");
                        json.WriteStartArray("frames");
                        json.WriteStartObject();
                        json.WriteString("filename", Values.ToStr(file));
                        if (fields.TryGetValue("line", out object line) && line is double n) json.WriteNumber("lineno", (int)n);
                        json.WriteBoolean("in_app", true);
                        json.WriteEndObject();
                        json.WriteEndArray();
                        json.WriteEndObject();
                    }
                    json.WriteEndObject();
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                else
                {
                    json.WriteStartObject("message");
                    json.WriteString("formatted", entry.Message);
                    json.WriteEndObject();
                }
                if (fields.TryGetValue("method", out object method) && fields.TryGetValue("path", out object path))
                {
                    json.WriteStartObject("request");
                    json.WriteString("method", Values.ToStr(method));
                    json.WriteString("url", Values.ToStr(path));
                    json.WriteEndObject();
                }
                json.WriteStartObject("extra");
                foreach (var kv in fields)
                {
                    json.WritePropertyName(kv.Key);
                    json.WriteRawValue(Values.ToJson(kv.Value));
                }
                if (entry.Script != null) json.WriteString("script", entry.Script);
                json.WriteEndObject();
                json.WriteEndObject();
            }
            string header = $"{{\"event_id\":\"{id}\",\"dsn\":{Values.ToJson(dsn)}}}";
            return header + "\n{\"type\":\"event\"}\n" + Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
        }
    }
}
