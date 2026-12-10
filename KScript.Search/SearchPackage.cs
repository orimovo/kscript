using KScript.Data;
using KScript.Metadata;
using KScript.Runtime;

namespace KScript.Searching
{
    /// <summary>
    /// KScript.Search: full-text search. A model that extends <c>Searchable</c> keeps its records in an index as they
    /// are saved and deleted, and <c>Book->search('dune')</c> finds them; <c>@search('books')</c> is an index of
    /// documents a script adds itself. The driver (Meilisearch, the database or memory) comes from <c>search</c> in
    /// the project's config.
    /// </summary>
    public sealed class SearchPackage : KScriptPackage
    {
        public override string Name => "KScript.Search";

        public override string Description => "Full-text search: searchable models kept in step as they are saved, and indexes of your own, with Meilisearch, database and memory drivers.";

        private static int listening;

        /// <summary>A script KScript.Search ships, from its embedded resources.</summary>
        private static string Embedded(string name)
        {
            using Stream stream = typeof(SearchPackage).Assembly.GetManifestResourceStream("KScript.Search.Sources." + name)
                ?? throw new InvalidOperationException($"KScript.Search is missing its script {name}.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        /// <summary>Keeps a searchable model's index in step with a record that was just saved or deleted.</summary>
        internal static void Sync(CallContext call, Record record, bool deleted)
        {
            ModelInfo model = ModelInfo.Of(record);
            if (model?.Table == null || !model.Marks.Contains(ModelInfo.SearchMark)) return;
            SearchIndex index = SearchIndex.ForModel(call, model);
            SearchEngine engine = index.Engine;
            // The database driver searches the table itself, so there is nothing to keep in step.
            if (engine is DatabaseEngine) return;
            if (deleted) engine.Remove(index, new[] { Documents.Value(record.GetValueOrDefault(index.Key)) });
            else engine.Add(index, new[] { Documents.Of(index, record) });
        }

        /// <summary>The index @search() names: a searchable model's, or a plain one by name.</summary>
        private static SearchIndex IndexFor(CallContext c)
        {
            object given = Values.Unwrap(c.Need(0));
            if (given is RecordType type)
            {
                ModelInfo model = ModelInfo.Of(type) ?? throw c.Error($"@search() takes a model, such as @search(Book), and {type.Name} isn't one.", ErrorTypes.Type);
                if (c.Has(1, "key") || c.Has(2, "searchable") || c.Has(3, "filterable") || c.Has(4, "sortable"))
                    throw c.Error($"A model's index takes its key and fields from the model: set searchable:, filterable: and sortable: on model {model.Name}(...).", ErrorTypes.Argument);
                return SearchIndex.ForModel(c, model);
            }
            if (given is not string name) throw c.Error($"@search() takes an index's name, such as @search('books'), or a searchable model, such as @search(Book), not {Values.Describe(given)}.", ErrorTypes.Argument);
            List<string> Fields(int at, string option)
            {
                object value = Values.Unwrap(c.Arg(at, option));
                if (value == null) return new List<string>();
                if (value is not List<object> list) throw c.Error($"{option}: lists field names, such as [title, author].", ErrorTypes.Argument);
                return list.Select(v => Values.Unwrap(v) switch
                {
                    BareWord w => w.Name,
                    string s when SearchIndex.IsName(s) => s,
                    var other => throw c.Error($"{option}: lists field names, such as [title, author], not {Values.Describe(other)}.", ErrorTypes.Argument),
                }).Distinct().ToList();
            }
            object key = Values.Unwrap(c.Arg(1, "key"));
            return SearchIndex.Plain(c, name, key is BareWord w ? w.Name : key != null ? Values.ToStr(key) : "id",
                Fields(2, "searchable"), Fields(3, "filterable"), Fields(4, "sortable"));
        }

        private static SearchIndex IndexOf(object target, CallContext c) =>
            target as SearchIndex ?? throw c.Error($"{c.Display} works on a search index, such as @search('books'), not {Values.Describe(target)}.", ErrorTypes.Type);

        private static SearchQuery QueryOf(object target, CallContext c) =>
            target as SearchQuery ?? throw c.Error($"{c.Display} works on a search, such as Book->search('dune'), not {Values.Describe(target)}.", ErrorTypes.Type);

        protected override void Register(PackageBuilder p)
        {
            if (Interlocked.Exchange(ref listening, 1) == 0) ModelHooks.Written += Sync;
            p.Source("searchable.kscript", Embedded("searchable.kscript"));
            ModelInfo.MarkMixin(Name, "Searchable", ModelInfo.SearchMark);

            var command = p.Command("search", "index, key?: string, searchable?: string[], filterable?: string[], sortable?: string[]",
                "A search index: @search('books') for documents you add yourself, with the field that names each one (key, id by default) and the fields it searches, filters and sorts on; or @search(Book) for a searchable model's, which saving its records keeps in step. Where its documents live comes from search.driver in the config: meilisearch, database (the default) or memory.",
                KType.SearchIndex, IndexFor,
                "<let name=\"books\" value=\"@search('books', filterable: [genre])\" />\n<do>$books->add([{ id: 1, title: 'Dune', genre: 'sf' }, { id: 2, title: 'Emma', genre: 'classic' }])</do>\n<echo>{ $books->search('dune')->first().title }</echo>");
            // Field names are written as bare words, as a model's are: filterable: [genre].
            command.Info.KeepsBareWords = true;

            foreach (var f in SearchIndex.Fields)
                p.Field(KType.SearchIndex, f.Name, f.Type, f.Description);
            foreach (var m in SearchIndex.Methods)
                p.Method(KType.SearchIndex, m.Name, m.Params, m.Description, m.Returns, (t, c) => IndexOf(t, c).Invoke(c, m.Name));
            foreach (var m in SearchQuery.Methods)
            {
                p.Method(KType.SearchQuery, m.Name, m.Params, m.Description, m.Returns, (t, c) => QueryOf(t, c).Invoke(c, m.Name)).Info.KeepsBareWords = m.Bare;
            }

            var search = p.Method(KType.Model, "search", "text?: string",
                "Searches a searchable model's records for the words in text, best match first: Book->search('dune')->get(). ->where() and ->order_by() narrow and sort it by the model's filterable and sortable fields. No text finds every record.",
                KType.SearchQuery, (t, c) =>
                {
                    ModelInfo model = ModelInfo.Of(t) ?? throw c.Error($"->search() is a model's, such as Book->search('dune'), not {Values.Describe(t)}'s.", ErrorTypes.Type);
                    return new SearchQuery(SearchIndex.ForModel(c, model), c.Has(0) && c.Arg(0) != null ? Values.ToStr(c.Arg(0)) : string.Empty);
                });
            search.Info.Role = CallableRole.Records;
            foreach (CallableInfo method in p.Methods.Where(m => m.ReceiverType == KType.SearchQuery)) method.Role = CallableRole.Records;

            p.Examples(
                ("model->search", Books + "<echo>{ Book->search('dune')->get()->pluck(title) }</echo>"),
                ("search_index->search", Shelf + "<echo>{ $shelf->search('emma')->first().title }</echo>"),
                ("search_index->add", Shelf + "<echo>{ $shelf->add({ id: 3, title: 'Persuasion', genre: 'classic' }) } added</echo>"),
                ("search_index->remove", Shelf + "<do>$shelf->remove(2)</do>\n<echo>{ $shelf->count() } left</echo>"),
                ("search_index->clear", Shelf + "<do>$shelf->clear()</do>\n<echo>{ $shelf->count() } left</echo>"),
                ("search_index->import", Books + "<echo>{ @search(Book)->import() } books in the index</echo>"),
                ("search_index->count", Shelf + "<echo>{ $shelf->count() } books</echo>"),
                ("search_index.name", Books + "<echo>{ @search(Book).name }</echo>"),
                ("search_index.driver", Shelf + "<echo>{ $shelf.driver }</echo>"),
                ("search_query->where", Books + "<echo>{ Book->search()->where(genre: 'sf')->get()->pluck(title) }</echo>"),
                ("search_query->where_not", Books + "<echo>{ Book->search()->where_not(genre: 'sf')->get()->pluck(title) }</echo>"),
                ("search_query->order_by", Books + "<echo>{ Book->search()->order_by(year: desc)->get()->pluck(title) }</echo>"),
                ("search_query->limit", Books + "<echo>{ Book->search()->order_by(year)->limit(2)->get()->pluck(title) }</echo>"),
                ("search_query->offset", Books + "<echo>{ Book->search()->order_by(year)->offset(1)->get()->pluck(title) }</echo>"),
                ("search_query->get", Books + "<echo>{ Book->search('frank herbert')->get()->pluck(title) }</echo>"),
                ("search_query->first", Books + "<echo>{ Book->search('emma')->first().author }</echo>"),
                ("search_query->count", Books + "<echo>{ Book->search()->where(genre: 'classic')->count() } classics</echo>"),
                ("search_query->paginate", Books + "<let name=\"page\" value=\"Book->search()->order_by(year)->paginate(per_page: 2, page: 1)\" />\n<echo>{ $page.items->pluck(title) } of { $page.total }</echo>"));
        }

        /// <summary>Searchable books, for the examples: declared, their table made, and three of them saved.</summary>
        private const string Books =
            "<model name=\"Book\" with=\"Searchable\" fields=\"title: string, author: string, genre: string, year: int\" searchable=\"title, author\" filterable=\"genre\" sortable=\"year\" />\n" +
            "<do>$db->create_table(Book)</do>\n" +
            "<do>Book->create(title: 'Dune', author: 'Frank Herbert', genre: 'sf', year: 1965); Book->create(title: 'Emma', author: 'Jane Austen', genre: 'classic', year: 1815); Book->create(title: 'Hyperion', author: 'Dan Simmons', genre: 'sf', year: 1989)</do>\n";

        /// <summary>A plain index with two books, for the examples.</summary>
        private const string Shelf =
            "<let name=\"shelf\" value=\"@search('shelf', filterable: [genre])\" />\n" +
            "<do>$shelf->clear(); $shelf->add([{ id: 1, title: 'Dune', genre: 'sf' }, { id: 2, title: 'Emma', genre: 'classic' }])</do>\n";
    }
}
