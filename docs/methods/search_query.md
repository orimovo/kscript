# Searches

A search is what a searchable model's `->search()` gives, or an index's: `Book->search('dune')`. Like a [query](query.md), it is built up a step at a time. `->where()`, `->where_not()`, `->order_by()`, `->limit()` and `->offset()` each give a new search, so one can be kept in `$search` and narrowed several ways, and `->get()`, `->first()`, `->count()` and `->paginate()` run it. A model's search gives its records, read fresh from its table; an index's gives its documents. [Search](../search.md) covers searchable models, indexes and drivers.

The examples use a small bookshop. `shelf.kscript` holds a searchable `Book` model and a function that opens the shop: it makes the table and fills it with five books. The title and author are searched, the genre can be filtered on and the year sorted by:

````kscript file=shelf.kscript
import KScript.Data
import KScript.Search

model Book(searchable: [title, author], filterable: [genre, year], sortable: [year]) extends Searchable {
  title: string
  author: string
  genre: string
  year: int
}

/// Makes the shop's table and fills it with five books.
fn open_shelf() {
  $db->create_table(Book)
  Book->create(title: 'The Dispossessed', author: 'Ursula K. Le Guin', genre: 'fiction', year: 1974)
  Book->create(title: 'The Left Hand of Darkness', author: 'Ursula K. Le Guin', genre: 'fiction', year: 1969)
  Book->create(title: 'Cosmos', author: 'Carl Sagan', genre: 'science', year: 1980)
  Book->create(title: 'Contact', author: 'Carl Sagan', genre: 'fiction', year: 1985)
  Book->create(title: 'Pale Blue Dot', author: 'Carl Sagan', genre: 'science', year: 1994)
}
````

| id | title | author | genre | year |
| --- | --- | --- | --- | --- |
| 1 | The Dispossessed | Ursula K. Le Guin | fiction | 1974 |
| 2 | The Left Hand of Darkness | Ursula K. Le Guin | fiction | 1969 |
| 3 | Cosmos | Carl Sagan | science | 1980 |
| 4 | Contact | Carl Sagan | fiction | 1985 |
| 5 | Pale Blue Dot | Carl Sagan | science | 1994 |

## ->count()

`$search->count()` says how many records match the search in all, without reading them. Use it for "12 results" above a list, or to check that anything matches before showing a page. Filters count, `->limit()` doesn't:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('sagan')->count()                           // 3 because Carl Sagan wrote three of the books
echo Book->search('sagan')->where(genre: 'science')->count()  // 2 because two of them are science
echo Book->search('tolkien')->count()                         // 0 because no book matches
```

## ->first()

`$search->first()` runs the search for its best hit alone, or `null` when nothing matches. It suits a search that should find one thing, such as jumping straight to a book when its title is typed:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('cosmos')->first().author        // 'Carl Sagan' because Cosmos is the only match
echo Book->search('blue dot')->first().year        // 1994 because both words are in Pale Blue Dot's title
echo Book->search('tolkien')->first()              // null because nothing matches
```

## ->get()

`$search->get()` runs the search and gives the hits as a list, best match first: a model's records, or an index's documents. Every word has to be in a hit, and the last one only has to start a word, so it finds as someone types:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('le guin')->get()->map(.title)    // ['The Dispossessed', 'The Left Hand of Darkness'] because both are by Le Guin
echo Book->search('con')->get()->map(.title)        // ['Contact'] because the last word only has to start a word
echo Book->search('carl cos')->get()->map(.title)   // ['Cosmos'] because a hit needs every word
```

## ->limit()

`$search->limit(count)` gives at most this many hits. A search gives 20 unless you say, and never more than 1,000. Use a small limit for suggestions under a search box:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('sagan')->order_by(year)->limit(2)->get()->map(.title)   // ['Cosmos', 'Contact'] because only the first two are kept
echo Book->search()->limit(0)->get()                                        // [] because a limit of 0 reads nothing
```

## ->offset()

`$search->offset(count)` skips this many hits first. With `->limit()` it gives the next page of a list; [`->paginate()`](#-paginate) does both and counts the pages too:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('sagan')->order_by(year)->offset(1)->get()->map(.title)   // ['Contact', 'Pale Blue Dot'] because the first hit, Cosmos, is skipped
```

## ->order_by()

`$search->order_by(fields)` sorts the hits by fields the model lists as `sortable`, smallest first unless a field says `desc`. The words still lead: of two hits, the better match comes first, and the order decides between hits that match as well as each other. With no words searched for, it orders every hit:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search()->order_by(year)->first().title                      // 'The Left Hand of Darkness' because 1969 is the earliest year
echo Book->search('sagan')->order_by(year: desc)->get()->map(.title)    // ['Pale Blue Dot', 'Contact', 'Cosmos'] because the newest comes first
```

## ->paginate()

`$search->paginate(per_page?, page?)` runs the search for one page of hits and gives `{ items, page, per_page, total, last_page, from, to, has_more }`, 15 hits a page unless you say. `page` can be a number or text, such as a request's `$query.page`, so a results page needs one line:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
$page = Book->search('sagan')->order_by(year)->paginate(per_page: 2, page: 2)
echo $page.items->map(.title)     // ['Pale Blue Dot'] because page 2 holds the third hit
echo $page.total                  // 3 because three books match in all
echo $page.has_more               // false because page 2 is the last
```

## ->where()

`$search->where(fields)` keeps the hits whose fields have these values. A list means any of them, and every field given must hold. A field has to be one the model lists as `filterable`:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('sagan')->where(genre: 'fiction')->get()->map(.title)    // ['Contact'] because Contact is Sagan's one novel
echo Book->search()->where(year: [1969, 1974])->count()                    // 2 because a list keeps either year
```

## ->where_not()

`$search->where_not(fields)` leaves out the hits whose fields have these values: the opposite of [`->where()`](#-where). Use it to hide a category, such as everything already in someone's basket:

```kscript
import KScript.Search
import "shelf.kscript"

@open_shelf()
echo Book->search('sagan')->where_not(genre: 'science')->get()->map(.title)   // ['Contact'] because the science books are left out
echo Book->search()->where_not(genre: ['fiction', 'science'])->count()        // 0 because every book is one or the other
```
