# Lazy sequences

Call `->lazy()` on a list to work through items on demand. Each pass starts from the original list value and runs the functions again. Use `->to_list()` to keep the results.

A `for` loop reads the whole sequence before the first turn so that `$loop.count` is available. Use `->take(5)` before the loop if you only want the first five items.

## ->any()

`->any()` checks whether the sequence has an item. Give it a function to check for a match and stop at the first one.

```kscript
echo [2, 7, 9]->lazy()->any(fn(n) => $n > 5)   // true because 7 is greater than 5
```


## ->combinations()

`->combinations(size)` picks items in their original order, one group at a time. A search can stop after the first match. A search can pass a million picks. Saving them all in a list cannot.

```kscript
$pairs = [2, 3, 4]->lazy()->combinations(2)
echo $pairs->find(fn(a, b) => $a + $b == 6)   // [2, 4] because 2 + 3 falls short
```


## ->count()

`->count()` counts the items the sequence gives. To count only the items that pass a test, filter the sequence first.

```kscript
echo [4, 8, 2]->lazy()->filter(fn(n) => $n < 5)->count()   // 2 because 4 and 2 are below 5
```


## ->eager()

`->eager()` saves the results in a list and forces the next list operation to run in full. Use `->lazy()` on that list to start another sequence without repeating the earlier work.

```kscript
$saved = [1, 2, 3]->lazy()->take(2)->eager()
echo $saved->lazy()->sum()   // 3 because the saved list contains 1 and 2
```


## ->filter()

`->filter(fn(item, index?))` keeps each item for which the function gives true. It tests items in order until you have enough matches.

```kscript
$high = [4, 8, 6, 9]->lazy()->filter(fn(n) => $n > 5)
echo $high->take(2)->to_list()   // [8, 6] because these are the first two matches
```


## ->find()

`->find(fn(item, index?))` stops at the first item that passes the test and gives you that item. If no item passes, the result is `null`.

```kscript
echo [4, 8, 6]->lazy()->find(fn(n) => $n > 5)   // 8 because it is the first number above 5
```


## ->first()

`->first()` asks for just one item and gives `null` if the sequence is empty. After a filter it stops at the first match.

```kscript
echo [3, 6, 9]->lazy()->skip(1)->first()   // 6 because skipping 3 leaves 6 first
```


## ->map()

`->map(fn(item, index?))` runs the function as each item is requested. The optional index starts at zero and counts items reaching this step.

```kscript
$doubled = [3, 6, 9]->lazy()->map(fn(n) => $n * 2)
echo $doubled->first()   // 6 because only 3 needs doubling
```


## ->permutations()

`->permutations(size?)` gives one ordering at a time. Leave out the size to use all items. A search can pass a million picks. Saving them all in a list cannot.

```kscript
echo [1, 2, 3]->lazy()->permutations()->take(2)->to_list()   // [[1, 2, 3], [1, 3, 2]] because the first two orders start with 1
```


## ->skip()

`->skip(count)` leaves out the first items in a sequence. Follow it with a limit to read one page of results at a time.

```kscript
echo [1, 2, 3, 4, 5]->lazy()->skip(2)->take(2)->to_list()   // [3, 4] because page two starts after the first two items
```


## ->sort()

`->sort(compare?, by?, order?)` waits until you read the sequence. It then needs every input item before it can give you the first one.

```kscript
echo [4, 8, 6]->lazy()->sort(order: desc)->first()   // 8 because descending order puts the largest first
```


## ->sum()

`->sum()` adds up the numbers in a sequence, starting at zero. Give it a function to choose the number to add for each item.

```kscript
echo [4, 8, 6]->lazy()->take(2)->sum()   // 12 because only 4 and 8 are included
```


## ->take()

`->take(count)` limits how many items you ask for. Put it after a filter to stop as soon as you have enough matches.

```kscript
echo [3, 6, 9]->lazy()->take(2)->to_list()   // [3, 6] because the sequence stops after two items
```


## ->to_list()

`->to_list()` reads the sequence into a new list. Keep that list to reuse the results without running the functions again.

```kscript
$prices = [3, 6]
$doubled = $prices->lazy()->map(fn(n) => $n * 2)
$saved = $doubled->to_list()
echo $saved      // [6, 12] because both prices were doubled
echo $saved[1]   // 12 because the list keeps the second result
```
