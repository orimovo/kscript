# Grouped queries

A grouped query splits a query's rows into groups that share a value, such as books by genre, so you can count or total each group in one go. `->group_by(columns)` on a [model or query](query.md#-group_by) gives one, and each of its methods gives a map from each group's value to its result: `Book->group_by(genre)->count()` gives `{ fantasy: 2, novel: 2, story: 1 }`. The database does the counting, so it is quick however many rows there are. [Counting and totals](../data.md#counting-and-totals) shows more.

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

## ->average()

`->average(column)` gives the average of a column in each group, as a map from each group's value to its average. Use it for a report such as the average length of a book in each genre:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->group_by(genre)->average(pages)        // { fantasy: 337.5, novel: 361.5, story: 32 } because (310 + 365) / 2 is 337.5 and (474 + 249) / 2 is 361.5
```

## ->count()

`->count()` gives how many rows each group has. Conditions before `->group_by()` count only the rows that match, such as the books that are in stock in each genre:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->group_by(genre)->count()                                   // { fantasy: 2, novel: 2, story: 1 } because each book counts once in its genre
echo Book->where(fn(book) => $book.stock > 0)->group_by(genre)->count()   // { fantasy: 2, novel: 1, story: 1 } because Persuasion is out of stock
```

## ->max()

`->max(column)` gives the largest value of a column in each group. Use it for the dearest book in each genre, or the newest order of each customer:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->group_by(genre)->max(price)            // { fantasy: 12, novel: 8.99, story: 4.5 } because The Silmarillion and Emma are the dearest of their genres
```

## ->min()

`->min(column)` gives the smallest value of a column in each group. Use it for a "from" price on each shelf, or the oldest record of each kind:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->group_by(genre)->min(price)            // { fantasy: 9.99, novel: 7.5, story: 4.5 } because The Hobbit and Persuasion are the cheapest of their genres
```

## ->sum()

`->sum(column)` gives the total of a column in each group, and 0 for a group whose values are all empty. Use it for totals per group, such as how many copies of each genre are on the shelves. Grouping by two columns nests the maps:

```kscript
import KScript.Data
import "shop.kscript"

@open_shop()
echo Book->group_by(genre)->sum(stock)                    // { fantasy: 14, novel: 3, story: 5 } because 12 + 2 copies are fantasy
echo Book->group_by(genre, author_id)->sum(stock).novel   // { '1': 3 } because both novels are by author 1, Jane Austen
```
