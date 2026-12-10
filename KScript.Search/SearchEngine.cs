using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

using KScript.Data;
using KScript.Runtime;

namespace KScript.Searching
{
    /// <summary>What a search asks for: its words, the fields it filters on, its order, and which page of hits.</summary>
    internal sealed class SearchRequest
    {
        /// <summary>The words to find. Empty finds every document.</summary>
        public string Text { get; init; } = string.Empty;

        /// <summary>
        /// The filters, all of which must hold: a document's field is one of <c>AnyOf</c> (or, with <c>Not</c>, none
        /// of them). Values are as they are kept in the index (<see cref="Documents.Value"/>).
        /// </summary>
        public List<(string Field, List<object> AnyOf, bool Not)> Filters { get; init; } = new();

        /// <summary>The order, after relevance: fields with their direction.</summary>
        public List<(string Field, bool Descending)> Order { get; init; } = new();

        public int Limit { get; init; } = SearchQuery.DefaultLimit;

        public int Offset { get; init; }
    }

    /// <summary>One page of hits, best first, and how many documents match in all.</summary>
    internal sealed record SearchResult(List<ScriptMap> Hits, double Total);

    /// <summary>
    /// Where an index's documents live and how they are searched: Meilisearch, the project's database, or memory.
    /// The driver comes from <c>search.driver</c> in the project's config (<see cref="SearchConfig"/>).
    /// </summary>
    internal abstract class SearchEngine
    {
        /// <summary>The driver's name, as config and messages give it.</summary>
        public abstract string Driver { get; }

        /// <summary>Adds documents, or replaces those with the same key.</summary>
        public abstract void Add(SearchIndex index, IReadOnlyList<ScriptMap> documents);

        /// <summary>Takes the documents with these keys out.</summary>
        public abstract void Remove(SearchIndex index, IReadOnlyList<object> keys);

        /// <summary>Takes every document out.</summary>
        public abstract void Clear(SearchIndex index);

        /// <summary>The hits for a request.</summary>
        public abstract SearchResult Search(SearchIndex index, SearchRequest request, CallContext call);

        /// <summary>How many documents the index holds.</summary>
        public abstract double Count(SearchIndex index, CallContext call);
    }

    /// <summary>
    /// Finds documents by their words without a search server, for the memory and database drivers. A document
    /// matches when every word searched for is a word of one of its searchable fields, the last one only needing to
    /// start a word (so a search box finds as it is typed), as Meilisearch does; letters are compared
    /// without case or accents. Hits come by how many words match whole and how early their fields are in
    /// <c>searchable</c>, then in the order asked for, then in the order they were added.
    /// </summary>
    internal static class LocalMatch
    {
        /// <summary>Text as lower-case words without accents: "Crème Brûlée!" is ["creme", "brulee"].</summary>
        public static List<string> Words(string text)
        {
            var words = new List<string>();
            if (string.IsNullOrEmpty(text)) return words;
            var word = new StringBuilder();
            foreach (char c in text.Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetterOrDigit(c))
                {
                    word.Append(char.ToLowerInvariant(c));
                    continue;
                }
                if (word.Length > 0) words.Add(word.ToString());
                word.Clear();
            }
            if (word.Length > 0) words.Add(word.ToString());
            return words;
        }

        /// <summary>The fields searched in a document: those given, else every field holding text, in its order.</summary>
        private static IEnumerable<string> FieldsOf(ScriptMap document, IReadOnlyList<string> searchable) =>
            searchable.Count > 0 ? searchable : document.Where(kv => kv.Value is string || kv.Value is List<object>).Select(kv => kv.Key);

        private static IEnumerable<string> TextOf(object value) => value switch
        {
            null => Enumerable.Empty<string>(),
            string s => new[] { s },
            List<object> list => list.SelectMany(TextOf),
            double n => new[] { n.ToString(CultureInfo.InvariantCulture) },
            _ => new[] { Values.ToStr(value) },
        };

        /// <summary>How well a document matches the words, or -1 when one of them isn't in it.</summary>
        public static double Score(ScriptMap document, IReadOnlyList<string> words, IReadOnlyList<string> searchable)
        {
            if (words.Count == 0) return 0;
            var fields = FieldsOf(document, searchable).Select(f => Words(string.Join(" ", TextOf(document.GetValueOrDefault(f))))).ToList();
            double score = 0;
            for (int at = 0; at < words.Count; at++)
            {
                string word = words[at];
                bool last = at == words.Count - 1;
                double best = -1;
                for (int i = 0; i < fields.Count; i++)
                {
                    double weight = (fields.Count - i) * 2;
                    if (fields[i].Contains(word)) best = Math.Max(best, weight + 1);
                    else if (last && fields[i].Any(w => w.StartsWith(word, StringComparison.Ordinal))) best = Math.Max(best, weight);
                }
                if (best < 0) return -1;
                score += best;
            }
            return score;
        }

        /// <summary>True when a document passes every filter.</summary>
        public static bool Passes(ScriptMap document, SearchRequest request)
        {
            foreach (var (field, anyOf, not) in request.Filters)
            {
                object value = document.GetValueOrDefault(field);
                bool found = anyOf.Any(v => Same(value, v));
                if (found == not) return false;
            }
            return true;
        }

        private static bool Same(object held, object wanted) =>
            held is List<object> list ? list.Any(item => Same(item, wanted)) : Values.StrictEquals(held, wanted);

        /// <summary>Orders what passed by relevance, then the order asked for, then as added; returns one page.</summary>
        public static SearchResult Run(IEnumerable<ScriptMap> documents, SearchRequest request, IReadOnlyList<string> searchable)
        {
            List<string> words = Words(request.Text);
            var matches = documents
                .Where(d => Passes(d, request))
                .Select((d, i) => (Document: d, Score: Score(d, words, searchable), At: i))
                .Where(m => m.Score >= 0)
                .ToList();
            matches.Sort((a, b) =>
            {
                int by = b.Score.CompareTo(a.Score);
                if (by != 0) return by;
                foreach (var (field, descending) in request.Order)
                {
                    by = CompareValues(a.Document.GetValueOrDefault(field), b.Document.GetValueOrDefault(field));
                    if (by != 0) return descending ? -by : by;
                }
                return a.At.CompareTo(b.At);
            });
            return new SearchResult(matches.Skip(request.Offset).Take(request.Limit).Select(m => m.Document).ToList(), matches.Count);
        }

        /// <summary>Sorts as Meilisearch does: numbers before text, and missing values last.</summary>
        private static int CompareValues(object a, object b)
        {
            if (a == null || b == null) return a == null ? (b == null ? 0 : 1) : -1;
            if (a is double x && b is double y) return x.CompareTo(y);
            if (a is double) return -1;
            if (b is double) return 1;
            return string.CompareOrdinal(Values.ToStr(a).ToLowerInvariant(), Values.ToStr(b).ToLowerInvariant());
        }
    }

    /// <summary>
    /// The memory driver: documents kept in kscript's memory, for tests and trying things out. They last while kscript
    /// runs (in kscript serve, every request shares them) and are gone when it stops.
    /// </summary>
    internal sealed class MemoryEngine : SearchEngine
    {
        private static readonly ConcurrentDictionary<string, Store> Indexes = new(StringComparer.Ordinal);

        public static readonly MemoryEngine Instance = new();

        /// <summary>One index's documents by key, in the order they were first added.</summary>
        private sealed class Store
        {
            public readonly object Lock = new();
            public readonly Dictionary<string, ScriptMap> ByKey = new(StringComparer.Ordinal);
            public readonly List<string> Order = new();
        }

        /// <summary>Forgets every index, for tests.</summary>
        internal static void Reset() => Indexes.Clear();

        public override string Driver => "memory";

        private static Store Of(SearchIndex index) => Indexes.GetOrAdd(index.App + "\n" + index.Uid, _ => new Store());

        public override void Add(SearchIndex index, IReadOnlyList<ScriptMap> documents)
        {
            Store store = Of(index);
            lock (store.Lock)
            {
                foreach (ScriptMap document in documents)
                {
                    string key = Documents.KeyText(document[index.Key]);
                    if (!store.ByKey.ContainsKey(key)) store.Order.Add(key);
                    store.ByKey[key] = document;
                }
            }
        }

        public override void Remove(SearchIndex index, IReadOnlyList<object> keys)
        {
            Store store = Of(index);
            lock (store.Lock)
            {
                foreach (string key in keys.Select(Documents.KeyText))
                {
                    if (store.ByKey.Remove(key)) store.Order.Remove(key);
                }
            }
        }

        public override void Clear(SearchIndex index)
        {
            Store store = Of(index);
            lock (store.Lock)
            {
                store.ByKey.Clear();
                store.Order.Clear();
            }
        }

        public override SearchResult Search(SearchIndex index, SearchRequest request, CallContext call)
        {
            Store store = Of(index);
            List<ScriptMap> documents;
            lock (store.Lock) documents = store.Order.Select(k => store.ByKey[k]).ToList();
            return LocalMatch.Run(documents, request, index.Searchable);
        }

        public override double Count(SearchIndex index, CallContext call)
        {
            Store store = Of(index);
            lock (store.Lock) return store.Order.Count;
        }
    }

    /// <summary>
    /// The database driver, the default: no search server needed. A model's index is its own table, so there is
    /// nothing to keep in step: a search reads the records that pass its filters and matches their words. A plain
    /// index's documents are kept in the kscript_search table of the project's database.
    /// </summary>
    internal sealed class DatabaseEngine : SearchEngine
    {
        /// <summary>The table plain indexes keep their documents in.</summary>
        public const string TableName = "kscript_search";

        public static readonly DatabaseEngine Instance = new();

        public override string Driver => "database";

        private static KeyValueTable Table(SearchIndex index) => new KeyValueTable(index.Folder, TableName, host: index.Host);

        private static string Scope(SearchIndex index) => index.App + "/" + index.Uid;

        public override void Add(SearchIndex index, IReadOnlyList<ScriptMap> documents)
        {
            if (index.Model != null) return;
            KeyValueTable table = Table(index);
            foreach (ScriptMap document in documents) table.Put(Scope(index), Documents.KeyText(document[index.Key]), Values.ToJson(document), null);
        }

        public override void Remove(SearchIndex index, IReadOnlyList<object> keys)
        {
            if (index.Model != null) return;
            KeyValueTable table = Table(index);
            foreach (object key in keys) table.Delete(Scope(index), Documents.KeyText(key));
        }

        public override void Clear(SearchIndex index)
        {
            if (index.Model == null) Table(index).Clear(Scope(index), 0);
        }

        private static IEnumerable<ScriptMap> Stored(SearchIndex index) =>
            Table(index).All(Scope(index), 0).Select(e => Values.ParseJson(e.Value) as ScriptMap).Where(d => d != null);

        public override SearchResult Search(SearchIndex index, SearchRequest request, CallContext call)
        {
            if (index.Model == null) return LocalMatch.Run(Stored(index), request, index.Searchable);
            // A model: the records come from its table, already as documents of the fields the index keeps.
            List<ScriptMap> documents = index.ModelQuery(call).Get(call).OfType<Record>().Select(r => Documents.Of(index, r)).ToList();
            return LocalMatch.Run(documents, request, index.Searchable);
        }

        public override double Count(SearchIndex index, CallContext call) =>
            index.Model != null ? index.ModelQuery(call).Count(call) : Table(index).All(Scope(index), 0).Count;
    }
}
