using System.Globalization;

using KScript.Data;
using KScript.Metadata;
using KScript.Runtime;

namespace KScript.Searching
{
    /// <summary>
    /// The project's search settings, from <c>search</c> in its config (kscript.json's "config", or what an
    /// environment's provider sets): <c>{ driver: 'meilisearch', url: 'http://localhost:7700', key: '...' }</c>.
    /// </summary>
    internal sealed class SearchConfig
    {
        public static readonly string[] Drivers = { "database", "memory", "meilisearch" };

        public static readonly string[] Keys = { "driver", "url", "key", "key_env", "prefix", "wait" };

        /// <summary>database (the default, or meilisearch when a url is given), memory or meilisearch.</summary>
        public string Driver { get; private init; } = "database";

        /// <summary>Meilisearch's address.</summary>
        public string Url { get; private init; } = DefaultUrl;

        /// <summary>Meilisearch's API key, or null when it runs without one (in development).</summary>
        public string Key { get; private init; }

        /// <summary>Put before every index's name, so several apps or environments can share one Meilisearch.</summary>
        public string Prefix { get; private init; } = string.Empty;

        /// <summary>Whether writes wait until Meilisearch has made them, so a search straight after finds them.</summary>
        public bool Wait { get; private init; } = true;

        public const string DefaultUrl = "http://localhost:7700";

        /// <summary>The environment variable read for the key when the config names none.</summary>
        public const string KeyVariable = "MEILISEARCH_KEY";

        public static SearchConfig For(KScriptHost host, string folder)
        {
            object section = ConfigValue.For(host, folder).Values.GetValueOrDefault("search");
            if (section == null) return new SearchConfig { Key = Environment.GetEnvironmentVariable(KeyVariable) };
            if (Values.Unwrap(section) is not ScriptMap map)
                throw new KScriptException($"search in the config is a map of settings, such as {{ \"driver\": \"meilisearch\", \"url\": \"{DefaultUrl}\" }}, not {Values.Describe(section)}.", ErrorTypes.Config);
            string unknown = map.Keys.FirstOrDefault(k => !Keys.Contains(k));
            if (unknown != null) throw new KScriptException($"search.{unknown} isn't a search setting. They are {Values.OrList(Keys)}.", ErrorTypes.Config);
            string Text(string name)
            {
                object value = map.GetValueOrDefault(name);
                if (value == null) return null;
                if (Values.Unwrap(value) is not string s || s.Trim().Length == 0) throw new KScriptException($"search.{name} is text, not {Values.Describe(value)}.", ErrorTypes.Config);
                return s.Trim();
            }
            string url = Text("url");
            string driver = Text("driver")?.ToLowerInvariant() ?? (url != null ? "meilisearch" : "database");
            if (!Drivers.Contains(driver)) throw new KScriptException($"search.driver is {Values.OrList(Drivers)}, not '{driver}'.", ErrorTypes.Config);
            if (url != null && (!Uri.TryCreate(url, UriKind.Absolute, out Uri parsed) || parsed.Scheme is not ("http" or "https")))
                throw new KScriptException($"search.url is Meilisearch's address, such as {DefaultUrl}, not '{url}'.", ErrorTypes.Config);
            string keyEnv = Text("key_env");
            object wait = map.GetValueOrDefault("wait");
            if (wait != null && wait is not bool) throw new KScriptException($"search.wait is true or false, not {Values.Describe(wait)}.", ErrorTypes.Config);
            string prefix = Text("prefix") ?? string.Empty;
            if (prefix.Length > 0 && !SearchIndex.IsName(prefix)) throw new KScriptException($"search.prefix may hold letters, digits, - and _, not '{prefix}'.", ErrorTypes.Config);
            return new SearchConfig
            {
                Driver = driver,
                Url = (url ?? DefaultUrl).TrimEnd('/'),
                Key = Text("key") ?? Environment.GetEnvironmentVariable(keyEnv ?? KeyVariable),
                Prefix = prefix,
                Wait = wait is not false,
            };
        }

        /// <summary>The engine these settings use.</summary>
        public SearchEngine Engine() => Driver switch
        {
            "memory" => MemoryEngine.Instance,
            "meilisearch" => MeilisearchEngine.For(Url, Key, Wait),
            _ => DatabaseEngine.Instance,
        };
    }

    /// <summary>How values are kept in an index's documents, so every driver compares and sorts them the same way.</summary>
    internal static class Documents
    {
        /// <summary>
        /// A value as an index keeps it: dates as Unix seconds (so they sort and compare as numbers), a record as its
        /// key, words and other values as text, lists and maps item by item.
        /// </summary>
        public static object Value(object value) => Values.Unwrap(value) switch
        {
            null => null,
            string s => s,
            bool b => b,
            double n => n,
            int i => (double)i,
            long l => (double)l,
            DateTime d => (double)new DateTimeOffset(d.ToUniversalTime()).ToUnixTimeSeconds(),
            BareWord w => w.Name,
            Record r when ModelInfo.Of(r) is ModelInfo m => Value(r.GetValueOrDefault(m.Key)),
            List<object> list => list.Select(Value).ToList(),
            ScriptMap map => map.ToScriptMap(kv => kv.Key, kv => Value(kv.Value), StringComparer.Ordinal),
            var other => Values.ToStr(other),
        };

        /// <summary>A key as text, to compare keys of either kind.</summary>
        public static string KeyText(object key) => Value(key) switch
        {
            double n => n.ToString(CultureInfo.InvariantCulture),
            var other => Values.ToStr(other),
        };

        /// <summary>The document a model's index keeps for a record: its key and the fields the index uses.</summary>
        public static ScriptMap Of(SearchIndex index, Record record)
        {
            var document = new ScriptMap(StringComparer.Ordinal) { [index.Key] = Value(record.GetValueOrDefault(index.Key)) };
            foreach (string field in index.Searchable.Concat(index.Filterable).Concat(index.Sortable))
                document[field] = Value(record.GetValueOrDefault(field));
            return document;
        }

        /// <summary>A document a script gives a plain index, checked for its key.</summary>
        public static ScriptMap Given(SearchIndex index, object value)
        {
            if (Values.Unwrap(value) is not ScriptMap map) throw new KScriptException($"->add() takes maps of fields, such as {{ id: 1, title: 'Dune' }}, not {Values.Describe(value)}.", ErrorTypes.Argument);
            var document = (ScriptMap)Value(map);
            object key = document.GetValueOrDefault(index.Key);
            if (key is not (string or double) || key is string text && !SearchIndex.IsName(text) || key is double n && (n != Math.Floor(n) || n < 0))
                throw new KScriptException($"Each document needs a key in {index.Key}: a whole number, or text of letters, digits, - and _, such as {{ {index.Key}: 1 }}. This one has {Values.Describe(map.GetValueOrDefault(index.Key))}.", ErrorTypes.Argument);
            return document;
        }
    }

    /// <summary>
    /// A search index: <c>@search('books')</c> for documents a script adds itself, or <c>@search(Book)</c> for a model
    /// whose records saving keeps in it. <c>Book->search('dune')</c> searches a model's.
    /// </summary>
    internal sealed class SearchIndex : IKObject
    {
        public string Name { get; private init; }

        /// <summary>The name the driver knows the index by: the config's prefix and the name.</summary>
        public string Uid => Config.Prefix + Name;

        public string App { get; private init; }

        public string Folder { get; private init; }

        public KScriptHost Host { get; private init; }

        /// <summary>The model, for a model's index; null for a plain one.</summary>
        public ModelInfo Model { get; private init; }

        /// <summary>The field that names each document.</summary>
        public string Key { get; private init; } = "id";

        public IReadOnlyList<string> Searchable { get; private init; } = Array.Empty<string>();

        public IReadOnlyList<string> Filterable { get; private init; } = Array.Empty<string>();

        public IReadOnlyList<string> Sortable { get; private init; } = Array.Empty<string>();

        public SearchConfig Config { get; private init; }

        public SearchEngine Engine => Config.Engine();

        public string TypeName => KType.SearchIndex;

        public string ToText() => $"search index {Name} ({Config.Driver})";

        public override string ToString() => ToText();

        /// <summary>True for text that can name an index, a key or a prefix: letters, digits, - and _.</summary>
        public static bool IsName(string text) =>
            !string.IsNullOrEmpty(text) && text.Length <= 400 && text.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_');

        private static (string App, string Folder, KScriptHost Host) Where(CallContext call)
        {
            string folder = call.Module?.Directory ?? call.Host.WorkingDirectory;
            return (AppFolders.CleanName(AppFolders.AppNameFor(folder, call.Module?.Path)), folder, call.Host);
        }

        /// <summary>The index of a model that extends Searchable.</summary>
        public static SearchIndex ForModel(CallContext call, ModelInfo model)
        {
            if (!model.Marks.Contains(ModelInfo.SearchMark))
                throw new KScriptException($"{model.Name} isn't searchable: it needs to extend Searchable from KScript.Search, such as model {model.Name} extends Searchable {{ ... }}.", ErrorTypes.Type);
            var (app, folder, host) = Where(call);
            string Column(string field)
            {
                if (model.Column(field) != null) return field;
                if (model.Relation(field)?.ForeignKey is string key && model.Column(key) != null) return key;
                throw new KScriptException($"{model.Name}.{field} is a list of other records, which a search can't keep. Name a field of {model.Name} itself.", ErrorTypes.Type);
            }
            List<string> searchable = model.Searchable.Count > 0
                ? model.Searchable.Select(Column).ToList()
                : model.Columns.Where(c => !c.IsKey && c.References == null && c.Kind is ColumnKind.Text or ColumnKind.Email or ColumnKind.Handle && !model.Hidden.Contains(c.Name)).Select(c => c.Name).ToList();
            return new SearchIndex
            {
                Name = model.Table,
                App = app,
                Folder = folder,
                Host = host,
                Model = model,
                Key = model.Key,
                Searchable = searchable,
                Filterable = model.Filterable.Select(Column).ToList(),
                Sortable = model.Sortable.Select(Column).ToList(),
                Config = SearchConfig.For(host, folder),
            };
        }

        /// <summary>A plain index, by name, with the fields it searches, filters and sorts on.</summary>
        public static SearchIndex Plain(CallContext call, string name, string key, IReadOnlyList<string> searchable, IReadOnlyList<string> filterable, IReadOnlyList<string> sortable)
        {
            if (!IsName(name)) throw new KScriptException($"'{name}' can't name a search index: use letters, digits, - and _, such as 'books'.", ErrorTypes.Argument);
            if (!IsName(key)) throw new KScriptException($"key: names the field that names each document, such as id, not '{key}'.", ErrorTypes.Argument);
            var (app, folder, host) = Where(call);
            return new SearchIndex
            {
                Name = name,
                App = app,
                Folder = folder,
                Host = host,
                Key = key,
                Searchable = searchable,
                Filterable = filterable,
                Sortable = sortable,
                Config = SearchConfig.For(host, folder),
            };
        }

        /// <summary>A query on the model's records: what a model's index holds.</summary>
        public Query ModelQuery(CallContext call) => new Query(Database.For(call, Model), Model.Table, Model);

        /// <summary>The documents for what <c>->add()</c> or <c>->remove()</c> is given: one, or a list.</summary>
        private static IEnumerable<object> Items(object given) => Values.Unwrap(given) is List<object> list ? list : new[] { given };

        /// <summary>Adds a model's records, or a plain index's documents. Returns how many.</summary>
        public double Add(CallContext call, object given)
        {
            var documents = new List<ScriptMap>();
            foreach (object item in Items(given))
            {
                if (Model == null)
                {
                    documents.Add(Documents.Given(this, item));
                    continue;
                }
                if (item is not Record record || ModelInfo.Of(record) != Model)
                    throw new KScriptException($"The {Name} index holds {Model.Name} records, not {Values.Describe(item)}.", ErrorTypes.Argument);
                documents.Add(Documents.Of(this, record));
            }
            if (documents.Count > 0) Engine.Add(this, documents);
            return documents.Count;
        }

        /// <summary>Takes out documents by key, or a model's records. Returns how many were given.</summary>
        public double Remove(CallContext call, object given)
        {
            var keys = Items(given).Select(item => item is Record r ? r.GetValueOrDefault(Key) : item).Select(Documents.Value).ToList();
            if (keys.Any(k => k is not (string or double)))
                throw new KScriptException($"->remove() takes keys, such as 1 or [1, 2]{(Model != null ? $", or {Model.Name} records" : string.Empty)}.", ErrorTypes.Argument);
            if (keys.Count > 0) Engine.Remove(this, keys);
            return keys.Count;
        }

        /// <summary>Fills a model's index from its table again. Returns how many records it now holds.</summary>
        public double Import(CallContext call)
        {
            if (Model == null) throw new KScriptException($"->import() fills a model's index from its table, and {Name} isn't a model's: use ->add() to give it documents.", ErrorTypes.Argument);
            SearchEngine engine = Engine;
            engine.Clear(this);
            double count = 0;
            if (engine is DatabaseEngine) return ModelQuery(call).Count(call);
            ModelQuery(call).Chunk(call, 500, new NativeFunction("import", c =>
            {
                List<ScriptMap> documents = c.List(0).OfType<Record>().Select(r => Documents.Of(this, r)).ToList();
                engine.Add(this, documents);
                count += documents.Count;
                return null;
            }));
            return count;
        }

        public bool TryGetMember(string name, out object value)
        {
            value = name switch
            {
                "name" => Name,
                "driver" => Config.Driver,
                _ => null,
            };
            return value != null;
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        internal object Invoke(CallContext call, string name) => name switch
        {
            "add" => Add(call, call.Need(0)),
            "remove" => Remove(call, call.Need(0)),
            "clear" => Clear(),
            "import" => Import(call),
            "search" => new SearchQuery(this, call.Has(0) && call.Arg(0) != null ? Values.ToStr(call.Arg(0)) : string.Empty),
            "count" => Engine.Count(this, call),
            _ => null,
        };

        private object Clear()
        {
            Engine.Clear(this);
            return null;
        }

        internal static readonly (string Name, string Params, string Description, string Returns)[] Methods =
        {
            ("search", "text?: string", "A search of the index for the words in text, best match first: ->where(), ->order_by() and ->limit() narrow it, ->get() runs it. No text finds every document.", KType.SearchQuery),
            ("add", "documents", "Adds documents, or replaces those with the same key: a map such as { id: 1, title: 'Dune' }, or a list of them. A model's index takes its records. Returns how many.", KType.Number),
            ("remove", "keys", "Takes documents out by key: 1, or [1, 2] (or a model's records). Returns how many were given.", KType.Number),
            ("clear", "", "Takes every document out of the index.", KType.Null),
            ("import", "", "Fills a model's index from its table again: what kscript search import does. Returns how many records it now holds.", KType.Number),
            ("count", "", "How many documents the index holds.", KType.Number),
        };

        internal static readonly (string Name, string Type, string Description)[] Fields =
        {
            ("name", KType.String, "The index's name: the model's table for a model's index."),
            ("driver", KType.String, "Where its documents are: meilisearch, database or memory (search.driver in the config)."),
        };
    }
}
