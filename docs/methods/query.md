# Queries

A query is a question for the database that hasn't been asked yet. A [model's](model.md) methods start one (`Book->where(genre: 'fantasy')`), and so does calling a relation as a method (`$tolkien->books()`), which keeps to that author's books. Methods such as `->where()` and `->order_by()` give the query back so they chain, and the ones that read, count or change rows, such as `->get()`, `->count()` and `->update()`, run it as one SQL statement. A relation query also links and unlinks many to many records. [Queries](../data.md#queries) shows more.

The examples use a small book shop, and many ask about Tolkien's books through `$tolkien->books()`. `shop.kscript` holds the models and a function that opens the shop: it makes the tables and fills them with five books by two authors. Books extend `SoftDeletes`, so deleting one only hides it:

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

## ->attach()

`->attach(records)`, on a many to many relation such as `$book->tags()`, links records through its pivot table: records, keys, or a list of either. Links already there are kept, and it gives how many were added. Use it to tag a book:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$classic = Tag->create(name: 'classic')
$fantasy = Tag->create(name: 'epic')
$hobbit = Book->find(3)
echo $hobbit->tags()->attach([$classic, $fantasy])     // 2 because both tags were linked
echo $hobbit->tags()->attach($classic)                 // 0 because that link was already there
echo $hobbit->tags()->pluck(name)                      // ['classic', 'epic'] because the book has both tags now
```

## ->average()

`->average(column)` gives the average of a column over the query's rows, or `null` when there are none. On a relation query it averages only the related rows, such as the price of one author's books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->average(pages)        // 235.66666666666666 because (310 + 365 + 32) / 3 is 235.67
```

## ->chunk()

`->chunk(size, work)` reads the query's rows a batch at a time and calls `work` with each batch and its number, from 0, so a long list never has to fit in memory. Return `false` from `work` to stop early:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$titles = []
Book->where(genre: 'fantasy')->chunk(1, fn(books, number) {
  $titles = $titles->push("{ $number }: { $books->first().title }")
  return true
})
echo $titles      // ['0: The Hobbit', '1: The Silmarillion'] because each batch of one came with its number
```

## ->count()

`->count()` gives how many rows the query matches, counted by the database. On a relation query, it counts only the related rows, such as one author's books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->count()                                   // 3 because Tolkien wrote three of the books
echo $tolkien->books()->where(fn(book) => $book.pages > 100)->count()    // 2 because Leaf by Niggle has only 32 pages
```

## ->create()

`->create(values)`, on a relation such as `$author->books()`, saves a new record that belongs to the relation's owner: the new book's author is set for you. On a many to many relation, it saves the record and links it. Use it to add a record "to" another one:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$book = $tolkien->books()->create(title: 'Farmer Giles of Ham', genre: 'story', pages: 78, price: 5)
echo $book.author.name                    // 'J. R. R. Tolkien' because create on his books set the author
echo $tolkien->books()->count()           // 4 because he has one more book now
```

## ->cursor_paginate()

`->cursor_paginate(per_page?, after?, key?, descending?)` reads one page of the query's rows by a unique key and gives `{ items, has_more, next }`. Pass `next` as `after:` for the next page. It stays quick on huge tables, which suits an endless-scrolling list of one author's books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$page = $tolkien->books()->cursor_paginate(per_page: 2)
echo $page.items->map(.title)     // ['The Hobbit', 'The Silmarillion'] because those are his first two books by id
echo $page.has_more               // true because Leaf by Niggle is still to come
```

## ->decrement()

`->decrement(column, by?)` takes away from a number column on every row the query matches, in one statement, and gives how many changed. Use it for a sale of one author's books, so two at once both count:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->decrement(stock, by: 2)       // 3 because all three of his books lost two copies
echo $tolkien->books()->pluck(stock)                  // [10, 0, 3] because each went down by two
```

## ->delete()

`->delete()` deletes every row the query matches and gives how many. Books extend `SoftDeletes`, so they are only marked deleted and can be restored. Use it to remove everything of one kind, such as books that are out of stock:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(stock: 0)->delete()      // 1 because only Persuasion had no copies
echo Book->pluck(title)->contains('Persuasion')   // false because deleted books are left out
```

## ->detach()

`->detach(records?)`, on a many to many relation such as `$book->tags()`, unlinks records, or every record when you give none, and gives how many links were removed. The records themselves stay; only the links go:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$classic = Tag->create(name: 'classic')
$romance = Tag->create(name: 'romance')
$emma = Book->find(1)
$emma->tags()->attach([$classic, $romance])
echo $emma->tags()->detach($romance)      // 1 because one link was removed
echo $emma->tags()->pluck(name)           // ['classic'] because only the classic tag is left
echo Tag->count()                         // 2 because detaching doesn't delete the tag
```

## ->distinct()

`->distinct()` leaves out rows that repeat an earlier one in the columns selected. Use it after [`->select()`](#-select) to list the different values a query's rows have, such as the genres one author writes in:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->select(genre)->distinct()->pluck(genre)    // ['fantasy', 'story'] because his two fantasy books share a genre
```

## ->exists()

`->exists()` is true when the query matches any row, and stops at the first, so it is quicker than counting. Use it to ask whether an author has any book in stock:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$austen = Author->find(1)
echo $austen->books()->where(fn(book) => $book.stock > 0)->exists()     // true because Emma has copies
echo $austen->books()->where(genre: 'fantasy')->exists()                // false because she wrote no fantasy
```

## ->find()

`->find(id)` gives the record with this key among the query's rows, or `null`. On a relation query it only finds records that belong to the owner, which stops one person reading another's records by changing an id:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->find(3).title     // 'The Hobbit' because book 3 is one of his
echo $tolkien->books()->find(1)           // null because book 1, Emma, isn't his
```

## ->find_or_fail()

`->find_or_fail(id)` gives the record with this key among the query's rows, or stops with a `ModelNotFound` error, which a route answers with a 404. On a relation query, it is how a page shows only the owner's records:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->find_or_fail(4).title                     // 'The Silmarillion' because book 4 is his
echo $tolkien->books()->find_or_fail(1) catch => $err.type        // 'ModelNotFound' because Emma isn't his
```

## ->first()

`->first()` gives the query's first row, or `null` when none match. After an order, it reads "the one that ...", such as an author's longest book:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->order_by(pages: desc)->first().title      // 'The Silmarillion' because it is his longest book
```

## ->first_or_fail()

`->first_or_fail()` gives the query's first row, or stops with a `ModelNotFound` error when none match, which a route answers with a 404. Use it for pages found by something other than the id:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->where(genre: 'story')->first_or_fail().title           // 'Leaf by Niggle' because it is his one story
echo $tolkien->books()->where(genre: 'novel')->first_or_fail() catch => $err.type    // 'ModelNotFound' because he has no novel in the shop
```

## ->force_delete()

`->force_delete()` deletes every row the query matches from the table, even for a model that extends `SoftDeletes`, and gives how many. Use it to empty the bin of one kind of record:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
Book->where(genre: 'novel')->delete()
echo Book->only_trashed()->where(genre: 'novel')->force_delete()     // 2 because both novels were in the bin
echo Book->with_trashed()->count()                                   // 3 because their rows are gone for good
```

## ->get()

`->get()` runs the query and gives its records as a list. Everything before it only builds the query; `->get()` is the step that reads:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$books = $tolkien->books()->where(genre: 'fantasy')->order_by(title)->get()
echo $books->map(.title)      // ['The Hobbit', 'The Silmarillion'] because those are his fantasy books, by title
```

## ->group_by()

`->group_by(columns)` splits the query's rows into groups that share these columns' values, and gives a [grouped query](grouped_query.md) for counts and totals per group. On a relation query it groups only the related rows:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->group_by(genre)->sum(stock)     // { fantasy: 14, story: 5 } because his fantasy books hold 12 + 2 copies
```

## ->in_random_order()

`->in_random_order()` reads the query's rows in a random order, a new one each time. Use it to pick, say, a random book by one author to recommend:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$pick = $tolkien->books()->in_random_order()->first()
echo $pick.author.name        // 'J. R. R. Tolkien' because the pick is always one of his books
```

## ->increment()

`->increment(column, by?)` adds to a number column on every row the query matches, in one statement, and gives how many changed. Use it for a delivery of one author's books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$austen = Author->find(1)
echo $austen->books()->increment(stock, by: 10)       // 2 because both of her books got ten copies
echo $austen->books()->pluck(stock)                   // [13, 10] because 3 and 0 went up by ten
```

## ->insert()

`->insert(rows)` adds rows from a map or a list of maps and gives how many were added. On a table with no model, from `$db->table()`, the rows aren't checked against a type, so it suits tables another app owns:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$db->sql('create table visits (page text, views integer)')
echo $db->table('visits')->insert([{ page: '/books/3', views: 12 }, { page: '/books/4', views: 5 }])   // 2 because both rows were added
echo $db->table('visits')->sum(views)                                                                  // 17 because 12 + 5 views were stored
```

## ->latest()

`->latest(column?)` sorts the query newest first: by `created_at` for a model that extends `Timestamps`, otherwise by the key, or by the column you name. It gives an author's newest additions first:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->latest()->first().title       // 'Leaf by Niggle' because it was added last
```

## ->limit()

`->limit(count)` reads at most this many of the query's rows, so the database stops early. Use it after an order for "top" lists, such as an author's two longest books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->order_by(pages: desc)->limit(2)->pluck(title)    // ['The Silmarillion', 'The Hobbit'] because those two are his longest
```

## ->lock_for_update()

`->lock_for_update()` locks the rows the query reads until the transaction ends, so no one else changes them first. Use it inside a [transaction](database.md#-transaction) to read a value and write it back safely. On SQLite, which locks the whole database while a transaction writes, it changes nothing:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$left = $db->transaction(fn() {
  $hobbit = Book->where(title: 'The Hobbit')->lock_for_update()->first()
  $hobbit->decrement(stock)
  return $hobbit.stock
})
echo $left        // 11 because the row stayed locked from the read to the write
```

## ->max()

`->max(column)` gives the largest value of a column among the query's rows, or `null` when there are none. Use it for an author's dearest book or the latest date in a list:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->max(price)        // 12 because The Silmarillion is his dearest book
```

## ->min()

`->min(column)` gives the smallest value of a column among the query's rows, or `null` when there are none. Use it for a "from" price for one author's books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->min(price)        // 4.5 because Leaf by Niggle is his cheapest book
```

## ->offset()

`->offset(count)` skips this many of the query's rows first. With [`->limit()`](#-limit) it reads a slice, such as the second of an author's books; [`->paginate()`](#-paginate) does this for pages people click through:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->offset(1)->limit(1)->pluck(title)     // ['The Silmarillion'] because the first book is skipped
```

## ->oldest()

`->oldest(column?)` sorts the query oldest first: by `created_at` for a model that extends `Timestamps`, otherwise by the key, or by the column you name. It suits a queue of records to deal with in turn:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->oldest(pages)->first().title      // 'Leaf by Niggle' because oldest(pages) puts the fewest pages first
```

## ->only_trashed()

`->only_trashed()` keeps only the query's soft-deleted rows. Use it for a bin page that shows one person's deleted records:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

Book->find(5)->delete()
echo $tolkien->books()->only_trashed()->pluck(title)      // ['Leaf by Niggle'] because it is his only book in the bin
```

## ->or_where()

`->or_where(conditions)` keeps the rows that match the conditions so far, or these. On a relation query, both sides stay inside the relation, so "his fantasy books, or his short ones" doesn't reach other authors' books:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->where(genre: 'fantasy')->or_where(fn(book) => $book.pages < 100)->pluck(title)  // ['The Hobbit', 'The Silmarillion', 'Leaf by Niggle'] because Leaf by Niggle is short
```

## ->order_by()

`->order_by(columns)` sorts the query's rows, smallest first unless a column says `desc`. Name several columns to break ties:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->order_by(pages: desc)->pluck(title)   // ['The Silmarillion', 'The Hobbit', 'Leaf by Niggle'] because the longest comes first
```

## ->paginate()

`->paginate(per_page?, page?)` reads one page of the query's rows and gives `{ items, page, per_page, total, last_page, from, to, has_more }`. `page` can be text from a request's `?page=`, so a list page needs one line:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$page = $tolkien->books()->paginate(per_page: 2, page: '2')
echo $page.items->map(.title)     // ['Leaf by Niggle'] because page 2 holds his third book
echo $page.total                  // 3 because he has three books in all
```

## ->pluck()

`->pluck(column)` gives one column of every row the query matches, as a list, without reading the rest. Use it for a list of titles, or the ids to hand to another query:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->pluck(title)      // ['The Hobbit', 'The Silmarillion', 'Leaf by Niggle'] because those are his books
```

## ->restore()

`->restore()` brings back every soft-deleted row the query matches and gives how many. Use it to undo a delete of a group of records:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$tolkien->books()->delete()
echo $tolkien->books()->only_trashed()->restore()     // 3 because all three of his books came back
```

## ->select()

`->select(columns)` reads only these columns of the query's rows, and the records get `null` for the others. Use it to keep a list quick when you only need a few columns:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$light = $tolkien->books()->select(id, title)->first()
echo $light.title         // 'The Hobbit' because title was read
echo $light.stock         // null because stock wasn't
```

## ->skip_locked()

`->skip_locked()` goes with [`->lock_for_update()`](#-lock_for_update): rows another transaction has locked are skipped instead of waited for, so several workers sharing a table each take a different row. On SQLite, which has no row locks, it changes nothing:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$next = $db->transaction(fn() => Book->where(genre: 'story')->lock_for_update()->skip_locked()->first())
echo $next.title          // 'Leaf by Niggle' because no one else held it
```

## ->sole()

`->sole()` gives the one row the query matches, and stops with `ModelNotFound` when none do or `MultipleRecordsFound` when several do. Use it where exactly one is expected, so a mistake shows at once:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->where(genre: 'story')->sole().title             // 'Leaf by Niggle' because it is his only story
echo $tolkien->books()->where(genre: 'fantasy')->sole() catch => $err.type   // 'MultipleRecordsFound' because he has two fantasy books
```

## ->sql()

`->sql()` gives the SQL the query would run and its parameters, as `{ sql, params }`, without running it. Use it to see what a relation or a condition turned into:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$sql = $tolkien->books()->sql()
echo $sql.params                              // [2] because the author's id is sent as a parameter
echo $sql.sql->contains('author_id')          // true because a relation query filters on the author_id column
```

## ->sum()

`->sum(column)` gives the total of a column over the query's rows, and 0 when there are none. Use it for totals such as one author's copies in stock:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->sum(stock)        // 19 because 12 + 2 + 5 copies are his
```

## ->sync()

`->sync(records)`, on a many to many relation such as `$book->tags()`, links exactly these records and unlinks the rest. It gives `{ attached, detached }`, the keys added and removed. It suits a form of checkboxes, where what is ticked is the whole answer:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$classic = Tag->create(name: 'classic')
$romance = Tag->create(name: 'romance')
$satire = Tag->create(name: 'satire')
$emma = Book->find(1)
$emma->tags()->attach([$classic, $romance])
$changes = $emma->tags()->sync([$classic, $satire])
echo $changes.attached        // [3] because satire, tag 3, wasn't linked yet
echo $changes.detached        // [2] because romance, tag 2, wasn't in the list
```

## ->toggle()

`->toggle(records)`, on a many to many relation such as `$book->tags()`, links the records given that aren't linked and unlinks the ones that are, and gives `{ attached, detached }`. It suits a button that switches something on and off, such as a favourite:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$classic = Tag->create(name: 'classic')
$emma = Book->find(1)
echo $emma->tags()->toggle($classic).attached     // [1] because the tag wasn't linked, so toggle linked it
echo $emma->tags()->toggle($classic).detached     // [1] because now it was, so toggle unlinked it
```

## ->update()

`->update(values)` sets columns on every row the query matches, without reading them, and gives how many rows changed. On a relation query it only touches the related rows, such as a price change for one author:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->update(price: 10)     // 3 because all three of his books changed
echo Book->find(1).price                      // 8.99 because Emma isn't his, so she kept her price
```

## ->upsert()

`->upsert(row, key?)` adds a row, or updates the given fields of the row with the same value in the `key` column, in one statement. On a table with no model it suits counters and imports keyed on a unique column:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$db->sql('create table stock_levels (isbn text primary key, copies integer)')
$levels = $db->table('stock_levels')
echo $levels->upsert({ isbn: '9780261102217', copies: 4 }, key: 'isbn')     // 1 because the row was added
$levels->upsert({ isbn: '9780261102217', copies: 9 }, key: 'isbn')
echo $levels->value(copies)                                                  // 9 because the second upsert updated the same row
```

## ->value()

`->value(column)` gives one column of the query's first row, or `null` when none match. Use it to read a single value, such as an author's top price:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->order_by(price: desc)->value(title)      // 'The Silmarillion' because it is his dearest book
```

## ->when()

`->when(test, then:, otherwise?)` changes the query with `then` only when the test is true, or with `otherwise` when it isn't. It keeps optional filters, such as an "in stock only" box, in one chain:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

$in_stock_only = true
echo $tolkien->books()->when($in_stock_only, then: fn(query) => $query->where(fn(book) => $book.stock > 2))->pluck(title)   // ['The Hobbit', 'Leaf by Niggle'] because the box was ticked, so books with 2 or fewer copies were left out
```

## ->where()

`->where(conditions)` keeps the rows that match: names and values, or a function the database runs as SQL. Conditions chain and each one narrows the query. A condition can read through relations, such as a book's author's name:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->where(fn(book) => $book.author.name == 'Jane Austen')->pluck(title)    // ['Emma', 'Persuasion'] because the database followed author to read the name
echo Book->where(genre: 'fantasy')->where(fn(book) => $book.price < 10)->pluck(title)  // ['The Hobbit'] because both conditions must hold
```

## ->where_not()

`->where_not(conditions)` leaves out the rows that match, the other way round from [`->where()`](#-where). Use it for "all but", such as an author's books other than fantasy:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

echo $tolkien->books()->where_not(genre: 'fantasy')->pluck(title)     // ['Leaf by Niggle'] because his fantasy books are left out
```

## ->with()

`->with(relations)` loads relations with the query's records, one query per relation rather than one per record. Name a relation's own relations with a dot, such as `author.books`:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$books = Book->where(genre: 'novel')->with(author.books)->get()
echo $books->first().author.books->count()    // 2 because Austen's books were loaded with her
```

## ->with_count()

`->with_count(relations)` counts a list relation for each of the query's records, as a field named after it with `_count`. The database counts, so the related rows aren't read:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$busy = Author->with_count(books)->where(fn(author) => $author.books->count() > 2)->get()
echo $busy->map(.name)            // ['J. R. R. Tolkien'] because only he has more than two books
echo $busy->first().books_count   // 3 because with_count added books_count
```

## ->with_trashed()

`->with_trashed()` keeps the query's soft-deleted rows, which queries leave out unless you ask. Use it for reports that need every row:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$tolkien = Author->find(2)

Book->find(5)->delete()
echo $tolkien->books()->count()                   // 2 because Leaf by Niggle is in the bin
echo $tolkien->books()->with_trashed()->count()   // 3 because with_trashed counts it too
```
