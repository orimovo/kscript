# Grids

## Introduction

A grid is a picture drawn in characters: a map of a garden, a seating plan, a board game. KScript reads one into rows of cells, so `$grid[row][column]` is one cell, and lets you go through it row by row or column by column, and find where things are. To find shapes in a grid, such as squares or a pattern you draw yourself, see [Shapes and masks](shapes.md).

## Pictures in characters: grid

`->grid()` turns lines of characters into rows of single characters, so `$grid[row][column]` is one character. Row 0 is the top line and column 0 the first character:

````kscript
$garden = ```text
#.#
..#
```

$plot = $garden->grid()
// [['#', '.', '#'], ['.', '.', '#']]
echo $plot[0][1]   // '.' because row 0 is '#.#' and column 1 is its second character
echo $plot[1][2]   // '#' because row 1 is '..#' and column 2 is its last character
````

## Going through rows and columns: cells

`->cells()` reads a grid the way you'd read a table. On its own, or with `rows`, it gives every row; with `columns` it gives every column, top to bottom. That is how you loop over a grid in either direction:

````kscript
$garden = ```text
#.#
..#
```

$plot = $garden->grid()

for row in $plot->cells(rows) {
  echo $row->join('')
}
// '#.#' then '..#' because each row is one line of the picture

for column in $plot->cells(columns) {
  echo $column->join('')
}
// '#.' then '..' then '##' because each column reads one character from every line, top to bottom

echo $plot->cells(columns)->map(fn(column) => $column->count_of('#'))
// [1, 0, 2] because only the last column has a # in both rows
````

`row:` picks one row and `column:` one column, each counted from 0, and `-1` is the last. Give both to get the one cell where they meet:

````kscript
$garden = ```text
#.#
..#
```

$plot = $garden->grid()
echo $plot->cells(row: 0)              // ['#', '.', '#'] because row 0 is the top line
echo $plot->cells(column: -1)          // ['#', '#'] because -1 is the last column, and both lines end in #
echo $plot->cells(row: 1, column: 0)   // '.' because row 1 is '..#' and column 0 is its first character
````

Lines can be different lengths, as in a ragged map. A column then skips the rows too short to reach it, so nothing is made up to fill the gap:

````kscript
$steps = ```text
#.#
#
```

echo $steps->grid()->cells(columns)
// [['#', '#'], ['.'], ['#']] because the second line only reaches column 0
````

`->cells()` works on any list of lists, not only a grid: `[[1, 2], [3, 4]]->cells(columns)` is `[[1, 3], [2, 4]]`, which turns rows into columns.

## Finding things in a grid: positions_of

`->positions_of(item)` gives every place an item is in a grid, as points with a `.row` and a `.column`, row by row and left to right. Given a function, it gives the places where the function is true for the cell:

````kscript
$garden = ```text
#.#
..#
```

$trees = $garden->grid()->positions_of('#')
// [{ row: 0, column: 0 }, { row: 0, column: 2 }, { row: 1, column: 2 }] because those are the three #s, top line first

echo $trees->contains({ row: 1, column: 2 })   // true because there is a # at row 1, column 2
echo $trees->contains({ row: 1, column: 0 })   // false because row 1 starts with a .
````

Points work well with `->combinations(2)`, which gives every pair once with the earlier point first. A function with two parameters gets the pair's two points one by one. This counts the squares whose four corners are all trees, even with other trees between the corners:

````kscript
$field = ```text
#.##.
.....
.#...
##.##
```

$trees = $field->grid()->positions_of('#')
echo $trees->combinations(2)->count_of(fn(left, right) {
  // only two trees on the same row can be a square's top corners
  if $left.row != $right.row {
    return false
  }
  // the gap between them is the square's width, so the bottom corners sit that many rows down
  $size = $right.column - $left.column
  return $trees->contains({ row: $left.row + $size, column: $left.column })
    and $trees->contains({ row: $left.row + $size, column: $right.column })
})
// 1 because only the trees at columns 0 and 3 of row 0 have trees 3 rows below both of them
````
