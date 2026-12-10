# Search: KScript.Search

## Introduction

A search box is one of the first things people reach for: "find me the book with dune in it". A database's `->where()` can find a field that equals a value, but it can't find records by the words in them, forgive a typo, or put the best match first. KScript.Search does that.

You mark a [model](data.md) as `Searchable`, say which of its fields are searched, and `Book->search('dune')` finds its records. Saving a record keeps the search index in step with it, and deleting one takes it out, so there is nothing else to remember:

```kscript
import KScript.Data
import KScript.Search

model Book(searchable: [title, author]) extends Searchable {
  title: string
  author: string
}

$db->create_table(Book)
Book->create(title: 'Dune', author: 'Frank Herbert')
Book->create(title: 'Emma', author: 'Jane Austen')

echo Book->search('herbert')->first().title
```

That prints `Dune`. Where the index lives is up to a **driver**. With nothing set up, the `database` driver searches the model's own table, so the example above works with no search server at all. In production you would point KScript at [Meilisearch](https://www.meilisearch.com), a search server that ranks hits by relevance, forgives typos and stays fast with millions of records. The code doesn't change: only a setting does.

## Searchable models

### Making a model searchable

A model is searchable when it extends the `Searchable` mixin, which comes with KScript.Search. Three options say how its fields are used:

```kscript
import KScript.Data
import KScript.Search

model Book(
  searchable: [title, author],
  filterable: [genre, year],
  sortable: [year],
) extends [Searchable, Timestamps] {
  title: string
  author: string
  genre: string
  year: int
}
```

- `searchable` lists the fields whose words are matched, most important first: a match in the title counts for more than one in the author's name. Without it, every text field is searched, except [hidden](data.md#protecting-fields) ones.
- `filterable` lists the fields a search's `->where()` may name.
- `sortable` lists the fields a search's `->order_by()` may name.

A field a search filters or sorts on has to be listed. Meilisearch only filters on fields it has been told about, so KScript holds every driver to the same rule: a search that works on your machine works in production too. Naming a field that isn't listed says which ones are:

```kscript
import KScript.Data
import KScript.Search

model Book(filterable: [genre]) extends Searchable {
  title: string
  genre: string
}

echo Book->search('dune')->where(title: 'Dune')->get()
```

```text
->where() can't use title: the books index doesn't list it as filterable. It can filter on genre. Add it to model Book(filterable: [...]).
```

The options also work on your own [mixins](data.md#extending-models), so several models can share them.

### Keeping the index in step

Each model has an index of its own, named after its table (`books`). When a record is saved, KScript adds it to the index, or updates it there; when it is deleted, KScript takes it out. A model that also extends `SoftDeletes` leaves its deleted records out of the index, and `->restore()` puts one back.

The index keeps the record's key and the fields named in the three options, and nothing else, so a password or a private note never leaves the database.

A few changes don't go through a record's `->save()`, and so don't reach the index: `->insert()`, a query's `->update()` and `->delete()`, and changes made outside KScript. After those, and after you make an existing model searchable or change its `searchable` fields, fill the index from the table again:

```sh
kscript search import
```

`kscript search import Book` does one model, and `kscript search status` shows each searchable model with its index, its driver and how many documents it holds. From a script, `@search(Book)->import()` does the same.

## Searching

### Finding records

`->search()` on a searchable model starts a search for the words you give it. Like a [query](data.md#queries), it is built up step by step, and `->get()` runs it. Hits come best match first, as the model's own records, read fresh from its table:

```kscript
import KScript.Data
import KScript.Search

model Book(searchable: [title, author]) extends Searchable {
  title: string
  author: string
}

$db->create_table(Book)
Book->create(title: 'The Dispossessed', author: 'Ursula K. Le Guin')
Book->create(title: 'Cosmos', author: 'Carl Sagan')

for book in Book->search('le guin')->get() {
  echo "{ $book.title } by { $book.author }"
}
```

Every word you search for has to be in the record. Case and accents don't matter, and the last word only has to start a word, so a search box finds `Cosmos` while someone is still typing `cos`. Meilisearch goes further: it forgives a typo in a longer word (`cosmus`, `herbart`) and weighs how close the words are to each other.

`->first()` gives the best hit or `null`, and `->count()` says how many records match without reading them. `->search()` with no words finds every record, which is useful with filters:

```kscript
import KScript.Data
import KScript.Search

model Book(filterable: [genre]) extends Searchable {
  title: string
  genre: string
}

$db->create_table(Book)
Book->create(title: 'Cosmos', genre: 'science')
Book->create(title: 'Contact', genre: 'fiction')

echo Book->search('cos')->first()?.title
echo Book->search()->where(genre: 'science')->count()
```

### Filtering

`->where()` keeps the hits whose fields have the values you give, and `->where_not()` leaves them out. A list means any of its values. Several fields, or several calls, must all hold:

```kscript
import KScript.Data
import KScript.Search

model Book(filterable: [genre, year]) extends Searchable {
  title: string
  genre: string
  year: int
}

$db->create_table(Book)
Book->create(title: 'Dune', genre: 'fiction', year: 1965)
Book->create(title: 'Cosmos', genre: 'science', year: 1980)
Book->create(title: 'Contact', genre: 'fiction', year: 1985)

$recent = Book->search()->where(genre: 'fiction', year: [1980, 1985])->get()
echo $recent->pluck(title)
echo Book->search()->where_not(genre: 'fiction')->count()
```

A relation's field filters by the record it holds, as a query does: `->where(author: $herbert)`. Dates are compared as moments in time.

### Ordering

`->order_by()` sorts the hits by one or more sortable fields, `asc` (the default) or `desc`. The words still come first: of two hits, the better match leads, and the order decides between hits that match as well as each other. With no words, it is the order of every hit:

```kscript
import KScript.Data
import KScript.Search

model Book(sortable: [year]) extends Searchable {
  title: string
  year: int
}

$db->create_table(Book)
Book->create(title: 'Contact', year: 1985)
Book->create(title: 'Cosmos', year: 1980)

echo Book->search()->order_by(year: desc)->get()->pluck(title)
```

### Paging

A search gives 20 hits unless you say otherwise. `->limit()` and `->offset()` choose which, and `->paginate()` gives one page of hits with what a page of results needs, as a query's [`->paginate()`](data.md#ordering-limiting-and-paging) does: `items`, `page`, `per_page`, `total`, `last_page`, `from`, `to` and `has_more`. `page` may be text, such as a request's `$query.page`:

```kscript
import KScript.Data
import KScript.Search

model Book extends Searchable {
  title: string
}

$db->create_table(Book)
Book->insert([{ title: 'Cosmos' }, { title: 'Contact' }, { title: 'Comet' }])
@search(Book)->import()

$page = Book->search('co')->paginate(per_page: 2, page: 2)
echo "Page { $page.page } of { $page.last_page }: { $page.items->pluck(title) }"
```

A search gives at most 1,000 hits in all, as Meilisearch does: a search box that needs more is better narrowed with filters.

## Indexes of your own

Not everything you want to search is a model. `@search('name')` is an index of documents you add yourself: maps of fields, each with a key that names it (`id`, unless `key:` names another field). It takes the same `searchable`, `filterable` and `sortable` lists, and its searches work the same way, giving the documents themselves:

```kscript
import KScript.Search

$help = @search('help', filterable: [section])
$help->add([
  { id: 'reset', title: 'Resetting your password', section: 'account' },
  { id: 'export', title: 'Exporting your data', section: 'data' },
])

echo $help->search('password')->first().title
echo $help->search()->where(section: 'data')->count()
```

`->add()` adds documents, or replaces those with the same key, and gives how many it was given. `->remove()` takes documents out by key, `->clear()` empties the index, and `->count()` says how many it holds. With the database driver, the documents are kept in the `kscript_search` table, so they last between runs.

`@search(Book)` is a model's index, with the same methods: `->add()` and `->remove()` take its records, and `->import()` fills it from the table again.

## Drivers

The driver is set in your config, under `search`: in `kscript.json`'s `config`, in `kscript.<env>.json` for one environment, or by an [environment's provider](environments.md#providers-provide-and-without). There are three.

| Driver | Where the index lives | Suits |
| --- | --- | --- |
| `database` (the default) | A model's own table, searched as it is; a plain index's documents in the `kscript_search` table | Development, tests, and small sites that don't want a search server |
| `meilisearch` | A Meilisearch server | Production: relevance ranking, typos forgiven, millions of records |
| `memory` | kscript's memory, for as long as it runs | Trying things out |

The database driver reads every record that passes the filters to match its words, which is fine for thousands of records and slow for millions. That is when to move to Meilisearch.

### Meilisearch

Set `url` to the server, and `key` to its master key or an API key (or leave `key` out, and set the `MEILISEARCH_KEY` environment variable):

```jsonc
{
  "config": {
    "search": {
      "driver": "meilisearch",           // implied when url is set
      "url": "http://localhost:7700",
      "key": "a-long-master-key",
      "prefix": "shop_"                  // put before every index's name
    }
  }
}
```

`prefix` keeps the indexes of several apps or environments apart when they share one Meilisearch. `key_env` names another environment variable to read the key from. KScript makes each index, and sends it the searchable, filterable and sortable fields, the first time it is used.

Meilisearch makes its changes in the background. By default KScript waits for each change to finish before carrying on, so a search straight after a save finds the record. `"wait": false` stops waiting, which makes saves quicker when many happen at once, at the cost of a moment before they can be found.

### Running Meilisearch with an environment

The `meilisearch` provider runs Meilisearch beside your project and points `search` at it, in Docker or on a server:

```sh
kscript provider add meilisearch
```

```kscript
import KScript.Run

/// Development in Docker, with Meilisearch beside the shop.
environment local(default) {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(mount), as: site, port: 8080, reload)
    ->provide([Meilisearch])
}
```

[Environments](environments.md) covers providers, and the provider's own README lists its settings.

## Testing

[`kscript test`](testing.md) undoes each test's database changes when it ends. The database driver searches the tables themselves, so each test's records are its own, and that is the driver to test with. When the project uses Meilisearch, set the database driver for the environment the tests run in (`test.env` in `kscript.json`), in `kscript.test.json`:

```json
{
  "config": {
    "search": { "driver": "database" }
  }
}
```

## Errors

| Error | When |
| --- | --- |
| `Type` | A model that doesn't extend `Searchable` is searched, or `@search()` is given a model that isn't one. |
| `Argument` | A search filters or sorts on a field that isn't listed as `filterable` or `sortable`, or a document has no key. |
| `Config` | A `search` setting is wrong, or Meilisearch refused the key. |
| `Network` | Meilisearch can't be reached. |
| `Query` | Meilisearch refused a request; the message is its own. |
| `Timeout` | A change took Meilisearch more than a minute to make. |
