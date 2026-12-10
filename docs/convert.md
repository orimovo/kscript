# Converting formats

## Introduction

Data moves between formats all the time: an API answers in JSON, a settings file is YAML, a spreadsheet is saved as CSV. Every value has one method for all of it, `->convert()`, and it reads like a sentence: convert *from* this format, *to* that one.

`from:` reads text written in a format and gives you the values in it. `to:` writes a value in a format. Give both to turn one format straight into another.

| Format | `from:` reads it | `to:` writes it |
|---|---|---|
| `json` | maps, lists, text, numbers | json text |
| `yaml` | maps, lists, text, numbers | yaml text |
| `csv` | a list of rows | csv text |
| `markdown`, `latex` | a document | with KScript.Document |
| `html` | | from Markdown with KScript.Markdown, from documents with KScript.Document |

## Reading text: from

`from:` takes text, a text block such as a ```` ```yaml ```` or ```` ```csv ```` block, a `json` or `csv` value, or an HTTP response (its body):

````kscript
$order = '{"fruit": "apple", "count": 3}'->convert(from: json)
echo $order.count   // 3 because the json text is now a map with a count key

$settings = ```yaml
theme: dark
size: 12
```
echo $settings->convert(from: yaml).size   // 12 because the yaml is read into a map
````

CSV has a header line by default, which names each row's keys. Write `not header` when every line is data, and each row is then a list of its cells:

````kscript
$prices = ```csv
fruit,price
apple,3
plum,5
```
echo $prices->convert(from: csv)[0].fruit       // 'apple' because the header line names the fruit column
echo $prices->convert(from: csv, not header)[0] // ['fruit', 'price'] because without a header the first line is a row too
````

## Checking it against a type: as

`as:` checks what was read against a type and turns it into records, so a missing or wrong field is an error on the line that read it, not a surprise later. A list of records is written as a declaration writes it, `Fruit[]`:

````kscript
type Fruit {
  fruit: string
  price: int
}

$prices = ```csv
fruit,price
apple,3
plum,5
```
$fruits = $prices->convert(from: csv, as: Fruit[])
echo $fruits[0].price + 1   // 4 because as: Fruit[] turned the '3' cell into the int 3
````

## Writing a format: to

`to:` writes any value: maps and lists as JSON or YAML, and a list of rows as CSV. `indented` spreads JSON over lines, and `headers:` picks and orders the CSV columns:

```kscript
$basket = [{ fruit: 'apple', count: 3 }, { fruit: 'plum', count: 5 }]

echo $basket->convert(to: json)                       // [{"fruit":"apple","count":3},{"fruit":"plum","count":5}] on one line
echo $basket->convert(to: json, indented)             // the same json, one key a line, for people to read
echo $basket->convert(to: csv, headers: ['count'])    // "count", then "3" and "5" because only the count column is asked for
```

## Both at once

Give `from:` and `to:` together to change one format into another without handling the values in between:

````kscript
$settings = ```yaml
theme: dark
size: 12
```
echo $settings->convert(from: yaml, to: json)   // {"theme":"dark","size":12} because the yaml is read, then written as json
````

## Shortcuts: from and to

When you only read or only write, `->from(type: json)` and `->to(type: csv)` say the same thing in fewer words. They take the same options as `->convert()`:

```kscript
$order = '{"fruit": "apple"}'->from(type: json)
echo $order.fruit                        // 'apple' because ->from(type: json) is ->convert(from: json)
echo [{ fruit: 'plum' }]->to(type: json) // [{"fruit":"plum"}] because ->to(type: json) is ->convert(to: json)
```

`->convert()` is the only way to change a format, so the older one-method-per-format spellings (`->json()`, `->yaml()`, `->csv()`, `->markdown()`, `->to_json()`, `->to_yaml()`, `->to_csv()`, and a document's `->html()`, `->latex()` and `->markdown()`) are errors that show the `->convert()` to write instead, with a fix in the editor.

## CSV values

A `csv` value is text that holds valid CSV: rows of cells split by commas, one row per line. Write it as a ```` ```csv ```` block, or give a variable the `csv` type and quoted text. Either way, a line that doesn't read as CSV (a quote that never closes, say) is an error where it is written, in the editor and when the script runs.

````kscript
const $prices = ```csv
  fruit,price
  apple,3
  plum,5
  ```

$totals: csv = 'month,total'
````

The first line usually names the columns. `.headers` reads them:

```kscript
echo $prices.headers // ['fruit', 'price']: the first line names the columns
```

### Reading cells

`->cells()` reads the cells of the csv. On its own, or with the `rows` flag, it gives every row; with `columns`, every column. `row:` picks one row and `column:` one column. Rows count from 0 (-1 is the last), and a column is named by its header or counted from 0:

```kscript
echo $prices->cells() // [{ fruit: 'apple', price: 3 }, { fruit: 'plum', price: 5 }]: every row
echo $prices->cells(columns) // { fruit: ['apple', 'plum'], price: [3, 5] }: every column, by its header
echo $prices->cells(row: 0).fruit // 'apple': the header line names each row's keys
echo $prices->cells(column: 'price') // [3, 5]: the cells under the price header
echo $prices->cells(row: 1, column: 'price') // 5: where plum's row meets the price column
```

`row:` and `rows` are one choice, and so are `column:` and `columns`: giving both of a pair is an error. One from each pair works together: `->cells(rows, column: 'price')` is every row's price, the same as `->cells(column: 'price')`. A one row and every column can't go together, because a row's cells are already one a column, so `->cells(row: 0, columns)` is an error that says to use `->cells(row: 0)`.

Cells written as numbers come out as numbers, so they add up straight away. Other cells are text, and so are codes such as `007`, whose leading zero would be lost.

The first line is a header unless every cell on it is a number, because then it is data. Puzzle input and readings usually have no header, so every line is a row of numbers. Say `header` or `not header` when the first line could be either:

````kscript
const $readings = ```csv
  387
  942
  945
  ```

echo $readings->cells(column: 0)->sum() // 2274: every line is a number, so there's no header
echo $prices->cells(not header)->count() // 3: the fruit,price line is a row too
````

Cells are split by commas. When a csv has no commas, tabs or semicolons split them instead, and so do spaces between numbers. Rows can hold different numbers of cells:

````kscript
const $numbers = ```csv
  -903 -642 -518 -585 446
  692 853
  ```

echo $numbers->cells(row: 0) // [-903, -642, -518, -585, 446]: spaces split the numbers
echo $numbers->cells(row: -1)->sum() // 1545: the last row, 692 + 853
echo $numbers->cells(column: 2) // [-518]: the third number of each row long enough to have one
echo $numbers->cells(columns) // [[-903, 692], [-642, 853], [-518], [-585], [446]]
````

Without a header, a column skips the rows too short to reach it, so `column: 2` gives the third number of every row that has one, and `columns` gives shorter lists for the later columns. A column no row reaches is an error. Under a header every row has every column, so a short row there is an error.

Give `as:` a type and the result is checked and turned into it. Rows become records of the type, with their cells turned into its field types:

```kscript
type Price {
  fruit: string
  price: int
}

$cheapest = $prices->cells(as: Price)->min(by: fn(row) => $row.price)
echo $cheapest.fruit // 'apple': 3 is the lowest price
```

### It isn't a file

`@read` reads a file, so it takes a `file_path`. Passing it csv text, as in `@read($prices, as: csv)`, is an error: "The 'path' argument needs a file_path, but this is csv text, not a file." Its quick fix reads the csv itself instead:

```kscript
echo $prices->cells() // the rows, read from the text itself
```

`->save()` writes it to a file, adding `.csv` when the name has no extension, and `@read` reads that file back:

```kscript
$prices->save('prices') // writes prices.csv
```

## Files in a format

`@read` and `@write` from KScript.IO pick a file's format from its extension. A `.csv` file is written from a list of maps, the first one's keys making the header, and read back as one map per row. Cells that hold a comma, a quote or a line break are quoted, so they come back as they were. Every cell is read as text, and `as:` turns the rows into records of a type:

```kscript
import KScript.IO

type Person {
  name: string
  age: int
}

@write(./people.csv, [{ name: 'Ada, Countess', age: 36 }, { name: 'Alan', age: 41 }])
$people = @read(./people.csv, as: Person[])
echo $people[0].age + 1 // 37: as: made the cell a number
```

`as: bytes` reads any file as a `base64` value of its bytes, and `@write` writes a `base64` value as its bytes, so a picture or a zip file is copied exactly. `atomic` writes beside the file and then moves the new one into place, so a crash never leaves half a file:

```kscript
import KScript.IO

$logo = @read(./logo.png, as: bytes)
@write(./copy.png, $logo)
@write(./state.json, { count: 1 }, atomic)
```

`@with_temp_file()` and `@with_temp_folder()` give a function a new empty file or folder of its own, and delete it when the function returns, or when it fails:

```kscript
import KScript.IO

$rows = @with_temp_folder(fn(folder) {
  $table = $folder->join('rows.csv')
  @write($table, [{ id: 1 }])
  return @read($table)
})
```
