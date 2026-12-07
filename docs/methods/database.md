# Databases

`$db` is the project's database: SQLite in `data/app.sqlite` unless the settings name another, such as Postgres or MySQL. It comes with `KScript.Data`, and `@db(connection: name)` gives another connection from the settings. Most work goes through [models](model.md), so `$db` is for the rest: making tables in scripts and tests, SQL you write yourself, tables with no model, and transactions. [Databases](../data.md) covers connections and migrations.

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

## ->create_table()

`->create_table(model)` makes a model's table and its indexes, and is true when it made them; when the table is already there it does nothing and is false. It also makes the pivot tables of the model's many to many relations. It suits scripts and tests; a project whose tables hold data changes them with [migrations](../data.md#migrations):

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()

model Review {
  text: string
  stars: int
}

echo $db->create_table(Review)        // true because the shop had no reviews table
echo $db->create_table(Review)        // false because the table is there now, so nothing changed
```

## ->describe_table()

`->describe_table(table)` gives what the database knows about a table, by model or by name: its `columns`, `indexes` and `keys`. Each column has a `name`, a `type`, whether it is `nullable` and its `default_value`. Use it to check what a migration did:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$books = $db->describe_table(Book)
echo $books.columns->map(.name)       // ['id', 'title', 'genre', 'pages', 'price', 'stock', 'author_id', 'deleted_at'] because each field is a column, and author is kept as author_id
```

## ->drop_table()

`->drop_table(table)` deletes a table and everything in it, by model or by name, and is true when there was one. It can't be undone, so keep it for scripts that start over and for tests:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo $db->drop_table('tags')          // true because the shop had a tags table
echo $db->has_table('tags')           // false because it is gone, with its rows
echo $db->drop_table('tags')          // false because there was nothing left to drop
```

## ->has_table()

`->has_table(name)` is true when the database has the table, given a model or a table's name. Use it in a script that sets itself up the first time it runs:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo $db->has_table(Book)             // true because open_shop made the books table
echo $db->has_table('orders')         // false because the shop doesn't take orders yet
```

## ->sql()

`->sql(text, as?)` runs SQL you write. Each `{ }` in double quotes is sent as a parameter, never pasted into the SQL, so any value is safe. A query gives its rows as maps, or as records of the type given as `as:`; any other statement gives how many rows it changed:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$genre = 'fantasy'
echo $db->sql("select title from books where genre = {$genre} order by title")->map(.title)    // ['The Hobbit', 'The Silmarillion'] because the genre was sent as a parameter
echo $db->sql('update books set stock = stock + 1 where stock = 0')                             // 1 because only Persuasion was out of stock
```

## ->table()

`->table(name)` gives a query on a table that has no model, such as one another app writes to. It has every query method, and its rows come back as maps rather than records:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$books = $db->table('books')
echo $books->where(genre: 'novel')->pluck(title)      // ['Emma', 'Persuasion'] because those are the two novels
echo $books->first()->type()                          // 'map' because a table with no model gives maps
```

## ->tables()

`->tables()` gives the names of the database's tables, sorted. Use it to see what a database holds, or in a test that checks a migration made its tables:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo $db->tables()        // ['authors', 'book_tag', 'books', 'tags'] because book_tag is the pivot table that links books and tags
```

## ->transaction()

`->transaction(work, retries?)` runs `work` so that everything it saves is kept together, or, when it fails, not at all, and gives what `work` gives. Use it for steps that only make sense as a whole, such as taking a book out of stock and recording the sale. `retries` tries again when the database is busy:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
$left = $db->transaction(fn() {
  Book->where(title: 'Emma')->decrement(stock)
  return Book->where(title: 'Emma')->value(stock)
})
echo $left        // 2 because the sale was kept
$failed = $db->transaction(fn() {
  Book->where(title: 'Emma')->update(stock: 0)
  throw Payment "Card declined"
}) catch => $err.message
echo $failed                                          // 'Card declined' because the error ended the transaction
echo Book->where(title: 'Emma')->value(stock)         // 2 because the update was undone with it
```
