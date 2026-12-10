using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

using KScript.Runtime;

namespace KScript.Searching
{
    /// <summary>
    /// The meilisearch driver: indexes kept by a Meilisearch server, which ranks hits by relevance, forgives typos and
    /// stays fast with millions of documents. It talks to Meilisearch's HTTP API at <c>search.url</c>, with
    /// <c>search.key</c> when the server has a master key. An index is made, and its settings (the searchable,
    /// filterable and sortable fields) are sent, the first time it is used. Unless <c>search.wait</c> is false, every
    /// write waits until Meilisearch has made it, so a search straight after finds it.
    /// </summary>
    internal sealed class MeilisearchEngine : SearchEngine
    {
        private static readonly ConcurrentDictionary<(string Url, string Key, bool Wait), MeilisearchEngine> Engines = new();

        /// <summary>For tests: answers the HTTP requests in place of a real server. Null sends them over the network.</summary>
        internal static HttpMessageHandler Handler { get; set; }

        /// <summary>The longest a write is waited for.</summary>
        internal static TimeSpan WaitLimit { get; set; } = TimeSpan.FromSeconds(60);

        private readonly string url;
        private readonly string key;
        private readonly bool wait;
        private readonly HttpClient client;

        /// <summary>The settings each index was last sent, so they are sent again only when they change.</summary>
        private readonly ConcurrentDictionary<string, string> sent = new(StringComparer.Ordinal);

        private MeilisearchEngine(string url, string key, bool wait)
        {
            this.url = url;
            this.key = key;
            this.wait = wait;
            client = new HttpClient(Handler ?? new SocketsHttpHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };
        }

        public static MeilisearchEngine For(string url, string key, bool wait) =>
            Engines.GetOrAdd((url, key, wait), k => new MeilisearchEngine(k.Url, k.Key, k.Wait));

        /// <summary>Forgets the engines made so far, for tests.</summary>
        internal static void Reset() => Engines.Clear();

        public override string Driver => "meilisearch";

        /// <summary>An answer: its status, and its body read as JSON (null when empty).</summary>
        private sealed record Answer(HttpStatusCode Status, object Body)
        {
            public bool Ok => (int)Status is >= 200 and < 300;

            /// <summary>Meilisearch's code for an error, such as index_not_found.</summary>
            public string Code => (Body as ScriptMap)?.GetValueOrDefault("code") as string;

            public string Message => (Body as ScriptMap)?.GetValueOrDefault("message") as string ?? $"HTTP {(int)Status}";
        }

        private Answer Send(HttpMethod method, string path, object body = null)
        {
            using var request = new HttpRequestMessage(method, url + path);
            if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (body != null) request.Content = new StringContent(Values.ToJson(body), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = client.Send(request);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
            {
                throw new KScriptException($"Can't reach Meilisearch at {url}: {e.Message}. Is it running? An environment starts one with ->provide([Meilisearch]) (kscript provider add meilisearch).", ErrorTypes.Network);
            }
            using (response)
            {
                string text = new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
                object parsed = text.Trim().Length == 0 ? null : Values.ParseJson(text);
                var answer = new Answer(response.StatusCode, parsed);
                if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new KScriptException($"Meilisearch at {url} refused the key: {answer.Message} Set search.key in the config to its master key or an API key (or the {SearchConfig.KeyVariable} environment variable).", ErrorTypes.Config);
                return answer;
            }
        }

        private static string Path(string uid, string rest = "") => "/indexes/" + Uri.EscapeDataString(uid) + rest;

        /// <summary>Fails with Meilisearch's own words unless the answer is fine, or one of the codes that are.</summary>
        private static Answer Check(Answer answer, params string[] fine)
        {
            if (answer.Ok || fine.Contains(answer.Code)) return answer;
            throw new KScriptException($"Meilisearch: {answer.Message}", ErrorTypes.Query);
        }

        /// <summary>Waits for the task a write queued, unless search.wait is false. A task that fails is an error.</summary>
        private void Await(Answer answer, params string[] fine)
        {
            Check(answer, fine);
            if (!wait || !answer.Ok || (answer.Body as ScriptMap)?.GetValueOrDefault("taskUid") is not double task) return;
            DateTime until = DateTime.UtcNow + WaitLimit;
            int pause = 5;
            while (true)
            {
                ScriptMap state = Check(Send(HttpMethod.Get, "/tasks/" + task.ToString(CultureInfo.InvariantCulture))).Body as ScriptMap;
                string status = state?.GetValueOrDefault("status") as string;
                if (status == "succeeded") return;
                if (status is "failed" or "canceled")
                {
                    var error = state.GetValueOrDefault("error") as ScriptMap;
                    if (fine.Contains(error?.GetValueOrDefault("code") as string)) return;
                    throw new KScriptException($"Meilisearch: {error?.GetValueOrDefault("message") as string ?? "the task was " + status}", ErrorTypes.Query);
                }
                if (DateTime.UtcNow > until) throw new KScriptException($"Meilisearch hadn't finished task {task} after {WaitLimit.TotalSeconds:0} seconds.", ErrorTypes.Timeout);
                Thread.Sleep(pause);
                pause = Math.Min(pause * 2, 200);
            }
        }

        /// <summary>Makes the index, and sends its settings, when they haven't been sent yet.</summary>
        private void Ensure(SearchIndex index)
        {
            var settings = new ScriptMap(StringComparer.Ordinal)
            {
                ["searchableAttributes"] = index.Searchable.Count > 0 ? index.Searchable.Cast<object>().ToList() : new List<object> { "*" },
                ["filterableAttributes"] = index.Filterable.Cast<object>().ToList(),
                ["sortableAttributes"] = index.Sortable.Cast<object>().ToList(),
            };
            string json = Values.ToJson(settings);
            if (sent.TryGetValue(index.Uid, out string last) && last == json) return;
            Await(Send(HttpMethod.Post, "/indexes", new ScriptMap(StringComparer.Ordinal) { ["uid"] = index.Uid, ["primaryKey"] = index.Key }), "index_already_exists");
            Await(Send(HttpMethod.Patch, Path(index.Uid, "/settings"), settings));
            sent[index.Uid] = json;
        }

        public override void Add(SearchIndex index, IReadOnlyList<ScriptMap> documents)
        {
            Ensure(index);
            for (int at = 0; at < documents.Count; at += 1000)
                Await(Send(HttpMethod.Post, Path(index.Uid, "/documents?primaryKey=" + Uri.EscapeDataString(index.Key)), documents.Skip(at).Take(1000).Cast<object>().ToList()));
        }

        public override void Remove(SearchIndex index, IReadOnlyList<object> keys) =>
            Await(Send(HttpMethod.Post, Path(index.Uid, "/documents/delete-batch"), keys.ToList()), "index_not_found");

        public override void Clear(SearchIndex index) =>
            Await(Send(HttpMethod.Delete, Path(index.Uid, "/documents")), "index_not_found");

        /// <summary>A value in a filter: a number, true or false, or quoted text.</summary>
        private static string Literal(object value) => value switch
        {
            double n => n.ToString("R", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => "\"" + Values.ToStr(value).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        };

        /// <summary>The filters as Meilisearch's filter expressions, one per filter, all of which must hold.</summary>
        internal static List<object> Filter(SearchRequest request) => request.Filters.Select(f =>
        {
            string any = string.Join(" OR ", f.AnyOf.Select(v => v == null ? $"{f.Field} IS NULL" : $"{f.Field} = {Literal(v)}"));
            if (f.AnyOf.Count == 0) any = $"{f.Field} IN []";
            return (object)(f.Not ? $"NOT ({any})" : $"({any})");
        }).ToList();

        public override SearchResult Search(SearchIndex index, SearchRequest request, CallContext call)
        {
            Ensure(index);
            var body = new ScriptMap(StringComparer.Ordinal)
            {
                ["q"] = request.Text,
                ["limit"] = (double)request.Limit,
                ["offset"] = (double)request.Offset,
            };
            if (request.Filters.Count > 0) body["filter"] = Filter(request);
            if (request.Order.Count > 0) body["sort"] = request.Order.Select(o => (object)$"{o.Field}:{(o.Descending ? "desc" : "asc")}").ToList();
            Answer answer = Check(Send(HttpMethod.Post, Path(index.Uid, "/search"), body), "index_not_found");
            if (!answer.Ok) return new SearchResult(new List<ScriptMap>(), 0);
            var result = (ScriptMap)answer.Body;
            List<ScriptMap> hits = (result.GetValueOrDefault("hits") as List<object> ?? new List<object>()).OfType<ScriptMap>().ToList();
            double total = result.GetValueOrDefault("estimatedTotalHits") as double? ?? result.GetValueOrDefault("totalHits") as double? ?? hits.Count;
            return new SearchResult(hits, total);
        }

        public override double Count(SearchIndex index, CallContext call)
        {
            Answer answer = Check(Send(HttpMethod.Get, Path(index.Uid, "/stats")), "index_not_found");
            return answer.Ok ? (answer.Body as ScriptMap)?.GetValueOrDefault("numberOfDocuments") as double? ?? 0 : 0;
        }
    }
}
