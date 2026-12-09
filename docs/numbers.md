# Numbers and maths

## Introduction

KScript has one kind of number. Whole numbers stay exact however big they get, fractions keep their fraction, and every operator works the same in a script, a template and a database query. This page covers the operators, how numbers are written out, and where to find the number methods. Every number method, each with worked examples, is in the [number methods](methods/number.md).

## Maths

Everyday maths has its own symbol, and each works the same in a script, in a template and in a database query. `+` adds, `-` subtracts, `*` multiplies and `/` divides, keeping any fraction. `~/` divides into whole numbers, rounding down. `%` gives the remainder, which keeps the sign of the number on the left, `%%` wraps round like a clock, and `**` raises to a power:

```kscript
$minutes = 135
$hours = $minutes / 60        // 2.25 because / keeps the fraction
$whole = $minutes ~/ 60       // 2 because 60 fits into 135 twice
$left = $minutes % 60         // 15 because 135 - 2 * 60 leaves 15
$behind = -7 % 3              // -1 because % keeps the sign of -7
$area = 4 ** 2                // 16 because 4 * 4 is 16
$kilobyte = 2 ** 10           // 1024 because ten 2s are multiplied
```

Operators bind in this order, tightest first, so `2 + 3 * 4` is 14 because `*` binds before `+`:

| Level | Operators | Grouping |
| - | - | - |
| 1 | `.` `->` `?.` `?->` `( )` `[ ]` | left to right |
| 2 | `**` | right to left: `2 ** 3 ** 2` is `2 ** 9`, 512 |
| 3 | `-x` `+x` | `-2 ** 2` is -4 because `**` binds first, so write `-(2 ** 2)` or `(-2) ** 2` ([KS6023](errors.md#ks6023)) |
| 4 | `*` `/` `~/` `%` `%%` | left to right |
| 5 | `+` `-` | left to right |
| 6 | `..` `..=` `step` | one range per expression |
| 7 | `\|>` | left to right |
| 8 | `<` `<=` `>` `>=` `in` | a chain in one direction: `0 <= $n < 10` |
| 9 | `==` `!=` `===` `!==` | one per comparison: join more with `and` |
| 10 | `not`, `and`, `or`, `??`, `a ? b : c` | |

`%` and `%%` only differ when a sign is negative. The remainder keeps the sign of the left side, like JavaScript and Java. Mod takes the sign of the right side, so it wraps round: an hour before midnight is 23, not -1. Use `%%` for clocks, weekdays and positions in a list that wrap at the end:

```kscript
$hour = 9 - 12                // -3 because 3 hours before 9
$late = $hour % 24            // -3 because % keeps the sign of -3
$clock = $hour %% 24          // 21 because %% wraps back round the clock
$days = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun']
$today = 0                    // 'mon' is at 0
$yesterday = $days[($today - 1) %% 7] // 'sun' because -1 wraps round to the last day
$spare = -15m %% 1h           // 45m because durations wrap the same way
```

`~/` rounds down, not toward zero, so it pairs with `%%`: `($a ~/ $b) * $b + $a %% $b` is always `$a`. It works on durations and money too, and gives a plain number:

```kscript
$balance = -7
$weeks = $balance ~/ 2        // -4 because it rounds down, not toward zero
$rest = $balance %% 2         // 1 because -4 * 2 + 1 is -7
$runtime = 2h10m
$episodes = $runtime ~/ 25m   // 5 because five 25m episodes fit into 2h10m
$spare = $runtime %% 25m      // 5m because 2h10m - 5 * 25m leaves 5m
```

`//` starts a comment, so it can't be whole-number division. `$hours = $minutes // $per_hour` leaves `$minutes` alone, and [KS6022](errors.md#ks6022) points it out with a fix that writes `~/`.

Comparisons that point the same way chain as they do in maths, so a range check reads the way it is said. Each value in the middle is worked out once, and the chain stops at the first comparison that is false:

```kscript
$score = 42
$passed = 0 <= $score < 100   // true because 42 is from 0 up to (not including) 100
$top = 90 <= $score <= 100    // false because 42 is below 90
$falling = 10 > 7 >= 7 > 1    // true because each step goes down or stays the same
```

A chain goes one way. `1 < $n > 0` is an error because it says nothing about how 1 and 0 compare, so write `1 < $n and $n > 0`. `==` and `!=` don't chain either: `$a == $b == $c` would compare true or false with `$c`, so write `$a == $b and $b == $c`. Brackets stop a chain, so `(1 < $n) == true` compares the result. A chain works in a database query too: `Person->where(fn(person) => 18 <= $person.age < 65)` asks for `age >= 18 AND age < 65`. `->between()` is gone, and its error names the chain to write instead.

`..` makes a range that stops before its end, which suits counting from 0 and positions in a list. `..=` takes in the end as well, which suits counting from 1. Hovering either one shows where the range starts and stops:

```kscript
$positions = 0..3             // [0, 1, 2] because .. stops before 3
$places = 1..=3               // [1, 2, 3] because ..= takes in 3
$quarters = 0..=1 step 0.25   // [0, 0.25, 0.5, 0.75, 1] because a step lands on 1
$odd = 1..=10 step 2          // [1, 3, 5, 7, 9] because no step lands on 10
$monday = '2026-11-30'->to_date()
$week = $monday..=$monday + 6d // seven dates because ..= takes in the Sunday
```

Like `..`, a range counts down when its end is below its start, so `3..=1` is `[3, 2, 1]` and `1..=0` is `[1, 0]`. To count up to a value that may be 0, as in `1..($count + 1)`, keep `..`, which gives no values when `$count` is 0.

`^` isn't power in KScript (in JavaScript and Java it is a bitwise operator), so `2 ^ 10` is an error whose fix writes `2 ** 10`.

Bits are worked on with one method, `->bits()`, rather than symbols, because `&` and `|` are so easily mistaken for `and` and `or`. It takes one step at a time, on whole numbers:

```kscript
$read = 4
$write = 2
$permissions = 6              // read and write, because 4 + 2 is 6
$can_read = $permissions->bits(and: $read) == $read // true because 6 has the 4 bit
$with_run = $permissions->bits(or: 1)               // 7 because or: adds the 1 bit
$toggled = $permissions->bits(xor: $write)          // 4 because xor: flips the 2 bit off
$doubled = $permissions->bits(shift: 1)             // 12 because each bit moves one place left
$halved = $permissions->bits(shift: -1)             // 3 because a negative shift moves right
$flipped = $permissions->bits(invert)               // -7 because every bit flips
```

`&`, a single `|`, `<<` and `>>` between two values are errors that name the `->bits()` call to write, and `&` and `|` offer a fix that writes `and` or `or`, which is usually what was meant.

`($hour + 24) % 24` was the old way to wrap a number round. [KS6021](errors.md#ks6021) suggests `$hour %% 24`, which also works for numbers below -24.

`+=`, `-=`, `*=`, `/=`, `~/=`, `%=`, `%%=`, `**=` and `??=` change a variable in place: `$total += 5` is `$total = $total + 5`. Spaces around an operator are up to you, but a space inside one splits it: `2 * * 10` is an error that names `**`, and its quick fix removes the space.

The editor lists the variables after an operator and a space, those of the left side's type first, and hovering an operator shows what it does.

Use `expression as Type` for a checked conversion, for example `$text as int`. The target can also be a declared record, enum or refinement type. [Checked conversions](types.md#checked-conversions-with-as)

## Exact whole numbers

A number is always written in plain digits, never with an exponent: `echo 10 ** 20` prints `100000000000000000000` and `echo 0.1 ** 20` prints `0.00000000000000000001`. Whole numbers are exact at any size: `123456789 * 987654321` is `121932631112635269`, `2 ** 100` is `1267650600228229401496703205376`, and a 20-digit id read from text or JSON keeps every digit. `+`, `-`, `*`, `%`, `**`, `/` (when it divides evenly), `->sum()`, `->product()`, `@gcd`, `@lcm` and `@factorial` all stay exact; a fraction, `@sqrt` and the like work in ordinary floating point. A fraction shows 15 significant digits, so `0.1 + 0.2` prints `0.3`. A whole number can grow to about 30,000 digits before it stops with a Limit error.
