# Random generators

A random generator gives random-looking numbers that come out the same every time for the same seed: on every machine and in every KScript version. That makes things built from it repeatable, such as a puzzle made for one player, a shuffled quiz that a teacher can rebuild, or a test's sample data. `@random_generator(seed)` from `KScript.Math` makes one; the seed is hex text of at least 16 bytes, and a hash of something, such as `'player-7'->hmac($secret)`, makes a good one. For numbers that should differ every run, use `@random()` instead. [Numbers](../numbers.md) has the rest of the maths commands.

Each call moves the generator on, so the second `->int()` differs from the first, but a new generator with the same seed gives the same run again.

## ->float()

`->float()` gives a fraction from 0 up to, but not including, 1. It is the building block for chances: `$rng->float() < 0.3` is true three times in ten, which suits something like a 30% chance of rain in a game's weather:

```kscript
import KScript.Math

$rng = @random_generator('000102030405060708090a0b0c0d0e0f')
$chance = $rng->float()
echo $chance->round(3)        // 0.396 because this seed's first fraction is always 0.395856...
echo $chance < 1              // true because a fraction never reaches 1
```

## ->int()

`->int(low, high)` gives a whole number from `low` to `high`, both included. Rolling a die is `->int(1, 6)`; picking a position in a list is `->int(0, $list->count() - 1)`, though [`->pick()`](#-pick) does that for you:

```kscript
import KScript.Math

$dice = @random_generator('000102030405060708090a0b0c0d0e0f')
echo $dice->int(1, 6)         // 3 because this seed's first roll is always a 3
$again = @random_generator('000102030405060708090a0b0c0d0e0f')
echo $again->int(1, 6)        // 3 because the same seed gives the same rolls
```

## ->next()

`->next()` gives the generator's next raw number: a whole number from 0 to 4294967295. The other methods are built on it; use it yourself when you need a big random id or want to work out your own range:

```kscript
import KScript.Math

$rng = @random_generator('000102030405060708090a0b0c0d0e0f')
$number = $rng->next()
echo $number                  // 1700192633 because the seed decides every number in turn
echo $number <= 4294967295    // true because next never goes past the largest 32-bit number
```

## ->pick()

`->pick(list)` gives one item of a list, each as likely as the others. Use it to choose a daily word, a colour for a new avatar, or who goes first:

```kscript
import KScript.Math

$rng = @random_generator('000102030405060708090a0b0c0d0e0f')
echo $rng->pick(['red', 'green', 'blue'])     // 'green' because this seed's first pick lands on the second item
```

## ->shuffle()

`->shuffle(list)` gives a copy of a list in a random order, with every order as likely, and leaves the list itself alone. It suits dealing cards or putting quiz questions in an order that can be rebuilt later from the same seed:

```kscript
import KScript.Math

$questions = ['capitals', 'rivers', 'flags', 'mountains']
$rng = @random_generator('000102030405060708090a0b0c0d0e0f')
echo $rng->shuffle($questions)        // ['capitals', 'mountains', 'flags', 'rivers'] because the seed decides the order
echo $questions                       // ['capitals', 'rivers', 'flags', 'mountains'] because shuffle gives a copy
```
