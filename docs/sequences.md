# Sequences

## Introduction

Some jobs need more than one item at a time: multiplying a list together, keeping a running total, trying every pair or every order. These methods work on any list, and each one gives a new list back, so they chain with the rest.

## Multiplying: product

`->product(fn?)` multiplies the items, as `->sum()` adds them. Given a function, it multiplies what the function gives for each item. Whole numbers stay exact at any size:

```kscript
echo [2, 3, 4]->product()                              // 24 because 2 * 3 * 4 is 24
$boxes = [{ width: 2, height: 5 }, { width: 3, height: 1 }]
echo $boxes->product(fn(box) => $box.width)            // 6 because 2 * 3 is 6
echo [942, 945, 571]->product()                        // 508298490
```

## Running totals: scan

`->scan(fn(total, item), initial?)` works like `->reduce()` but keeps every total along the way, so you see how the result builds up. Without `initial`, the first item is the first total:

```kscript
$spending = [5, 2, 8, 1]
echo $spending->scan(fn(total, amount) => $total + $amount)
// [5, 7, 15, 16] because 5, then 5 + 2, then 7 + 8, then 15 + 1

echo $spending->scan(fn(total, amount) => $total - $amount, 20)
// [15, 13, 5, 4] because the budget starts at 20 and each amount comes off it
```

## Every pick: combinations

`->combinations(size)` gives every way to pick `size` items from the list when the order of the picked items doesn't matter. Each pick keeps the items in list order, and no item is picked twice in the same pick.

Picking 2 from `['tea', 'milk', 'juice']` works like this: start with `tea` and pair it with each item after it (`milk`, then `juice`), then start with `milk` and pair it with each item after it (`juice`). `juice` has nothing after it, so there is nothing more. `['milk', 'tea']` never appears, because it is the same pick as `['tea', 'milk']`:

```kscript
$drinks = ['tea', 'milk', 'juice']

echo $drinks->combinations(2)
// [['tea', 'milk'], ['tea', 'juice'], ['milk', 'juice']] because 3 drinks give 3 ways to pick 2

echo $drinks->combinations(3)
// [['tea', 'milk', 'juice']] because there is only one way to pick all 3

echo $drinks->combinations(1)
// [['tea'], ['milk'], ['juice']]
```

A common use is checking every pair, for example finding the two prices that add up to a total:

```kscript
$prices = [15, 40, 25, 60]
$pair = $prices->combinations(2)->find(fn(two) => $two->sum() == 65)
// [40, 25] because 15 + 40, 15 + 25 and 15 + 60 aren't 65, but 40 + 25 is
```

A function with one parameter per picked item gets the items one by one, so you can name them instead of reading `$two[0]` and `$two[1]`. This works for any size: picks of 3 fill `fn(first, second, third)`. A function with one parameter still gets the whole pick:

```kscript
$prices = [15, 40, 25, 60]
echo $prices->combinations(2)->count_of(fn(cheaper, dearer) => $cheaper + $dearer > 70)
// 3 because 15 + 60, 40 + 60 and 25 + 60 are over 70, and no other pair is

$sides = [3, 4, 5, 9]
echo $sides->combinations(3)->count_of(fn(shortest, middle, longest) => $shortest ** 2 + $middle ** 2 == $longest ** 2)
// 1 because only 3, 4 and 5 make a right-angled triangle: 9 + 16 is 25

echo $sides->combinations(3)->map(fn(three) => $three->sum())
// [12, 16, 17, 18] because a function with one parameter gets each pick as a list
```

Because the picked items fill the parameters, such a function doesn't get the index as well: with pairs, `fn(first, second)` is the pair's two items.

## Every order: permutations

`->permutations(size?)` gives every ordering, where the order does matter, so `['tea', 'milk']` and `['milk', 'tea']` are both there. Without `size` each ordering uses every item:

```kscript
echo ['tea', 'milk', 'juice']->permutations()
// 6 orderings: [['tea', 'milk', 'juice'], ['tea', 'juice', 'milk'], ['milk', 'tea', 'juice'], ...]
// because there are 3 choices for first, 2 for second and 1 for third, and 3 * 2 * 1 is 6

echo ['tea', 'milk', 'juice']->permutations(2)->count()
// 6 because 3 choices for first and 2 for second
```

Combinations and permutations grow fast (10 items have 3,628,800 orderings), so past a million lists they stop with a Limit error rather than run out of memory.

## Turning round: rotate

`->rotate(by)` moves every item `by` places towards the start, and the ones that fall off the front go on the end. A negative `by` turns the other way:

```kscript
$week = ['mon', 'tue', 'wed', 'thu']
echo $week->rotate(1)   // ['tue', 'wed', 'thu', 'mon'] because mon moves from the front to the end
echo $week->rotate(-1)  // ['thu', 'mon', 'tue', 'wed'] because thu moves from the end to the front
```
