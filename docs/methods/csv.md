# CSV

A `csv` value is a table written as CSV: a ```` ```csv ```` block in a script, a file read as CSV, or text declared `csv`. The first line is a header that names the columns, unless every cell on it is a number. Cells written as numbers come out as numbers. [CSV values](../convert.md#csv-values) shows how to read one, and `->convert(from: csv)` turns one into a list of rows.

## ->cells()

`->cells(row?, rows?, column?, columns?, header?, as?)` reads the table's cells the way you'd read a table. On its own, or with `rows`, it gives every row, as maps keyed by the header; with `columns` it gives every column. `row:` picks one row (counted from 0, and -1 is the last) and `column:` one column, by its header or its number. Both together give one cell:

````kscript
$prices = ```csv
  fruit,price
  apple,3
  plum,5
  ```
echo $prices->cells(row: 0).fruit             // 'apple' because the header line names each row's keys
echo $prices->cells(column: 'price')          // [3, 5] because the cells under price are numbers
echo $prices->cells(row: 1, column: 'price')  // 5 because row 1 is plum, and its price is 5
echo $prices->cells(column: 'price')->sum()   // 8 because 3 + 5 is 8
````

`header` and `not header` decide whether the first line is a header when the guess is wrong, and `as:` checks the rows against a type and turns them into records.

## ->save()

`->save(path)` writes the table to a file, adding `.csv` when the path has no extension. Use it to hand a report to a spreadsheet. Paths start from the script's folder:

````kscript
import KScript.IO

$prices = ```csv
  fruit,price
  apple,3
  ```
$prices->save('prices')
echo @read('prices.csv', as: text)->starts_with('fruit,price')   // true because .csv was added to the name
````
