# Shapes and masks

## Introduction

`->shapes()` finds shapes in text, a list, a grid or a 3D list. It knows squares, rectangles, lines and circles, and a mask is a shape you draw yourself, cell by cell, so it can say exactly what every cell must hold. This page starts with the built-in shapes, then shows how to draw a mask and every way a mask can match: symbols, cells that agree, any length, stamping and blanks.

## Finding shapes: shapes

`->shapes()` finds shapes in text, a list, a grid or a 3D list: squares, rectangles, lines and circles that are built in, and masks, which are shapes you draw. Text is read as `->grid()` reads it, one row a line and one cell a character, so there's no need to call `->grid()` first. A grid's cells can hold anything, so for the built-in shapes `of:` says which cells make the shape: a value such as `'#'`, or a regex such as `/[#@]/`. Each match comes back once, as `{ kind, points }`, and each point is a cell `{ row, column, value }`. Other cells may sit between a shape's points:

````kscript
$field = ```text
#.##.
.....
.#...
##.##
```

echo $field->shapes(square, of: '#')->count()
// 1 because the #s at columns 0 and 3 of row 0 have #s 3 rows below both of them
````

Without `rotated`, shapes stand level: squares and rectangles have level sides, and lines run across or down. With `rotated`, they may lean, so a square can be a diamond and a line can run diagonally:

````kscript
$kite = ```text
..#..
.#.#.
..#..
```

echo $kite->shapes(square, of: '#')->count()            // 0 because no four #s make a square with level sides
echo $kite->shapes(square, of: '#', rotated)->count()   // 1 because the four #s make a diamond, a square on its corner
````

Name several shapes to find them all. A match is given once even when it fits more than one: a square is also a rectangle, so it comes back as a square, and `.kind` says which it is:

````kscript
$plot = ```text
@@@.
@..@
@@@@
```

echo $plot->shapes(rectangle, of: '@')->count()                 // 4 because three rectangles share rows 0 and 2, and one shares rows 1 and 2
echo $plot->shapes(square, rectangle, of: '@')->map(.kind)
// ['square', 'rectangle', 'rectangle', 'rectangle'] because the 2 by 2 one is a square, so it isn't a rectangle as well

echo $plot->shapes(line, of: '@', size: 4)->count()             // 1 because only the bottom row has 4 @s in a row
echo $plot->shapes(line, of: '@', size: 3, rotated)->count()    // 4 because rotated lets lines run diagonally too
````

A line needs `size:`, how many points it has. A circle needs `radius:`, and `distance:` says how far is far: `straight` (as the crow flies, the default), `steps` (across and down only, which draws a diamond) or `moves` (diagonals count as one, which draws a square ring):

````kscript
$pond = ```text
.~.
~.~
.~.
```

echo $pond->shapes(circle, of: '~', radius: 1)->count()                   // 1 because the four ~s are each 1 away from the middle
echo $pond->shapes(circle, of: '~', radius: 1, distance: moves)->count()  // 0 because with moves the corners are 1 away too, and they aren't ~
````

`->shapes()` works on a list of points as well, such as `->positions_of()` gives or rows read from a csv. Then every point counts, so there's no `of:`: `$trees->shapes(square, rotated)`.

## Shapes of your own: masks

A mask is a shape you draw. Built-in shapes only know where the points are; a mask says exactly what every cell must hold, gaps included. Declare it as a type that `extends Mask`, and draw it in its `layout`: a text block that pictures the shape, one character a cell (or a regex, for a shape of any length along a row: [regex layouts](#shapes-of-any-length-regex-layouts)). Every character matches a cell that holds the same character. The indentation every line shares isn't part of the picture, so indent it with the code around it.

To find a solid two-by-two block of `#`s, draw it, and pass the mask to `->shapes()` by name:

````kscript
/// Four #s packed into a square.
type Block extends Mask {
  layout: ```text
    ##
    ##
    ```
}

$roof = ```text
###.
###.
...#
```

$blocks = $roof->shapes(Block)                   // the matches, top left first
echo $blocks->count()                            // 2 because the block fits at columns 0-1 and again at columns 1-2
echo $blocks->first().kind                       // 'Block' because a mask's match is named after its type
echo $blocks->first().points->map(.column)       // [0, 1, 0, 1] because the first block covers columns 0 and 1 of rows 0 and 1
````

`symbols` is only for the characters that mean something other than themselves. It maps a character to what it matches: a value (`t: 'taken'`) matches a cell that holds it, a regex (`/[#@]/`) a cell whose text fits, a `fn(cell)` a cell it gives true for, `same` cells that must all hold one value ([below](#cells-that-agree-same)), and `any` a cell that isn't part of the shape. An `any` cell can hold anything, can hang over the edge of the input, and is left out of the match's points. To find four trees at the corners of a three-by-three square, with anything between them:

````kscript
/// Trees at the four corners of a 3x3 square, anything between.
type Corners extends Mask {
  layout: ```text
    #.#
    ...
    #.#
    ```
  symbols: { '.': any }
}

$orchard = ```text
#.#.#
.#...
#.#.#
```

echo $orchard->shapes(Corners)->count()                         // 2 because the corners fit at columns 0-2 and at columns 2-4
echo $orchard->shapes(Corners)->first().points->map(.symbol)
// ['#', '#', '#', '#'] because . is any, so its cells aren't part of the match, even the # in the middle
````

`symbols` earns its place when the cells aren't single characters. A row of seats is a list of words, and a list of values is one row, so the layout needs a letter for each word:

````kscript
/// Two free seats side by side, with a taken seat on each side.
type QuietPair extends Mask {
  layout: ```text
    tfft
    ```
  symbols: { t: 'taken', f: 'free' }
}

$row = ['free', 'taken', 'free', 'free', 'taken', 'taken']
echo $row->shapes(QuietPair)->count()   // 1 because only seats 1 to 4 read taken, free, free, taken
````

`->shapes()` takes one mask or a list of them, and `rotated` turns each every way the input allows: back to front along a row, a quarter, a half and three quarters in a grid, and all 24 ways round in 3D. Matches of several masks come back together, each named by its `.kind`, and masks and built-in shapes can be looked for in one call:

````kscript
/// Three trees in a V, with anything between them.
type Fork extends Mask {
  layout: ```text
    t~t
    ~t~
    ```
  symbols: { t: /[#@]/, '~': any }
}

/// Two trees with a clearing between them.
type Gap extends Mask {
  layout: ```text
    #.#
    ```
}

$wood = ```text
#.@
.#.
#.#
```

echo $wood->shapes(Fork)->count()           // 1 because the V fits only with its point at the bottom
echo $wood->shapes(Fork, rotated)->count()  // 4 because turned a quarter, a half and three quarters, it fits once each way
echo $wood->shapes([Fork, Gap], rotated)->map(.kind)
// ['Fork', 'Fork', 'Fork', 'Fork', 'Gap', 'Gap'] because the bottom row and the left column are each #.#
echo $wood->shapes(Fork)->first().points->map(.symbol)
// ['t', 't', 't'] because ~ is any, so its cells aren't part of the match
````

A mask's symbols can be changed where it's used, as any field can: `Fork(symbols: { t: fn(cell) => $cell != '.', '~': any })` is the same V of anything but `.`.

A blank line in a layout starts the next layer, top layer first, as a blank line does in the text the mask looks through. Every layer has the same number of rows, and each point of a match in 3D has a `layer` too. A 3D list (`$cube[layer][row][column]`) is read the same way:

````kscript
/// A step: one block on the top layer, with two under it on the layer below.
type Step extends Mask {
  layout: ```text
    #.

    ##
    ```
  symbols: { '.': any }
}

$tower = ```text
#..
...

##.
.#.
```

echo $tower->shapes(Step)->count()                        // 1 because the one block on the top layer has a block under it, and another beside that
echo $tower->shapes(Step)->first().points->map(.layer)    // [0, 1, 1] because one point is on the top layer and two are on the layer below
````

A mask with fewer layers or rows than the input slides through all of it: a one-line mask is tried along every row of a grid, and a flat mask in every layer of 3D text or a 3D list. A mask with more is an error that says so, such as "Step has 2 layers, and this is one grid."

`Mask` is a type you can write for a parameter or a field. It takes any type that extends `Mask`, as the type itself (`Block`) or one made from it (`Block(symbols: ...)`), and `Mask[]` takes a list of them:

````kscript
/// Four #s packed into a square.
type Block extends Mask {
  layout: ```text
    ##
    ##
    ```
}

fn count_in(input: string, shape: Mask): int => $input->shapes($shape)->count()
fn count_all(input: string, shapes: Mask[]): int => $input->shapes($shapes)->count()

$roof = ```text
###.
###.
...#
```

echo @count_in($roof, Block)                                 // 2 because Block fits twice in the roof
echo @count_in($roof, Block(symbols: { '#': /[#.]/ }))      // 6 because now a . counts as well, so every 2x2 window fits
echo @count_all($roof, [Block, Block(symbols: { '#': '.' })]) // 2 because no 2x2 of the roof is all .s, so only Block's 2 count
````

## Cells that agree: same

Every symbol so far compares a cell with something fixed. `same` compares cells with each other: every cell drawn with that character must hold one value, whatever it is, and two different `same` characters must hold different values. `same(...)` narrows what that value can be, with a value, a regex or a `fn(cell)`. To find a word that reads the same out and back, such as `oxxo`:

````kscript
/// Two letters, then the same two backwards, like 'abba'.
type Mirror extends Mask {
  layout: ```text
    xyyx
    ```
  symbols: { x: same(/[a-z]/), y: same(/[a-z]/) }
}

echo 'ioxxoj'->shapes(Mirror)->count()                       // 1 because only 'oxxo' reads the same letters out and back
echo 'ioxxoj'->shapes(Mirror)->first().points->map(.value)   // ['o', 'x', 'x', 'o'] because x is o and y is x there
echo 'aaaa'->shapes(Mirror)->count()                         // 0 because x and y are different characters, so they hold different letters
````

## Shapes of any length: regex layouts

A picture is a fixed size. A layout can be a regex instead, which reads the cells along each row, one cell after another, and matches as many as it needs. Each cell is read as its text, and a match must start and end between cells. A regex layout has no `symbols`: name a part with `(?<name>...)`, and each point's `symbol` is the name of the part it fell in:

````kscript
/// A part number: digits side by side, each one named a digit.
type PartNumber extends Mask {
  layout: /(?<digit>\d)+/
}

$schematic = ```text
467..114
...*....
..35.633
```

echo $schematic->shapes(PartNumber)->count()                         // 4 because 467, 114, 35 and 633 are each a run of digits
echo $schematic->shapes(PartNumber)->first().points->map(.column)    // [0, 1, 2] because 467 fills the first three columns of row 0
echo $schematic->shapes(PartNumber)->first().points->map(.symbol)    // ['digit', 'digit', 'digit'] because each cell fell in the digit part
````

With `rotated`, a regex layout reads each row back to front too, and in a grid down and up each column. A list of words is read one word a cell, so `/\d+/` on `['ab', '12', '34']` finds `['12', '34']`.

## Stamping a mask: repeated

With `repeated`, a mask is a cookie cutter: it is stamped from the top left again and again until it covers the whole input, and the copies at the right and bottom edges are cut off. It fits when every copy holds what the first copy holds, cell for cell (`any` cells are free). The match is the first copy, and `copies` says how many were stamped:

````kscript
/// One black and one white tile, and the same two swapped below.
type Checker extends Mask {
  layout: ```text
    #.
    .#
    ```
}

$floor = ```text
#.#.#
.#.#.
#.#.#
```

echo $floor->shapes(Checker, repeated)->count()            // 1 because the whole floor is a checkerboard
echo $floor->shapes(Checker, repeated)->first().copies     // 6 because 2 rows of 3 stamps cover it, the last row and column cut off
echo '#..'->shapes(Checker, repeated)->count()             // 0 because the third cell should be # like the first
````

A regex layout has no fixed size, so with `repeated` it tries the shortest cutter first and gives the shortest that fits: the first `size` cells, stamped along the row, must make the row, and the regex must fit those cells whole. It reads one row, so give it one line at a time:

````kscript
/// A printer's instructions: one or more colours, read along a row.
type Instructions extends Mask {
  layout: /[roygbv]+/
}

$printed = 'rgbrgbrgbr'->shapes(Instructions, repeated)->first()
echo $printed.points->map(.value)->join('')   // 'rgb' because rgb, stamped and cut off, prints rgbrgbrgbr
echo $printed.copies                          // 4 because the fourth rgb is cut off after its r
````

## Cells that fit anything: blank

Input is sometimes damaged or unknown. `blank:` names the cells that fit anything, as a value (`'?'`), a regex or a `fn(cell)`. A blank cell fits every symbol, and with `same` or `repeated` it isn't compared, so the copies fill each other's blanks in: a point's `value` is the filled-in value when another copy knows it. `blank:` goes on the call rather than in the mask, because it describes the input, not the shape:

````kscript
/// A printer's instructions: one or more colours, read along a row.
type Instructions extends Mask {
  layout: /[roygbv]+/
}

$cutter = 'o??v???y'->shapes(Instructions, repeated, blank: '?')->first()
echo $cutter.points->count()                     // 5 because no shorter cutter agrees with every colour that can be read
echo $cutter.points->map(.value)->join('')       // 'o?yv?' because the y comes from the second copy, and two cells are never read
echo '???'->shapes(Instructions, repeated, blank: '?')->first().points->count()   // 1 because a barcode of blanks fits one instruction
````

Built-in shapes take `blank:` too, and `of:` takes a `fn(cell)` as well as a value or a regex, so the three read cells the same way: `$field->shapes(square, of: '#', blank: '?')` counts a `?` as a `#`.

To find a shape among the rows of a list of barcodes, map over the lines:

````kscript
/// A printer's instructions: one or more colours, read along a row.
type Instructions extends Mask {
  layout: /[roygbv]+/
}

$barcodes = ```text
rgbrgbrgbr
?rv
??b?????
```

echo $barcodes->lines()->sum(fn(barcode) => $barcode->shapes(Instructions, repeated, blank: '?')->first().points->count())
// 6 because rgbrgbrgbr needs 3 instructions, ?rv needs 2 (vr) and ??b????? needs 1 (b)
````

## Mistakes the checker catches

A mask holds `layout`, `symbols` and its own methods, written with `:`. The editor and `kscript check` report a mask written wrong, most with a fix: a missing or empty layout, a layout that is all `any`, a tab in the picture, layers of different heights, a symbol that is more than one character or is listed twice, `null` for `any`, `'same'` in quotes for `same`, `symbols` beside a regex layout, `layout =` for `layout:`, `repeated` on a built-in shape, a mask given to `->find_all()` or `->matches()` (which take a regex), and `like:`, which `->shapes()` no longer takes. A symbol the layout doesn't use is a warning ([KS6026](errors.md#ks6026)), and so is one that maps a character to itself ([KS6025](errors.md#ks6025)), since every character already matches itself:

```kscript wrong KS6025
type Block extends Mask {
  layout: ```text
    ##
    ```
  symbols: { '#': '#' }    // the warning: '#' already matches '#'.
}
```

## Masks in the editor

In the editor, a mask is part of the language. `extends ‸` offers `Mask`, and inside a `Mask` type, typing `layout` writes the text block; once it has one, `symbols` comes written out with a character of the layout and `any`. Inside `symbols: { }`, completion offers the layout's characters not yet listed, and after a key's colon `any`, `same`, `same(/…/)`, a value, a regex and a `fn(cell)`. After `layout:` it offers the text block and a regex. The signature helper shows `->shapes(mask, rotated?, repeated?, blank?)` while a mask is written. Hovering a character of the layout says what it matches and how often the layout uses it, and each character is coloured by what it matches: itself or a value like text, a regex like a regex, a `fn` like a function, and `any` dimmed like a comment.
