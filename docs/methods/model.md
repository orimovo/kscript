# Models

A model is a [type](../types.md) whose records are kept as rows of a database table. It is declared with `model` in place of `type`, and its name starts every query on its table: `Book->where(genre: 'fantasy')->get()`. The methods here are called on the model's name. Most of them start a [query](query.md), so they chain, and the ones that read, count or change rows finish it. Methods on one record, such as `->save()`, are in [Records](record.md). [Databases](../data.md) covers declaring models, relations and migrations.

The examples use a small book shop. `shop.kscript` holds the models and a function that opens the shop: it makes the tables and fills them with five books by two authors. Books extend `SoftDeletes`, so deleting one only hides it:

````kscript file=shop.kscript
import KScript.Data

model Author {
  name: string
  books: Book[]
}

model Book extends SoftDeletes {
  title: string
  genre: string
  pages: int
  price: number
  stock: int = 0
  author: Author
  tags: Tag[]
}

model Tag {
  name: string
  books: Book[]
}

/// Makes the shop's tables and fills them with five books by two authors.
fn open_shop() {
  $db->create_table(Author)
  $db->create_table(Tag)
  $db->create_table(Book)
  $austen = Author->create(name: 'Jane Austen')
  $tolkien = Author->create(name: 'J. R. R. Tolkien')
  Book->create(title: 'Emma', genre: 'novel', pages: 474, price: 8.99, stock: 3, author: $austen)
  Book->create(title: 'Persuasion', genre: 'novel', pages: 249, price: 7.5, stock: 0, author: $austen)
  Book->create(title: 'The Hobbit', genre: 'fantasy', pages: 310, price: 9.99, stock: 12, author: $tolkien)
  Book->create(title: 'The Silmarillion', genre: 'fantasy', pages: 365, price: 12, stock: 2, author: $tolkien)
  Book->create(title: 'Leaf by Niggle', genre: 'story', pages: 32, price: 4.5, stock: 5, author: $tolkien)
}
````

| id | title | genre | pages | price | stock | author |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | Emma | novel | 474 | 8.99 | 3 | Jane Austen |
| 2 | Persuasion | novel | 249 | 7.5 | 0 | Jane Austen |
| 3 | The Hobbit | fantasy | 310 | 9.99 | 12 | J. R. R. Tolkien |
| 4 | The Silmarillion | fantasy | 365 | 12 | 2 | J. R. R. Tolkien |
| 5 | Leaf by Niggle | story | 32 | 4.5 | 5 | J. R. R. Tolkien |

## ->all()

`Book->all()` gives every record of the model, leaving out soft-deleted ones. It is the simplest read, for small tables such as a list of countries; for anything that grows, add conditions or [`->paginate()`](#-paginate) so you never read more than you need:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->all()->map(.title)     // ['Emma', 'Persuasion', 'The Hobbit', 'The Silmarillion', 'Leaf by Niggle'] because all reads every book, in the order they were added
echo Book->all()->count()         // 5 because the shop has five books
```

## ->average()

`Book->average(column)` gives the average of a column over every row, worked out by the database, or `null` when there are no rows. Conditions before it narrow the rows, as in `Book->where(genre: 'fantasy')->average(price)`:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->average(pages)         // 286 because the five books have 1430 pages between them
```

## ->chunk()

`Book->chunk(size, work)` reads the rows a batch at a time and calls `work` with each batch and its number, from 0. Use it to go through more rows than fit in memory at once, such as sending a newsletter to every customer. Return `false` from `work` to stop early:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$batches = []
Book->chunk(2, fn(books, number) {
  $batches = $batches->push($books->map(.id))
  return true
})
echo $batches         // [[1, 2], [3, 4], [5]] because five books in batches of two leave one for the last batch
```

## ->count()

`Book->count()` gives how many rows there are, counted by the database without reading them. Add conditions first to count only some, such as the books that are out of stock:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->count()                                    // 5 because the shop has five books
echo Book->where(stock: 0)->count()                   // 1 because only Persuasion is out of stock
```

## ->create()

`Book->create(values)` checks the values against the model, saves a new record and gives it back with its `id`. Fields with a default, such as `stock`, may be left out. Values that don't fit a field's type stop with a `Shape` error before anything is saved:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$sanditon = Book->create(title: 'Sanditon', genre: 'novel', pages: 160, price: 6, author: Author->first())
echo $sanditon.id         // 6 because it is the sixth book saved
echo $sanditon.stock      // 0 because stock wasn't given, so its default was used
```

## ->cursor_paginate()

`Book->cursor_paginate(per_page?, after?, key?, descending?)` reads one page by a unique key, the id unless `key:` says otherwise, and gives `{ items, has_more, next }`. Pass `next` as `after:` for the page after. Unlike page numbers, it stays quick on huge tables and doesn't skip or repeat rows when rows are added meanwhile, which suits an endless-scrolling feed:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$first = Book->cursor_paginate(per_page: 2)
echo $first.items->map(.title)        // ['Emma', 'Persuasion'] because the first page has ids 1 and 2
echo $first.next                      // 2 because the next page starts after id 2
$second = Book->cursor_paginate(per_page: 2, after: $first.next)
echo $second.items->map(.title)       // ['The Hobbit', 'The Silmarillion'] because it starts after id 2
```

## ->decrement()

`Book->decrement(column, by?)` takes away from a number column on every row, 1 unless `by:` says otherwise, in one statement, and gives how many rows changed. Add conditions first to choose the rows, such as the books of one order:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'fantasy')->decrement(stock)     // 2 because both fantasy books lost a copy
echo Book->where(genre: 'fantasy')->pluck(stock)         // [11, 1] because 12 and 2 went down by one
```

## ->delete()

`Book->delete()` deletes every row that matches and gives how many. For a model that extends `SoftDeletes`, such as Book, they are only marked deleted, and [`->restore()`](#-restore) brings them back. Always add conditions first: on its own it deletes every row:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'story')->delete()        // 1 because Leaf by Niggle is the only story
echo Book->count()                                // 4 because deleted books are left out
```

## ->distinct()

`Book->distinct()` leaves out rows that repeat an earlier one in the columns selected. Use it with [`->select()`](#-select) to list the different values of a column, such as the genres the shop has:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->select(genre)->distinct()->pluck(genre)    // ['novel', 'fantasy', 'story'] because each genre is listed once, in the order first seen
```

## ->exists()

`Book->exists()` is true when any row matches, and stops at the first one it finds, so it is quicker than counting. Use it for questions such as "is there anything to show?":

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'poetry')->exists()           // false because the shop has no poetry
echo Book->where(fn(book) => $book.pages > 400)->exists()     // true because Emma has 474 pages
```

## ->fake()

`Book->fake(values?)` saves a record with made-up values for the fields that need one, plus any values you give. Tests use it to make the records they need without typing every field. Relations get a fake record of their own unless you give one:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$book = Book->fake(genre: 'poetry', stock: 9)
echo $book.genre              // 'poetry' because the values given are used as they are
echo $book.stock              // 9 because stock was given too
echo $book.title->is_empty()  // false because the title was made up
```

## ->fake_many()

`Book->fake_many(count, values?)` saves that many fake records, each with the values you give, and gives them as a list. Use it to fill a table for a test of paging or searching:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$austen = Author->first()
$drafts = Book->fake_many(3, author: $austen, genre: 'draft')
echo $drafts->count()                             // 3 because three were asked for
echo Book->where(genre: 'draft')->count()         // 3 because they were saved
```

## ->find()

`Book->find(id)` gives the record with this key, or `null` when there isn't one. It is the usual way to read one record, such as the one a page's address names:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->find(3).title      // 'The Hobbit' because it was the third book saved
echo Book->find(99)           // null because no book has id 99
```

## ->find_or_fail()

`Book->find_or_fail(id)` gives the record with this key, or stops with a `ModelNotFound` error. In a route, that error is a 404 page, so a controller needs no check of its own:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->find_or_fail(3).title                          // 'The Hobbit' because id 3 is there
echo Book->find_or_fail(99) catch => $err.type            // 'ModelNotFound' because no book has id 99
```

## ->first()

`Book->first()` gives the first row, or `null` when none match. With conditions or an order, it is how you read "the one that ...", such as the cheapest book:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->first().title                              // 'Emma' because without an order, rows come by id
echo Book->order_by(price)->first().title             // 'Leaf by Niggle' because it is the cheapest
echo Book->where(genre: 'poetry')->first()            // null because nothing matches
```

## ->first_or_create()

`Author->first_or_create(match, values?)` gives the first record that matches, or saves a new one made from both maps. Use it for things that should exist once, such as an author added while importing books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Author->first_or_create({ name: 'Jane Austen' }).id      // 1 because Jane Austen was already there
echo Author->first_or_create({ name: 'Mary Shelley' }).id     // 3 because she wasn't, so she was saved
echo Author->count()                                          // 3 because only one was added
```

## ->first_or_fail()

`Book->first_or_fail()` gives the first row, or stops with a `ModelNotFound` error when none match. In a route that error is a 404, which suits pages found by something other than the id, such as a slug:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(title: 'Emma')->first_or_fail().pages            // 474 because Emma is there
echo Book->where(genre: 'poetry')->first_or_fail() catch => $err.type     // 'ModelNotFound' because nothing matches
```

## ->first_or_new()

`Author->first_or_new(match, values?)` gives the first record that matches, or a new one made from both maps that isn't saved yet. Use it when you want to change a new record before saving it, then call `->save()`:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$radcliffe = Author->first_or_new({ name: 'Ann Radcliffe' })
echo $radcliffe->is_saved()       // false because she wasn't there, and the new record isn't saved yet
$radcliffe->save()
echo Author->count()              // 3 because saving added her
```

## ->force_delete()

`Book->force_delete()` deletes every row that matches from the table, even for a model that extends `SoftDeletes`, and gives how many. Use it to empty the bin, such as removing books deleted more than a year ago:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
Book->where(genre: 'story')->delete()
echo Book->only_trashed()->force_delete()     // 1 because one book was in the bin
echo Book->with_trashed()->count()            // 4 because its row is gone for good
```

## ->get()

`Book->get()` runs the query and gives the records as a list. Build the query with conditions and an order first; `->get()` is the step that reads:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$fantasy = Book->where(genre: 'fantasy')->order_by(price: desc)->get()
echo $fantasy->map(.title)        // ['The Silmarillion', 'The Hobbit'] because the dearer fantasy book comes first
```

## ->group_by()

`Book->group_by(columns)` splits the rows into groups that share the values of these columns, and gives a [grouped query](grouped_query.md) for totals per group: counts, sums, averages, the largest and the smallest. The database does the work:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->group_by(genre)->count()       // { fantasy: 2, novel: 2, story: 1 } because each book counts once in its genre
echo Book->group_by(genre)->sum(stock)    // { fantasy: 14, novel: 3, story: 5 } because the copies are added up per genre
```

## ->in_random_order()

`Book->in_random_order()` reads the rows in a random order, a new one each time. Use it for a "book of the day" or a shuffled quiz, with `->first()` or `->limit()`:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$pick = Book->in_random_order()->first()
echo Book->pluck(title)->contains($pick.title)    // true because the pick is one of the shop's books
echo Book->in_random_order()->count()             // 5 because the order changes, not the rows
```

## ->increment()

`Book->increment(column, by?)` adds to a number column on every row that matches, 1 unless `by:` says otherwise, in one statement, and gives how many rows changed. Use it for a delivery that tops up every book that has run out:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(stock: 0)->increment(stock, by: 4)   // 1 because only Persuasion had run out
echo Book->find(2).stock                              // 4 because four copies arrived
```

## ->insert()

`Tag->insert(rows)` adds rows from a map, or a list of maps, and gives how many were added. On a model each row is checked as `->create()` checks one, but no records come back, so it is quicker for loading many rows, such as an import:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Tag->insert([{ name: 'classic' }, { name: 'prize-winner' }])    // 2 because two tags were added
echo Tag->pluck(name)                                                 // ['classic', 'prize-winner'] because both were saved
```

## ->latest()

`Book->latest(column?)` sorts newest first: by `created_at` for a model that extends `Timestamps`, otherwise by the key, or by the column you name. It is the usual order for a feed or a list of recent orders:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->latest()->first().title            // 'Leaf by Niggle' because it was added last
echo Book->latest(pages)->first().title       // 'Emma' because latest(pages) puts the most pages first
```

## ->limit()

`Book->limit(count)` reads at most this many rows, so the database stops early. Use it for "top 3" lists and previews, after an order that puts the rows you want first:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->order_by(stock: desc)->limit(2)->pluck(title)      // ['The Hobbit', 'Leaf by Niggle'] because they have the most copies
```

## ->lock_for_update()

`Book->lock_for_update()` locks the rows it reads until the transaction ends, so nobody else can change them first. Use it inside a [transaction](database.md#-transaction) when you read a value and write it back, such as taking the last copy of a book. On SQLite, which locks the whole database while a transaction writes, it changes nothing:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$sold = $db->transaction(fn() {
  $emma = Book->where(title: 'Emma')->lock_for_update()->first()
  $emma->update(stock: $emma.stock - 1)
  return $emma.stock
})
echo $sold        // 2 because no one else could change Emma's stock between the read and the write
```

## ->max()

`Book->max(column)` gives the largest value of a column, or `null` when no rows match. Use it for the dearest price or the latest date without reading every row:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->max(price)                                 // 12 because The Silmarillion costs the most
echo Book->where(genre: 'poetry')->max(price)         // null because no rows match
```

## ->min()

`Book->min(column)` gives the smallest value of a column, or `null` when no rows match. Use it for a "prices from" label, or the earliest date in a table, without reading every row:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->min(price)                         // 4.5 because Leaf by Niggle is the cheapest
echo Book->where(genre: 'novel')->min(pages)  // 249 because Persuasion is the shorter novel
```

## ->offset()

`Book->offset(count)` skips this many rows first. With [`->limit()`](#-limit) it reads a slice, such as the third and fourth books; for pages people click through, [`->paginate()`](#-paginate) does the sums for you:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->offset(2)->limit(2)->pluck(title)      // ['The Hobbit', 'The Silmarillion'] because the first two are skipped
```

## ->oldest()

`Book->oldest(column?)` sorts oldest first: by `created_at` for a model that extends `Timestamps`, otherwise by the key, or by the column you name. It is the order for a queue of things to deal with, first come first served:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->oldest()->first().title            // 'Emma' because it was added first
echo Book->oldest(pages)->first().title       // 'Leaf by Niggle' because oldest(pages) puts the fewest pages first
```

## ->only_trashed()

`Book->only_trashed()` reads only the records that were soft-deleted. Use it for a bin page, where people can see what they deleted and bring it back:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
Book->find(1)->delete()
echo Book->only_trashed()->pluck(title)       // ['Emma'] because Emma is the only book in the bin
```

## ->or_where()

`Book->or_where(conditions)` keeps the rows that match the conditions so far, or these. Use it for "this or that" searches, such as fantasy books or anything under 5:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'fantasy')->or_where(fn(book) => $book.price < 5)->pluck(title)  // ['The Hobbit', 'The Silmarillion', 'Leaf by Niggle'] because Leaf by Niggle costs 4.5
```

## ->order_by()

`Book->order_by(columns)` sorts the rows by columns, smallest first unless a column says `desc`. Name several to break ties, such as by genre and then by price:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->order_by(price)->pluck(title)          // ['Leaf by Niggle', 'Persuasion', 'Emma', 'The Hobbit', 'The Silmarillion'] because the cheapest comes first
echo Book->order_by(genre: desc, price: asc)->pluck(title)   // ['Leaf by Niggle', 'Persuasion', 'Emma', 'The Hobbit', 'The Silmarillion'] because story, then novel, then fantasy, each cheapest first
```

## ->paginate()

`Book->paginate(per_page?, page?)` reads one page of rows and gives `{ items, page, per_page, total, last_page, from, to, has_more }`, with 15 rows a page unless you say. `page` can be a number or text, such as the `?page=` of a request, so a list page needs one line:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$page = Book->paginate(per_page: 2, page: 2)
echo $page.items->map(.title)     // ['The Hobbit', 'The Silmarillion'] because page 2 holds the third and fourth books
echo $page.last_page              // 3 because five books at two a page need three pages
echo $page.has_more               // true because page 3 is still to come
```

## ->pluck()

`Book->pluck(column)` gives one column of every row that matches, as a list, without reading the rest. Use it for a list of titles, or the ids to pass to another query:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'novel')->pluck(title)    // ['Emma', 'Persuasion'] because those are the two novels
echo Book->pluck(stock)->sum()                    // 22 because the shop holds 22 copies in all
```

## ->query()

`Book->query()` gives a query on the model with no conditions yet, to build on. Use it when conditions are added one at a time, such as from the filters on a search page:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$query = Book->query()
$query = $query->where(genre: 'fantasy')
$query = $query->where(fn(book) => $book.stock > 5)
echo $query->pluck(title)         // ['The Hobbit'] because it is the fantasy book with more than 5 copies
```

## ->restore()

`Book->restore()` brings back every soft-deleted record that matches and gives how many. Use it to undo a delete of several rows at once:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
Book->where(genre: 'novel')->delete()
echo Book->only_trashed()->restore()      // 2 because both novels came back
echo Book->count()                        // 5 because every book is back on the shelves
```

## ->search()

`Book->search(text?)` searches a searchable model's records for the words in text, best match first, and gives a [search](search_query.md) to narrow with `->where()`, sort with `->order_by()` and run with `->get()`. The model has to extend `Searchable` from KScript.Search, which keeps its index in step as records are saved. The shop's books aren't searchable, so this example has its own:

```kscript
import KScript.Data
import KScript.Search

model Recipe(searchable: [title, notes]) extends Searchable {
  title: string
  notes: string
}

$db->create_table(Recipe)
Recipe->create(title: 'Tomato soup', notes: 'Roast the tomatoes first')
Recipe->create(title: 'Bread', notes: 'Serve with tomato soup')
echo Recipe->search('tomato soup')->get()->map(.title)   // ['Tomato soup', 'Bread'] because a match in the title counts for more than one in the notes
echo Recipe->search('roast')->count()                    // 1 because only the soup's notes say roast
```

## ->select()

`Book->select(columns)` reads only these columns, and the records get `null` for the others. Use it to keep wide tables quick, such as reading only ids and titles for a menu:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$light = Book->select(id, title)->first()
echo $light.title         // 'Emma' because title was selected
echo $light.price         // null because price wasn't read
```

## ->skip_locked()

`Book->skip_locked()` goes with [`->lock_for_update()`](#-lock_for_update): rows another transaction has locked are skipped instead of waited for. It suits taking work from a table that several workers share, so each takes a different row. On SQLite, which has no row locks, it changes nothing:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$next = $db->transaction(fn() => Book->where(stock: 0)->lock_for_update()->skip_locked()->first())
echo $next.title          // 'Persuasion' because no one else held it, so it wasn't skipped
```

## ->sole()

`Book->sole()` gives the one row that matches. It stops with a `ModelNotFound` error when none do, and a `MultipleRecordsFound` error when more than one does. Use it when exactly one is expected, such as a unique code, so a mistake shows at once:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(title: 'Emma')->sole().pages                     // 474 because exactly one book is called Emma
echo Book->where(genre: 'fantasy')->sole() catch => $err.type      // 'MultipleRecordsFound' because two books are fantasy
```

## ->sql()

`Book->sql()` gives the SQL a query would run and its parameters, as `{ sql, params }`, without running it. Use it to see why a query is slow, or what a condition turned into. Note that soft-deleted rows are left out by the SQL itself:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$sql = Book->where(genre: 'novel')->sql()
echo $sql.params                          // ['novel'] because values are sent as parameters, not pasted in
echo $sql.sql->contains('deleted_at')     // true because the query leaves deleted books out
```

## ->sum()

`Book->sum(column)` gives the total of a column over the rows that match, and 0 when none do. Use it for totals such as the value of the stock:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->sum(stock)                             // 22 because the shop holds 22 copies
echo Book->where(genre: 'poetry')->sum(stock)     // 0 because no rows match
```

## ->update()

`Book->update(values)` sets columns on every row that matches, without reading them, and gives how many rows changed. Use it for a change to many rows at once, such as a sale on one genre. Always add conditions first:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'novel')->update(price: 5)    // 2 because both novels were changed
echo Book->where(genre: 'novel')->pluck(price)        // [5, 5] because both now cost 5
```

## ->update_or_create()

`Book->update_or_create(match, values?)` updates the first record that matches with the values, or saves a new one made from both maps, and gives the record. It suits imports that may bring rows you have and rows you don't, such as a supplier's price list:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->update_or_create({ title: 'Emma' }, { price: 10 }).price      // 10 because Emma was there, so her price changed
echo Book->count()                                                       // 5 because no new book was made
```

## ->upsert()

`Tag->upsert(row, key?)` adds a row, or when a row with the same value in the `key` column is already there, updates the fields given instead, in one statement. The key must be a unique column, the id unless you say. It gives how many rows the database changed:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
Tag->create(name: 'classic')
echo Tag->upsert({ id: 1, name: 'classics' }, key: 'id')     // 1 because the row with id 1 was updated
echo Tag->pluck(name)                                         // ['classics'] because no second tag was made
```

## ->value()

`Book->value(column)` gives one column of the first row, or `null` when none match. Use it to read a single value, such as a price, without the rest of the record:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(title: 'Emma')->value(price)      // 8.99 because that is Emma's price
echo Book->where(title: 'Ulysses')->value(price)   // null because the shop doesn't have Ulysses
```

## ->when()

`Book->when(test, then:, otherwise?)` changes the query with `then` only when the test is true, and with `otherwise` when it isn't. It keeps optional filters, such as a search box someone may leave empty, in one chain:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$search = 'Hob'
echo Book->when($search != '', then: fn(query) => $query->where(fn(book) => $book.title->contains($search)))->pluck(title)   // ['The Hobbit'] because the search was given, so the filter was added
$empty = ''
echo Book->when($empty != '', then: fn(query) => $query->where(fn(book) => $book.title->contains($empty)))->count()       // 5 because an empty search adds no filter
```

## ->where()

`Book->where(conditions)` keeps the rows that match. Give names and values (`genre: 'novel'`, where a list means any of them), or a function the database runs as SQL, such as `fn(book) => $book.pages > 300`. Conditions chain, and each one narrows the rows:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(genre: 'fantasy')->pluck(title)                          // ['The Hobbit', 'The Silmarillion'] because both are fantasy
echo Book->where(genre: ['novel', 'story'])->count()                      // 3 because a list means any of its values
echo Book->where(fn(book) => $book.pages > 300 and $book.stock > 2)->pluck(title)   // ['Emma', 'The Hobbit'] because both have over 300 pages and more than 2 copies
```

## ->where_not()

`Book->where_not(conditions)` leaves out the rows that match, the other way round from [`->where()`](#-where). Use it for "everything except", such as every book that isn't a novel:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where_not(genre: 'novel')->pluck(title)    // ['The Hobbit', 'The Silmarillion', 'Leaf by Niggle'] because the two novels are left out
```

## ->with()

`Book->with(relations)` loads relations with the records, one query per relation rather than one per record. Use it before a loop that reads a relation on each record, such as each book's author. A function as the value narrows the related records:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$books = Book->with(author)->get()
echo $books->map(.author.name)->unique()    // ['Jane Austen', 'J. R. R. Tolkien'] because each book came with its author
```

## ->with_count()

`Author->with_count(relations)` counts a list relation for each record, as a field named after it with `_count`, such as `books_count`. The database does the counting, so the related records aren't read:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$authors = Author->with_count(books)->get()
echo $authors->map(fn(author) => "{ $author.name }: { $author.books_count }")   // ['Jane Austen: 2', 'J. R. R. Tolkien: 3'] because each author's books were counted
```

## ->with_trashed()

`Book->with_trashed()` keeps soft-deleted records, which queries leave out unless you ask. Use it for admin pages and reports that need every row, deleted or not:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
Book->find(1)->delete()
echo Book->count()                        // 4 because Emma is in the bin
echo Book->with_trashed()->count()        // 5 because with_trashed counts her too
```
