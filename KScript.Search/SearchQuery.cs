using KScript.Data;
using KScript.Metadata;
using KScript.Runtime;

namespace KScript.Searching
{
    /// <summary>
    /// A search, built up a step at a time like a database query and run by <c>->get()</c>, <c>->first()</c>,
    /// <c>->count()</c> or <c>->paginate()</c>: <c>Book->search('dune')->where(genre: 'sf')->order_by(year: desc)->get()</c>.
    /// Each step gives a new search, so a search can be kept and narrowed several ways.
    /// </summary>
    internal sealed record SearchQuery(SearchIndex Index, string Text) : IKObject
    {
        /// <summary>How many hits ->get() gives without ->limit(), as Meilisearch does.</summary>
        public const int DefaultLimit = 20;

        /// <summary>The most hits one search can give: Meilisearch's own limit.</summary>
        public const int MostHits = 1000;

        private IReadOnlyList<(string Field, List<object> AnyOf, bool Not)> Filters { get; init; } = Array.Empty<(string, List<object>, bool)>();

        private IReadOnlyList<(string Field, bool Descending)> Order { get; init; } = Array.Empty<(string, bool)>();

        private int? Limit { get; init; }

        private int Offset { get; init; }

        public string TypeName => KType.SearchQuery;

        public string ToText() => $"search of {Index.Name} for '{Text}'";

        public override string ToString() => ToText();

        public bool TryGetMember(string name, out object value)
        {
            value = null;
            return false;
        }

        public bool TryCallMethod(CallContext call, string name, out object result)
        {
            result = null;
            return false;
        }

        /// <summary>The field a search names, as the index keeps it: a relation's own column for a model's relation.</summary>
        private string Field(string name, IReadOnlyList<string> allowed, string option, string method)
        {
            string field = name;
            if (Index.Model is ModelInfo model && model.Column(name) == null && model.Relation(name)?.ForeignKey is string key) field = key;
            if (allowed.Contains(field)) return field;
            string owner = Index.Model != null ? $"model {Index.Model.Name}({option}: [...])" : $"@search('{Index.Name}', {option}: [...])";
            string listed = allowed.Count > 0 ? $"It can {(option == "filterable" ? "filter on" : "sort by")} {AndList(allowed)}. " : string.Empty;
            throw new KScriptException($"->{method}() can't use {name}: the {Index.Name} index doesn't list it as {option}. {listed}Add it to {owner}.", ErrorTypes.Argument);
        }

        private static string AndList(IReadOnlyList<string> words) =>
            words.Count <= 1 ? string.Concat(words) : string.Join(", ", words.Take(words.Count - 1)) + " and " + words[words.Count - 1];

        private static string Word(object value, string method) => Values.Unwrap(value) switch
        {
            BareWord w => w.Name,
            string s when s.Trim().Length > 0 => s.Trim(),
            _ => throw new KScriptException($"->{method}() needs a field name, such as year, not {Values.Describe(value)}.", ErrorTypes.Argument),
        };

        /// <summary>->where() and ->where_not(): names and values, or maps of them; a list means any of its values.</summary>
        private SearchQuery Filtered(CallContext call, string method, bool not)
        {
            var pairs = new List<KeyValuePair<string, object>>();
            foreach (object argument in call.Args)
            {
                if (Values.Unwrap(argument) is not ScriptMap map)
                    throw new KScriptException($"->{method}() takes fields and values, such as genre: 'sf', not {Values.Describe(argument)}.", ErrorTypes.Argument);
                pairs.AddRange(map);
            }
            pairs.AddRange(call.Named);
            if (pairs.Count == 0) throw new KScriptException($"->{method}() needs a field and a value, such as genre: 'sf' or year: [2001, 2002].", ErrorTypes.Argument);
            var filters = Filters.ToList();
            foreach (var (name, value) in pairs)
            {
                object given = value is BareWord w ? w.Name : value;
                List<object> anyOf = Values.Unwrap(given) is List<object> list ? list.Select(Documents.Value).ToList() : new List<object> { Documents.Value(given) };
                if (anyOf.Any(v => v is List<object> or ScriptMap))
                    throw new KScriptException($"->{method}() compares {name} with plain values, such as 'sf', 3 or true, not {Values.Describe(value)}.", ErrorTypes.Argument);
                filters.Add((Field(name, Index.Filterable, "filterable", method), anyOf, not));
            }
            return this with { Filters = filters };
        }

        /// <summary>->order_by(year) or ->order_by(year: desc, title: asc).</summary>
        private SearchQuery Ordered(CallContext call)
        {
            var order = Order.ToList();
            foreach (object argument in call.Args) order.Add((Field(Word(argument, "order_by"), Index.Sortable, "sortable", "order_by"), false));
            foreach (var (name, value) in call.Named)
            {
                string direction = Word(value, "order_by").ToLowerInvariant();
                if (direction is not ("asc" or "desc")) throw new KScriptException($"->order_by() sorts asc or desc, not '{direction}': {name}: desc.", ErrorTypes.Argument);
                order.Add((Field(name, Index.Sortable, "sortable", "order_by"), direction == "desc"));
            }
            if (order.Count == Order.Count) throw new KScriptException("->order_by() needs a field: ->order_by(year), or ->order_by(year: desc).", ErrorTypes.Argument);
            return this with { Order = order };
        }

        private static int Count(object value, string what, int most = int.MaxValue)
        {
            double n = Values.ToNumber(value, what);
            if (n < 0 || n != Math.Floor(n)) throw new KScriptException($"{what} is a whole number of 0 or more, not {Values.ToStr(value)}.", ErrorTypes.Argument);
            if (n > most) throw new KScriptException($"{what} is at most {most}: a search gives at most {MostHits} hits.", ErrorTypes.Argument);
            return (int)n;
        }

        private SearchRequest Request(int? limit = null, int? offset = null) => new SearchRequest
        {
            Text = Text,
            Filters = Filters.Select(f => (f.Field, f.AnyOf, f.Not)).ToList(),
            Order = Order.ToList(),
            Limit = Math.Min(limit ?? Limit ?? DefaultLimit, Math.Max(0, MostHits - (offset ?? Offset))),
            Offset = offset ?? Offset,
        };

        /// <summary>The hits of one request: a model's records in the order found, or a plain index's documents.</summary>
        private (List<object> Items, double Total) Run(CallContext call, SearchRequest request)
        {
            SearchResult result = Index.Engine.Search(Index, request, call);
            if (Index.Model == null) return (result.Hits.Cast<object>().ToList(), result.Total);
            var keys = result.Hits.Select(h => h.GetValueOrDefault(Index.Key)).ToList();
            if (keys.Count == 0) return (new List<object>(), result.Total);
            // The records themselves come from the table, so they are up to date; one deleted since it was indexed is left out.
            var byKey = new Dictionary<string, object>(StringComparer.Ordinal);
            Query query = Index.ModelQuery(call);
            foreach (object row in query.And(query.Equalities(new[] { new KeyValuePair<string, object>(Index.Key, keys) }, "search")).Get(call))
                if (row is Record r) byKey[Documents.KeyText(r.GetValueOrDefault(Index.Key))] = r;
            return (keys.Select(k => byKey.GetValueOrDefault(Documents.KeyText(k))).Where(r => r != null).ToList(), result.Total);
        }

        internal object Invoke(CallContext call, string name)
        {
            switch (name)
            {
                case "where":
                    return Filtered(call, name, not: false);
                case "where_not":
                    return Filtered(call, name, not: true);
                case "order_by":
                    return Ordered(call);
                case "limit":
                    return this with { Limit = Count(call.Need(0), "->limit()", MostHits) };
                case "offset":
                    return this with { Offset = Count(call.Need(0), "->offset()", MostHits) };
                case "get":
                    return Run(call, Request()).Items;
                case "first":
                    return Run(call, Request(limit: 1)).Items.FirstOrDefault();
                case "count":
                    return Run(call, Request(limit: 0, offset: 0)).Total;
                case "paginate":
                {
                    int perPage = call.Has(0) && call.Arg(0) != null ? Count(call.Arg(0), "per_page", MostHits) : 15;
                    if (perPage < 1) throw new KScriptException("->paginate() needs per_page of 1 or more.", ErrorTypes.Argument);
                    object pageArgument = call.Has(1) ? call.Arg(1) : null;
                    int page = pageArgument != null && double.TryParse(Values.ToStr(pageArgument), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out double p) && p >= 1 && p <= MostHits ? (int)p : 1;
                    int skip = (page - 1) * perPage;
                    var (items, total) = Run(call, Request(limit: perPage, offset: Math.Min(skip, MostHits)));
                    if (skip >= MostHits) items = new List<object>();
                    int last = Math.Max(1, (int)Math.Ceiling(Math.Min(total, MostHits) / perPage));
                    int from = items.Count == 0 ? 0 : skip + 1;
                    return new ScriptMap(StringComparer.Ordinal)
                    {
                        ["items"] = items,
                        ["page"] = (double)page,
                        ["per_page"] = (double)perPage,
                        ["total"] = total,
                        ["last_page"] = (double)last,
                        ["from"] = (double)from,
                        ["to"] = (double)(items.Count == 0 ? 0 : from + items.Count - 1),
                        ["has_more"] = page < last,
                    };
                }
                default:
                    return null;
            }
        }

        internal static readonly (string Name, string Params, string Description, string Returns, bool Bare)[] Methods =
        {
            ("where", "conditions...: Self", "Keeps the hits whose fields have these values: `genre: 'sf'`, or a list for any of them, `year: [2001, 2002]`. Each field must be one the index lists as filterable.", KType.SearchQuery, true),
            ("where_not", "conditions...: Self", "Leaves out the hits whose fields have these values. Each field must be filterable.", KType.SearchQuery, true),
            ("order_by", "columns...: Self.fields", "Sorts hits that match as well as each other: `->order_by(year)`, `->order_by(year: desc, title: asc)`. Each field must be one the index lists as sortable.", KType.SearchQuery, true),
            ("limit", "count: number", "Gives at most this many hits (20 when not given, and never more than 1000).", KType.SearchQuery, false),
            ("offset", "count: number", "Skips this many hits first, for the next page.", KType.SearchQuery, false),
            ("get", "", "Runs the search: the hits, best first. A model's search gives its records, read fresh from its table; a plain index's gives its documents.", "Self[]", false),
            ("first", "", "Runs the search for its best hit, or null when nothing matches.", "Self?", false),
            ("count", "", "How many documents match in all, without reading them. Past 1000, Meilisearch gives an estimate.", KType.Number, false),
            ("paginate", "per_page?: number, page?", "One page of hits: { items, page, per_page, total, last_page, from, to, has_more }, like a database query's ->paginate(). per_page is 15 by default; page can be text such as $query.page.", KType.Map, false),
        };
    }
}
