using System.Net;
using System.Text;

using KScript.Runtime;
using KScript.Searching;

namespace KScript.Tests;

/// <summary>
/// KScript.Search: searchable models kept in step as they are saved, @search() indexes, and each driver. The
/// Meilisearch driver talks to <see cref="FakeMeilisearch"/> here, which answers as Meilisearch's API does and keeps
/// what it was sent; <see cref="SearchServerTests"/> runs against a real one when CI starts it.
/// </summary>
public sealed class SearchTests : DataFixture
{
    private readonly string app = "search-" + Guid.NewGuid().ToString("N").Substring(0, 8);

    public SearchTests() => Driver(null);

    /// <summary>Writes kscript.json with the search settings given (none: the database driver), and the database's url when given.</summary>
    private void Driver(string search, string database = null) =>
        FileOf("kscript.json", "{ \"name\": \"" + app + "\", \"config\": { "
            + string.Join(", ", new[]
            {
                search != null ? "\"search\": " + search : null,
                database != null ? "\"database\": { \"connections\": { \"main\": { \"url\": \"" + database + "\" } } }" : null,
            }.Where(s => s != null)) + " } }");

    private new string Run(string code, string file = "app.kscript") => base.Run("import KScript.Search\n" + code, file);

    private string[] Lines(string code, string file = "app.kscript") => Run(code, file).TrimEnd('\n').Split('\n');

    private new KScriptException Fails(string code) => Assert.Throws<KScriptException>(() => Run(code));

    private const string Books = """
        model Book(searchable: [title, author], filterable: [genre, year], sortable: [year]) extends [Searchable, SoftDeletes] {
          title: string
          author: string
          genre: string
          year: int
        }

        $db->create_table(Book)
        $dune = Book->create(title: 'Dune', author: 'Frank Herbert', genre: 'sf', year: 1965)
        $emma = Book->create(title: 'Emma', author: 'Jane Austen', genre: 'classic', year: 1815)
        $hyperion = Book->create(title: 'Hyperion', author: 'Dan Simmons', genre: 'sf', year: 1989)

        """;

    [Fact]
    public void TheDatabaseDriverSearchesAModelsOwnTable()
    {
        Assert.Equal(new[]
        {
            "Dune",
            "Dune",
            "Hyperion, Dune",
            "Emma",
            "2",
            "Emma",
            "Dune, Hyperion",
            "2 of 3",
            "database 3",
            "Hyperion",
        }, Lines(Books + """
            echo Book->search('dune')->get()->pluck(title)
            echo Book->search('herbert fra')->get()->pluck(title)
            echo Book->search()->where(genre: 'sf')->order_by(year: desc)->get()->pluck(title)
            echo Book->search()->where_not(genre: [sf])->get()->pluck(title)
            echo Book->search()->where(year: [1965, 1989])->count()
            echo Book->search('JANE')->first().title
            echo Book->search()->order_by(year)->offset(1)->limit(2)->get()->pluck(title)
            $page = Book->search()->paginate(per_page: 2, page: '1')
            echo "{ $page.items->count() } of { $page.total }"
            echo "{ @search(Book).driver } { @search(Book)->count() }"
            $dune->delete()
            echo Book->search()->where(genre: 'sf')->get()->pluck(title)
            """));
    }

    [Fact]
    public void WordsMatchByTheirStartWithoutCaseOrAccentsAndBetterFieldsComeFirst()
    {
        Assert.Equal(new[] { "Crème brûlée", "0", "Crème brûlée, Tarte", "0" }, Lines("""
            model Recipe(searchable: [title, notes]) extends Searchable {
              title: string
              notes: string
            }
            $db->create_table(Recipe)
            Recipe->create(title: 'Tarte', notes: 'With crème on top')
            Recipe->create(title: 'Crème brûlée', notes: 'Burnt sugar')
            echo Recipe->search('creme bru')->get()->pluck(title)
            echo Recipe->search('cre brulee')->count()
            echo Recipe->search('')->get()->pluck(title)->reverse()
            echo Recipe->search('creme pie')->count()
            """));
    }

    [Fact]
    public void AModelWithoutSearchableFieldsSearchesItsTextFields()
    {
        Assert.Equal(new[] { "1", "0" }, Lines("""
            model Note(hidden: [secret]) extends Searchable {
              body: string
              secret: string
              stars: int
            }
            $db->create_table(Note)
            Note->create(body: 'Buy milk', secret: 'hidden word', stars: 3)
            echo Note->search('milk')->count()
            echo Note->search('hidden')->count()
            """));
    }

    [Fact]
    public void ThePlainIndexIsKeptInTheDatabaseBetweenRuns()
    {
        // A database outside data/, which each run empties.
        Driver(null, "sqlite:kept/app.sqlite");
        Assert.Equal(new[] { "2", "Dune" }, Lines("""
            $books = @search('books', filterable: [genre], sortable: [year])
            echo $books->add([{ id: 1, title: 'Dune', genre: 'sf', year: 1965 }, { id: 'emma-1', title: 'Emma', genre: 'classic', year: 1815 }])
            echo $books->search()->where(genre: 'sf')->first().title
            """));
        // A new run, against the same database file.
        Assert.Equal(new[] { "2", "Emma, Dune", "1", "0" }, Lines("""
            $books = @search('books', filterable: [genre], sortable: [year])
            echo $books->count()
            echo $books->search()->order_by(year)->get()->pluck(title)
            echo $books->remove(1)
            $books->clear()
            echo $books->count()
            """, "again.kscript"));
    }

    [Fact]
    public void TheMemoryDriverIsKeptInStepWithSavesAndDeletes()
    {
        Driver("{ \"driver\": \"memory\" }");
        Assert.Equal(new[]
        {
            "memory 3",
            "Dune",
            "0 1",
            "2",
            "3",
            "0",
            "3",
            "2",
        }, Lines(Books + """
            echo "{ @search(Book).driver } { @search(Book)->count() }"
            echo Book->search('herbert')->first().title
            $dune.title = 'Arrakis'
            $dune->save()
            echo "{ Book->search('dune')->count() } { Book->search('arrakis')->count() }"
            $dune->delete()
            echo Book->search()->count()
            $dune->restore()
            echo Book->search()->count()
            @search(Book)->clear()
            echo Book->search()->count()
            echo @search(Book)->import()
            echo @search(Book)->remove([$dune, $emma.id])
            """));
    }

    [Fact]
    public void TheMemoryDriversPlainIndexHoldsDocumentsWithListsAndDates()
    {
        Driver("{ \"driver\": \"memory\" }");
        Assert.Equal(new[] { "Dune", "Dune", "Dune", "1" }, Lines("""
            $shelf = @search('shelf', key: 'isbn', searchable: [title, tags], filterable: [tags, added], sortable: [added])
            $shelf->add({ isbn: 'b1', title: 'Dune', tags: ['desert', 'spice'], added: '2026-01-02'->to_date() })
            $shelf->add({ isbn: 'b2', title: 'Emma', tags: ['village'], added: '2025-01-02'->to_date() })
            echo $shelf->search('spice')->first().title
            echo $shelf->search()->where(tags: 'desert')->first().title
            echo $shelf->search()->where(added: '2026-01-02'->to_date())->first().title
            echo $shelf->search()->where(tags: 'village')->count()
            """));
    }

    [Theory]
    [InlineData("model Book(searchable: [title]) {\n  title: string\n}", "searchable: is for models that extend Searchable from KScript.Search")]
    [InlineData("model Book(sortable: [nope]) extends Searchable {\n  title: string\n}", "Book has no field 'nope'")]
    [InlineData("model Book {\n  title: string\n}\necho Book->search('x')", "Book isn't searchable: it needs to extend Searchable")]
    [InlineData("model Book(filterable: [genre]) extends Searchable {\n  title: string\n  genre: string\n}\n$db->create_table(Book)\necho Book->search()->where(title: 'x')", "->where() can't use title: the books index doesn't list it as filterable. It can filter on genre. Add it to model Book(filterable: [...]).")]
    [InlineData("model Book extends Searchable {\n  title: string\n}\n$db->create_table(Book)\necho Book->search()->order_by(title)", "->order_by() can't use title: the books index doesn't list it as sortable. Add it to model Book(sortable: [...]).")]
    [InlineData("model Book(sortable: [year]) extends Searchable {\n  year: int\n}\n$db->create_table(Book)\necho Book->search()->order_by(year: sideways)", "->order_by() sorts asc or desc, not 'sideways'")]
    [InlineData("model Book(sortable: [year]) extends Searchable {\n  year: int\n}\n$db->create_table(Book)\necho Book->search()->order_by()", "->order_by() needs a field")]
    [InlineData("model Book(filterable: [year]) extends Searchable {\n  year: int\n}\n$db->create_table(Book)\necho Book->search()->where()", "->where() needs a field and a value")]
    [InlineData("model Book(filterable: [year]) extends Searchable {\n  year: int\n}\n$db->create_table(Book)\necho Book->search()->where(year: [[1]])", "->where() compares year with plain values")]
    [InlineData("model Book extends Searchable {\n  year: int\n}\n$db->create_table(Book)\necho Book->search()->limit(1001)", "->limit() is at most 1000")]
    [InlineData("model Book extends Searchable {\n  year: int\n}\n$db->create_table(Book)\necho Book->search()->limit(1.5)", "->limit() is a whole number of 0 or more")]
    [InlineData("model Book extends Searchable {\n  year: int\n}\n@search(Book, key: 'x')", "A model's index takes its key and fields from the model")]
    [InlineData("model Book extends Searchable {\n  year: int\n}\n@search(Book)->add({ id: 1 })", "The books index holds Book records")]
    [InlineData("@search('a b')", "'a b' can't name a search index")]
    [InlineData("@search('books', key: 'a b')", "key: names the field that names each document")]
    [InlineData("@search(5)", "@search() takes an index's name")]
    [InlineData("@search('books', filterable: 'genre')", "filterable")]
    [InlineData("@search('books', filterable: [1])", "filterable: lists field names, such as [title, author], not")]
    [InlineData("@search('books')->add([1])", "->add() takes maps of fields")]
    [InlineData("@search('books')->add({ title: 'Dune' })", "Each document needs a key in id")]
    [InlineData("@search('books')->add({ id: 1.5 })", "Each document needs a key in id")]
    [InlineData("@search('books')->remove({ id: 1 })", "->remove() takes keys")]
    [InlineData("@search('books')->import()", "->import() fills a model's index from its table")]
    [InlineData("type Point {\n  x: int\n}\n@search(Point)", "@search() takes a model, such as @search(Book), and Point isn't one")]
    public void MistakesAreSaidInPlainWords(string code, string message) =>
        Assert.Contains(message, Fails(code).Message);

    [Theory]
    [InlineData("\"fast\"", "search in the config is a map of settings")]
    [InlineData("{ \"engine\": \"x\" }", "search.engine isn't a search setting")]
    [InlineData("{ \"driver\": \"elastic\" }", "search.driver is database, memory or meilisearch, not 'elastic'")]
    [InlineData("{ \"driver\": 5 }", "search.driver is text")]
    [InlineData("{ \"url\": \"ftp://x\" }", "search.url is Meilisearch's address")]
    [InlineData("{ \"wait\": \"yes\" }", "search.wait is true or false")]
    [InlineData("{ \"prefix\": \"a b\" }", "search.prefix may hold letters, digits, - and _")]
    public void BadSettingsAreSaidInPlainWords(string search, string message)
    {
        Driver(search);
        KScriptException error = Fails("echo @search('books')->count()");
        Assert.Equal("Config", error.Type);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void TheMeilisearchDriverSendsSettingsDocumentsAndSearches()
    {
        using var meili = new FakeMeilisearch();
        Driver("{ \"url\": \"http://meili.test:7700/\", \"key\": \"secret\", \"prefix\": \"shop_\" }");
        Assert.Equal(new[] { "meilisearch", "Dune", "3", "2" }, Lines(Books + """
            echo @search(Book).driver
            echo Book->search('dune')->where(genre: ['sf', null], year: 1965)->where_not(genre: 'x')->order_by(year: desc)->limit(5)->first().title
            echo Book->search()->count()
            $emma->delete()
            echo @search(Book)->count()
            """));
        Assert.All(meili.Requests, r => Assert.Equal("Bearer secret", r.Authorization));
        Assert.Contains(meili.Requests, r => r.Method == "POST" && r.Path == "/indexes" && r.Body.Contains("\"uid\":\"shop_books\""));
        Assert.Contains(meili.Requests, r => r.Method == "PATCH" && r.Path == "/indexes/shop_books/settings"
            && r.Body.Contains("\"searchableAttributes\":[\"title\",\"author\"]") && r.Body.Contains("\"filterableAttributes\":[\"genre\",\"year\"]") && r.Body.Contains("\"sortableAttributes\":[\"year\"]"));
        Assert.Contains(meili.Requests, r => r.Path == "/indexes/shop_books/documents?primaryKey=id" && r.Body.Contains("\"title\":\"Hyperion\""));
        Assert.Contains(meili.Requests, r => r.Path == "/indexes/shop_books/documents/delete-batch" && r.Body == "[2]");
        FakeMeilisearch.Request search = meili.Requests.First(r => r.Path == "/indexes/shop_books/search");
        Assert.Contains("\"q\":\"dune\"", search.Body);
        Assert.Contains("\"filter\":[\"(genre = \\\"sf\\\" OR genre IS NULL)\",\"(year = 1965)\",\"NOT (genre = \\\"x\\\")\"]", search.Body);
        Assert.Contains("\"sort\":[\"year:desc\"]", search.Body);
        Assert.Contains("\"limit\":1", search.Body);
        // The settings went once: later writes and searches find them sent.
        Assert.Single(meili.Requests, r => r.Method == "PATCH");
        Assert.Contains(meili.Requests, r => r.Path.StartsWith("/tasks/", StringComparison.Ordinal));
    }

    [Fact]
    public void TheMeilisearchDriverClearsImportsAndWorksWithoutWaiting()
    {
        using var meili = new FakeMeilisearch();
        Driver("{ \"driver\": \"meilisearch\", \"url\": \"http://meili.test:7700\", \"wait\": false }");
        Assert.Equal(new[] { "3", "3", "true" }, Lines(Books + """
            @search(Book)->clear()
            echo @search(Book)->import()
            echo @search(Book)->count()
            $plain = @search('notes')
            echo $plain->search('x')->get()->count() == 0
            """));
        Assert.Contains(meili.Requests, r => r.Method == "DELETE" && r.Path == "/indexes/books/documents");
        Assert.DoesNotContain(meili.Requests, r => r.Path.StartsWith("/tasks/", StringComparison.Ordinal));
        Assert.Contains(meili.Requests, r => r.Method == "PATCH" && r.Path == "/indexes/notes/settings" && r.Body.Contains("\"searchableAttributes\":[\"*\"]"));
        Assert.All(meili.Requests, r => Assert.Null(r.Authorization));
    }

    [Fact]
    public void MeilisearchsOwnErrorsAreSaid()
    {
        using var meili = new FakeMeilisearch();
        Driver("{ \"url\": \"http://meili.test:7700\" }");

        meili.Refuse = true;
        KScriptException refused = Fails("echo @search('books')->count()");
        Assert.Equal("Config", refused.Type);
        Assert.Contains("Meilisearch at http://meili.test:7700 refused the key: The provided API key is invalid.", refused.Message);
        meili.Refuse = false;

        meili.FailTasks = "Index `books` has a primary key already.";
        Assert.Contains("Meilisearch: Index `books` has a primary key already.", Fails("@search('books')->add({ id: 1 })").Message);
        meili.FailTasks = null;

        meili.BadSearch = "Attribute `x` is not filterable.";
        Assert.Contains("Meilisearch: Attribute `x` is not filterable.", Fails("echo @search('books')->search('a')->count()").Message);
        meili.BadSearch = null;

        meili.Unreachable = true;
        KScriptException down = Fails("echo @search('other')->count()");
        Assert.Equal("Network", down.Type);
        Assert.Contains("Can't reach Meilisearch at http://meili.test:7700", down.Message);
        Assert.Contains("->provide([Meilisearch])", down.Message);
    }

    [Fact]
    public void AnIndexMeilisearchHasNotMadeYetIsEmpty()
    {
        using var meili = new FakeMeilisearch { Missing = true };
        Driver("{ \"url\": \"http://meili.test:7700\" }");
        Assert.Equal(new[] { "0", "0" }, Lines("""
            echo @search('books')->count()
            echo @search('books')->search('x')->count()
            @search('books')->remove(1)
            @search('books')->clear()
            """));
    }

    [Fact]
    public void ATaskThatTakesTooLongIsATimeout()
    {
        using var meili = new FakeMeilisearch { Stuck = true };
        MeilisearchEngine.WaitLimit = TimeSpan.FromMilliseconds(50);
        try
        {
            Driver("{ \"url\": \"http://meili.test:7700\" }");
            KScriptException error = Fails("@search('books')->add({ id: 1 })");
            Assert.Equal("Timeout", error.Type);
            Assert.Contains("Meilisearch hadn't finished task", error.Message);
        }
        finally
        {
            MeilisearchEngine.WaitLimit = TimeSpan.FromSeconds(60);
        }
    }

    [Fact]
    public void FiltersAreWrittenAsMeilisearchReadsThem()
    {
        var request = new SearchRequest
        {
            Filters =
            {
                ("title", new List<object> { "say \"hi\" \\ there" }, false),
                ("stars", new List<object> { 4.5, true }, false),
                ("tags", new List<object>(), true),
            },
        };
        Assert.Equal(new object[] { "(title = \"say \\\"hi\\\" \\\\ there\")", "(stars = 4.5 OR stars = true)", "NOT (tags IN [])" }, MeilisearchEngine.Filter(request));
    }

    [Fact]
    public void TheSearchCommandImportsClearsAndShowsTheModels()
    {
        Driver("{ \"driver\": \"memory\" }");
        FileOf("models/book.kscript", "import KScript.Data\nimport KScript.Search\n\nmodel Book extends Searchable {\n  title: string\n}\n");
        FileOf("models/plain.kscript", "import KScript.Data\n\nmodel Plain {\n  title: string\n}\n");
        Run("import \"models/book.kscript\"\n$db->create_table(Book)\nBook->create(title: 'Dune')\nBook->create(title: 'Emma')");
        (int code, string output) Search(params string[] args)
        {
            var output = new StringWriter { NewLine = "\n" };
            int code = SearchCommand.Run(args, output, output, Project);
            return (code, output.ToString());
        }
        Assert.Contains("Book: 2 records in the books index (memory).", Search("import").output);
        Assert.Contains("2 documents", Search("status", "Book").output);
        Assert.Contains("Book: the books index is empty.", Search("clear").output);
        Assert.Contains("0 documents", Search("status").output);
        Assert.Equal(2, Search("import", "Bok").code);
        Assert.Contains("Bok isn't a searchable model of this project. Did you mean Book?", Search("import", "Bok").output);
        Assert.Contains("kscript search has no 'imprt' command. Did you mean search import?", Search("imprt").output);
        Assert.Equal(2, Search().code);
        Assert.Equal(0, Search("--help").code);

        Driver(null);
        Assert.Contains("the database driver searches the books table itself", Search("clear").output);
        File.Delete(Path.Combine(Project, "models", "book.kscript"));
        Assert.Contains("There are no searchable models.", Search("status").output);
        FileOf("models/broken.kscript", "import KScript.Data\nmodel Broken(searchable: [title]) {\n  title: string\n}\n");
        (int code, string output) broken = Search("status");
        Assert.Equal(1, broken.code);
        Assert.Contains("searchable: is for models that extend Searchable", broken.output);
    }
}

/// <summary>
/// Answers the Meilisearch API in memory: indexes, settings, documents, tasks and search. Search gives the index's
/// documents as they were added (it doesn't rank or filter: the tests check the request instead). It keeps every
/// request it was sent, and can refuse the key, fail its tasks, reject a search, or not be there at all.
/// </summary>
internal sealed class FakeMeilisearch : HttpMessageHandler, IDisposable
{
    public sealed record Request(string Method, string Path, string Body, string Authorization);

    public List<Request> Requests { get; } = new();

    private readonly Dictionary<string, List<ScriptMap>> indexes = new(StringComparer.Ordinal);
    private int tasks;

    public bool Refuse { get; set; }
    public bool Unreachable { get; set; }
    public bool Missing { get; set; }
    public bool Stuck { get; set; }
    public string FailTasks { get; set; }
    public string BadSearch { get; set; }

    public FakeMeilisearch()
    {
        MeilisearchEngine.Reset();
        MeilisearchEngine.Handler = this;
    }

    public new void Dispose()
    {
        MeilisearchEngine.Handler = null;
        MeilisearchEngine.Reset();
        base.Dispose();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(body == null ? string.Empty : Values.ToJson(body), Encoding.UTF8, "application/json") };

    private static ScriptMap Map(params (string Key, object Value)[] pairs)
    {
        var map = new ScriptMap(StringComparer.Ordinal);
        foreach (var (key, value) in pairs) map[key] = value;
        return map;
    }

    private HttpResponseMessage Task() => Json(HttpStatusCode.Accepted, Map(("taskUid", (double)++tasks), ("status", "enqueued")));

    private HttpResponseMessage NotFound(string uid) =>
        Json(HttpStatusCode.NotFound, Map(("message", $"Index `{uid}` not found."), ("code", "index_not_found")));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        System.Threading.Tasks.Task.FromResult(Send(request, cancellationToken));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable) throw new HttpRequestException("Connection refused");
        string body = request.Content?.ReadAsStringAsync(cancellationToken).Result ?? string.Empty;
        string path = request.RequestUri.PathAndQuery;
        lock (Requests) Requests.Add(new Request(request.Method.Method, path, body, request.Headers.Authorization?.ToString()));
        if (Refuse) return Json(HttpStatusCode.Unauthorized, Map(("message", "The provided API key is invalid."), ("code", "invalid_api_key")));
        string[] parts = request.RequestUri.AbsolutePath.Trim('/').Split('/');
        if (parts[0] == "tasks")
        {
            if (Stuck) return Json(HttpStatusCode.OK, Map(("status", "processing")));
            if (FailTasks != null) return Json(HttpStatusCode.OK, Map(("status", "failed"), ("error", Map(("message", FailTasks), ("code", "index_primary_key_already_exists")))));
            return Json(HttpStatusCode.OK, Map(("status", "succeeded")));
        }
        if (parts.Length == 1 && request.Method == HttpMethod.Post)
        {
            if (Missing) return Task();
            var created = (ScriptMap)Values.ParseJson(body);
            string uid = (string)created["uid"];
            if (indexes.ContainsKey(uid)) return Json(HttpStatusCode.Accepted, Map(("taskUid", (double)++tasks)));
            indexes[uid] = new List<ScriptMap>();
            return Task();
        }
        string index = parts[1];
        if (!indexes.TryGetValue(index, out List<ScriptMap> documents) && !(parts.Length > 2 && parts[2] == "settings"))
            return parts.Length > 2 && parts[2] == "search" || parts[^1] == "stats" ? NotFound(index) : Task();
        switch (parts.Length > 2 ? parts[2] : string.Empty)
        {
            case "settings":
                return Task();
            case "documents" when parts.Length == 3 && request.Method == HttpMethod.Post:
                foreach (ScriptMap document in ((List<object>)Values.ParseJson(body)).Cast<ScriptMap>())
                {
                    documents.RemoveAll(d => Values.StrictEquals(d["id"], document["id"]));
                    documents.Add(document);
                }
                return Task();
            case "documents" when parts.Length == 3 && request.Method == HttpMethod.Delete:
                documents.Clear();
                return Task();
            case "documents":
                var keys = (List<object>)Values.ParseJson(body);
                documents.RemoveAll(d => keys.Any(k => Values.StrictEquals(d["id"], k)));
                return Task();
            case "search":
                if (BadSearch != null) return Json(HttpStatusCode.BadRequest, Map(("message", BadSearch), ("code", "invalid_search_filter")));
                var asked = (ScriptMap)Values.ParseJson(body);
                int limit = (int)(double)asked["limit"], offset = (int)(double)asked["offset"];
                return Json(HttpStatusCode.OK, Map(("hits", documents.Skip(offset).Take(limit).Cast<object>().ToList()), ("estimatedTotalHits", (double)documents.Count)));
            default:
                return Json(HttpStatusCode.OK, Map(("numberOfDocuments", (double)documents.Count)));
        }
    }
}

/// <summary>
/// The Meilisearch driver against a real Meilisearch (KSCRIPT_TEST_MEILISEARCH_URL, with its master key in
/// KSCRIPT_TEST_MEILISEARCH_KEY): CI's "Search (meilisearch)" job starts one. Without it these pass at once.
/// </summary>
public sealed class SearchServerTests : DataFixture
{
    private static readonly string Url = Environment.GetEnvironmentVariable("KSCRIPT_TEST_MEILISEARCH_URL") is string url && url.Length > 0 ? url : null;

    private readonly string prefix = "t" + Guid.NewGuid().ToString("N").Substring(0, 8) + "_";

    private new string[] Lines(string code)
    {
        string key = Environment.GetEnvironmentVariable("KSCRIPT_TEST_MEILISEARCH_KEY");
        FileOf("kscript.json", "{ \"name\": \"search-server\", \"config\": { \"search\": { \"url\": \"" + Url + "\", \"prefix\": \"" + prefix + "\""
            + (key != null ? ", \"key\": \"" + key + "\"" : string.Empty) + " } } }");
        return Run("import KScript.Search\n" + code).TrimEnd('\n').Split('\n');
    }

    [Fact]
    public void MeilisearchRanksFiltersSortsAndForgivesTypos()
    {
        if (Url == null) return;
        Assert.Equal(new[] { "Dune", "Dune", "Hyperion, Dune", "Emma", "2", "Dune, Hyperion", "1", "0" }, Lines("""
            model Book(searchable: [title, author], filterable: [genre, year], sortable: [year]) extends [Searchable, SoftDeletes] {
              title: string
              author: string
              genre: string
              year: int
            }
            $db->create_table(Book)
            $dune = Book->create(title: 'Dune', author: 'Frank Herbert', genre: 'sf', year: 1965)
            Book->create(title: 'Emma', author: 'Jane Austen', genre: 'classic', year: 1815)
            $hyperion = Book->create(title: 'Hyperion', author: 'Dan Simmons', genre: 'sf', year: 1989)
            echo Book->search('herbart')->get()->pluck(title)
            echo Book->search('frank')->first().title
            echo Book->search()->where(genre: 'sf')->order_by(year: desc)->get()->pluck(title)
            echo Book->search()->where_not(genre: 'sf')->get()->pluck(title)
            echo Book->search()->where(year: [1965, 1989])->count()
            echo Book->search()->where(genre: 'sf')->order_by(year)->get()->pluck(title)
            $hyperion->delete()
            echo Book->search('hyperion')->count() + 1
            @search(Book)->clear()
            echo @search(Book)->count()
            """));
    }
}
