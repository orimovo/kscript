# Search indexes

A search index holds the documents a search looks through. `@search('help')` is an index of documents you add yourself: maps of fields, each with a key that names it (`id`, unless `key:` says another field). `@search(Book)` is a searchable model's own index, which saving and deleting its records keeps in step. Both have the methods here, and both are searched with [`->search()`](#-search), which gives a [search](search_query.md). Where the documents live comes from `search.driver` in the config. [Search](../search.md) covers it all.

The examples keep the help pages of an app. `help.kscript` holds a function that opens the index, empty, with the section field to filter on:

````kscript file=help.kscript
import KScript.Search

/// The help index, emptied, with three pages in it.
fn open_help() {
  $help = @search('help', filterable: [section])
  $help->clear()
  $help->add([
    { id: 'reset', title: 'Resetting your password', section: 'account' },
    { id: 'delete', title: 'Deleting your account', section: 'account' },
    { id: 'export', title: 'Exporting your data', section: 'data' },
  ])
  return $help
}
````

## ->add()

`$index->add(documents)` adds a document, or a list of them, and gives how many it was given. A document with a key that is already there replaces it, so the same call adds new pages and updates changed ones. A model's index takes its records instead:

```kscript
import KScript.Search
import "help.kscript"

$help = @open_help()
echo $help->add({ id: 'invite', title: 'Inviting your team', section: 'account' })   // 1 because one document was given
echo $help->add({ id: 'reset', title: 'Changing your password', section: 'account' }) // 1 because the reset page is replaced
echo $help->count()                                                                    // 4 because replacing reset added nothing
```

## ->clear()

`$index->clear()` takes every document out of the index. Use it before filling an index from scratch, or in a test that needs it empty. A model's index fills again with [`->import()`](#-import):

```kscript
import KScript.Search
import "help.kscript"

$help = @open_help()
$help->clear()
echo $help->count()                  // 0 because clearing took all three pages out
echo $help->search('password')->get() // [] because there is nothing left to find
```

## ->count()

`$index->count()` says how many documents the index holds, without reading them. With the database driver, a model's index is its table, so it counts the records:

```kscript
import KScript.Search
import "help.kscript"

$help = @open_help()
echo $help->count()                  // 3 because the help index holds three pages
```

## ->import()

`$index->import()` fills a model's index from its table again and gives how many records it now holds. Saving a record keeps the index in step, but changes that don't save records one by one, such as `->insert()`, don't reach it. `kscript search import` does the same from the command line:

```kscript
import KScript.Data
import KScript.Search

model Book(searchable: [title]) extends Searchable {
  title: string
}

$db->create_table(Book)
Book->insert([{ title: 'Cosmos' }, { title: 'Contact' }])
echo @search(Book)->import()         // 2 because the table holds two books
echo Book->search('cosmos')->count() // 1 because the imported books can be found
```

## ->remove()

`$index->remove(keys)` takes documents out by key: one key, or a list of them. It gives how many keys it was given. A model's index also takes its records, though deleting a record takes it out on its own:

```kscript
import KScript.Search
import "help.kscript"

$help = @open_help()
echo $help->remove('delete')         // 1 because one key was given
echo $help->search('deleting')->get()           // [] because the page that said deleting is gone
echo $help->count()                  // 2 because two pages are left
```

## ->search()

`$index->search(text?)` starts a [search](search_query.md) for the words in text: narrow it with `->where()`, sort it with `->order_by()`, and run it with `->get()`. With no text it finds every document. An index's search gives its documents:

```kscript
import KScript.Search
import "help.kscript"

$help = @open_help()
echo $help->search('password')->first().title                  // 'Resetting your password' because only that title says password
echo $help->search()->where(section: 'account')->count()       // 2 because two pages are in the account section
echo $help->search('export')->get()->map(.id)                  // ['export'] because a plain index searches every field
```
