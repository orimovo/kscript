# Records

A record is one row of a model's table, read into KScript: `Book->find(1)` gives the book with id 1. Its fields are the row's columns, and its relations read like fields (`$book.author.name`). Change fields with `=` and call `->save()`, or use the methods here, which change one record. To change many rows at once, use a [query](query.md) instead. [Creating and updating records](../data.md#creating-and-updating-records) shows more.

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

## ->decrement()

`->decrement(field, by?)` takes away from a number field in the database in one statement, 1 unless `by:` says otherwise, sets the record's field to the new value and gives the record back. Doing it in one statement means two sales at the same moment both count:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$emma = Book->find(1)
echo $emma->decrement(stock).stock        // 2 because one of Emma's 3 copies was sold
echo Book->find(1).stock                  // 2 because the database changed too
```

## ->delete()

`->delete()` deletes the record and is true when it did. For a model that extends `SoftDeletes`, such as Book, the row stays and is only marked deleted: queries leave it out, and [`->restore()`](#-restore) brings it back:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->find(2)->delete()              // true because Persuasion was there to delete
echo Book->count()                        // 4 because queries leave deleted books out
echo Book->with_trashed()->count()        // 5 because the row is still in the table
```

## ->dirty()

`->dirty()` gives the names of the fields that were changed but not saved yet. Use it to show what an edit would change, or to log what someone changed:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$emma = Book->find(1)
$emma.price = 9.5
$emma.stock = 1
echo $emma->dirty()       // ['price', 'stock'] because both were changed and not saved
$emma->save()
echo $emma->dirty()       // [] because saving wrote them
```

## ->force_delete()

`->force_delete()` deletes the record's row from the table, even for a model that extends `SoftDeletes`, and is true when it did. Use it when a record really must go, such as one entered by mistake:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->find(5)->force_delete()        // true because Leaf by Niggle was there
echo Book->with_trashed()->count()        // 4 because the row is gone, not only hidden
```

## ->fresh()

`->fresh()` gives the record as the database has it now, as a new record, or `null` if it was deleted. The record you had is left as it was. Use it after something else may have changed the row, such as a query that updated many rows:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$hobbit = Book->find(3)
Book->where(title: 'The Hobbit')->update(stock: 20)
echo $hobbit.stock                // 12 because this record was read before the update
echo $hobbit->fresh().stock       // 20 because fresh reads the row again
```

## ->increment()

`->increment(field, by?)` adds to a number field in the database in one statement, 1 unless `by:` says otherwise, sets the record's field to the new value and gives the record back. Use it for counts, such as stock that arrives or page views, so two at once both count:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$persuasion = Book->find(2)
echo $persuasion->increment(stock, by: 5).stock       // 5 because five copies arrived and it had none
```

## ->is()

`->is(other)` is true when the other record is the same row: a record of the same model with the same key, or that key itself. Records read twice are different values, so use it rather than `==` to ask "is this the same book?":

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$hobbit = Book->find(3)
echo $hobbit->is(Book->where(title: 'The Hobbit')->first())   // true because both are row 3
echo $hobbit->is(3)                                           // true because 3 is its key
echo $hobbit->is(Book->find(4))                               // false because that is The Silmarillion
```

## ->is_dirty()

`->is_dirty(field?)` is true when the record has changes that aren't saved: any field, or the one named. Use it to save only when something changed, or to warn before leaving an edit:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$emma = Book->find(1)
$emma.price = 9.5
echo $emma->is_dirty()            // true because the price changed
echo $emma->is_dirty(title)       // false because the title didn't
```

## ->is_saved()

`->is_saved()` is true when the record is in the database: it was read from it or has been saved. A record made with the model's name and not saved yet is false. Use it to tell a new record from one being edited, such as to choose a form's button:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->find(1)->is_saved()        // true because it was read from the database
$sanditon = Book(title: 'Sanditon', genre: 'novel', pages: 160, price: 6, author: Author->first(), tags: [])
echo $sanditon->is_saved()            // false because it hasn't been saved yet
```

## ->load()

`->load(relations)` loads relations onto the record now, or again if they were loaded, and gives the record back. Use it on a record you already have before passing it on, such as to a view or a JSON answer, which only include relations that are loaded:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$book = Book->find(4)->load(author)
echo $book.author.name        // 'J. R. R. Tolkien' because the author was loaded with the book
```

## ->replicate()

`->replicate(except?)` gives a copy of the record that isn't saved yet, without its key and timestamps, and without the fields named in `except`. Use it to start a new record from an old one, such as a new edition of a book, then call [`->save()`](#-save):

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$gift = Book->find(1)->replicate(except: [title])
echo $gift.title          // null because except: left it out
$gift.title = 'Emma (gift edition)'
$gift->save()
echo $gift.id             // 6 because saving made a new row
echo $gift.price          // 8.99 because the other fields were copied
```

## ->restore()

`->restore()` brings back a record that was soft-deleted and gives it back. Use it for an "undo" after a delete, or a bin that people can take things out of:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$persuasion = Book->find(2)
$persuasion->delete()
echo $persuasion->restore().title     // 'Persuasion' because the book is back
echo Book->count()                    // 5 because queries see it again
```

## ->save()

`->save()` saves the record: it adds it when it is new, and otherwise writes the fields that changed. It gives the record back. Change fields one at a time, then save once:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$emma = Book->find(1)
$emma.price = 9.5
$emma->save()
echo Book->find(1).price          // 9.5 because the change was saved
```

## ->touch()

`->touch()` sets `updated_at` to now and saves, for a model that extends `Timestamps`, and gives the record back. Use it to show something changed when nothing in its own row did, such as a list whose items were edited:

```kscript
import KScript.Data

model Shelf extends Timestamps {
  name: string
}

$db->create_table(Shelf)
$fantasy = Shelf->create(name: 'Fantasy')
$fantasy->touch()
echo $fantasy.updated_at >= $fantasy.created_at       // true because touch moved updated_at to now
```

## ->update()

`->update(values)` sets fields and saves in one step, and gives the record back. Each value is checked against its field's type, and fields the model guards are left out, so it is safe to pass a form's values straight in:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$silmarillion = Book->find(4)->update(price: 14, stock: 6)
echo $silmarillion.price          // 14 because update set it
echo Book->find(4).stock          // 6 because update saved too
```
