# Lists and maps

## Introduction

Lists hold items in order and maps hold values by name, and between them they carry most of the data a script works with. This page covers reading fields from every item, comparing lists, counting what's most common, and the callbacks maps share with lists. Every method, each with worked examples, is in the [list methods](methods/list.md) and the [map methods](methods/map.md).

## Copies: each variable has its own list

`=` gives the new variable its own copy of a list or map. Changing the copy leaves the first one as it was, so a list never changes behind your back because something else holds it too:

```kscript
$planned = ['tea', 'milk']
$bought = $planned
$bought[0] = 'coffee'
echo $bought     // ['coffee', 'milk'] because the change was made to $bought
echo $planned    // ['tea', 'milk'] because $planned kept its own list

$settings = { theme: 'light' }
$trial = $settings
$trial.theme = 'dark'
echo $trial.theme      // 'dark'
echo $settings.theme   // 'light' because $trial changed its own copy
```

The same goes for every other way a value moves: a function gets its own copy of each list or map it is given, a value it returns is the caller's own, and a list read out of a record field or another list is a copy too. To pass a change back, return the changed value:

```kscript
fn restock(shelf: map, count: int): map {
  $shelf.units += $count
  return $shelf
}

$shelf = { units: 2 }
$after = @restock($shelf, 3)
echo $after.units    // 5 because restock returned its changed copy
echo $shelf.units    // 2 because the function changed its own copy, not $shelf
$shelf = @restock($shelf, 3)
echo $shelf.units    // 5 because the result was put back into $shelf
```

Copying costs nothing until something changes. `=` and passing a value only share it; the first change through a variable makes that variable's copy, once, and every change after that is made in place. So filling a list with `$rows[$i] = ...` or `$rows += ...` in a loop stays as quick as before, and a list of lists (a grid) copies only the rows that change. [Records](types.md), [graphs](graphs.md) and [sets](sets.md) work the same way.

## Reading a field from each item: pluck

Use `pluck(key)` to read a field from each item in order. Give `pluck` a list of keys to produce one new map per item. Keys can be bare names, quoted strings or variables.

```kscript
$people = [{ name: 'Joan', age: 82 }, { name: 'Sam' }]
$names = $people->pluck(name)          // ['Joan', 'Sam']
$cards = $people->pluck([name, age])   // [{ name: 'Joan', age: 82 }, { name: 'Sam', age: null }]
$labels = $people->pluck(['name'])     // [{ name: 'Joan' }, { name: 'Sam' }]
```

A missing map key gives `null`. Typed records keep their usual field checks. An empty input list gives `[]`, and `pluck([])` gives one empty map per input item. Repeated keys appear once, in the requested order.

## Finding and counting items

On a list, `contains(value)`, `index_of(value)`, `remove(value)` and `count_of(value)` compare with `==`. For example, `[1, '1']->count_of(1)` gives `2`. `unique()` uses strict equality (`===`), so `[1, '1']->unique()` keeps both items.

## Comparing lists

Lists compare as sets with `->difference(other)`, `->intersect(other)` and `->union(other)`. Each keeps the order of the first list, gives every item once and matches items with `==`, or by what `by:` gives for each:

```kscript
$left = [1, 2, 3, 4]->difference([2, 4])            // [1, 3]
$both = ['tea', 'milk']->union(['milk', 'sugar'])   // ['tea', 'milk', 'sugar']
$people = [{ id: 1, name: 'Ada' }, { id: 2, name: 'Bo' }]
$kept = $people->intersect([{ id: 2 }], by: fn(p) => $p.id) // [{ id: 2, name: 'Bo' }]
```

`->count_by(fn)` counts the items for each key, `->take_while(fn)` and `->skip_while(fn)` stop at the first item that fails, `->window(size, step?)` gives overlapping runs, and `->replace_at(index, item)` gives a copy with one item changed:

```kscript
$counts = ['apple', 'avocado', 'banana']->count_by(fn(fruit) => $fruit->first()) // { a: 2, b: 1 }
$pairs = ['mon', 'tue', 'wed', 'thu']->window(2)  // [['mon', 'tue'], ['tue', 'wed'], ['wed', 'thu']]
$fixed = ['tea', 'tae', 'milk']->replace_at(1, 'juice') // ['tea', 'juice', 'milk']
```

## Most and least common: common

`->common(count?, least, by?)` counts how often each item occurs and gives the items back in that order, each once. Without `least` the most common come first; with `least` the rarest do. `count` keeps only that many from the front, and without it you get every distinct item. Items that occur equally often stay in the order they first appear in the list, and each item comes back as it is, so numbers stay numbers:

```kscript
$basket = ['apple', 'pear', 'apple', 'fig', 'fig', 'apple']
// apple occurs 3 times, fig 2 times, pear once.

echo $basket->common()          // ['apple', 'fig', 'pear'] because that is most to least
echo $basket->common(1)         // ['apple'] because it is the 1st most common
echo $basket->common(2)         // ['apple', 'fig'] because those are the top 2
echo $basket->common(1, least)  // ['pear'] because it is the 1st least common
echo $basket->common(least)     // ['pear', 'fig', 'apple'] because that is least to most
```

`by:` decides what counts as the same item. Here `'Tea'` and `'tea'` count together because both lower to `'tea'`, and the one that came first is the one you get back:

```kscript
$drinks = ['Tea', 'milk', 'tea']
echo $drinks->common(1, by: fn(drink) => $drink->lower()) // ['Tea'] because 'Tea' and 'tea' count as one, twice
```

To multiply the three most common numbers together, take them with `->common(3)` and multiply with `->product()`:

```kscript
$readings = [12, 7, 12, 9, 7, 12, 3]
$top = $readings->common(3)   // [12, 7, 9] because 12 occurs 3 times, 7 twice, then 9 comes before 3
echo $top->product()         // 756 because 12 * 7 * 9 is 756
```

## Maps

Maps have the same callbacks as lists, given the value and then the key: `->filter()`, `->reject()`, `->any()`, `->all()`, `->find()` (which gives `{ key, value }`), `->reduce()`, `->sort(by:)` and `->map()`. `->map_keys(fn)` renames each key, given the key and then the value:

```kscript
$stock = { apples: 3, pears: 0, plums: 2 }
$empty = $stock->reject(fn(n) => $n > 0)               // { pears: 0 }
$order = $stock->sort(by: fn(n) => $n, order: desc)->keys()  // ['apples', 'plums', 'pears']
$renamed = { first_name: 'Ada' }->map_keys(fn(key) => $key->case(camel)) // { firstName: 'Ada' }
```

A key in square brackets is worked out when the map is made, so a map can be keyed by a value you only have at run time. This saves making an empty map and setting the key on it:

```kscript
$name = 'ada'
$scores = { [$name]: 3, bob: 2 }     // { ada: 3, bob: 2 } because [$name] is the value of $name
$doubled = { [$name + '-2']: 6 }    // { 'ada-2': 6 } because any expression can be the key
$labels = { "{$name}-2": 6 }         // { 'ada-2': 6 } because a double-quoted key fills in its values
```

A double-quoted key fills in its `{ }` values as any double-quoted text does, so it is worked out when the map is made too. The key is turned into text, as every map key is, and a key that is null stops the script with a `Null` error.

## Splitting a list: split

When you already have a list, `->split(separator)` cuts it into lists wherever the separator item appears, and drops the separator. Give a value to match with `==`, or a check that is true for the separator:

```kscript
$lines = ['tea', 'milk', '', 'juice']

echo $lines->split('')             // [['tea', 'milk'], ['juice']] because '' is the separator
echo $lines->split(.is_empty())    // [['tea', 'milk'], ['juice']] because the check is true for ''
echo [5, 0, 7, 8, 0]->split(0)     // [[5], [7, 8], []] because a separator at the end leaves an empty list after it
```

`->split()` on text cuts the text; `->split()` on a list cuts the list.
