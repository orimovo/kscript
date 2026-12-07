# Regular expressions

A regex is a pattern for finding text, written between slashes: `/\d+/` matches a run of digits and `/^[a-z]+$/i` a word of letters in any case. Use one when the text you want has a shape rather than fixed words, such as dates, codes or prices. Text methods such as `->find_all()` and `->replace()` take a regex too; the methods below work from the pattern's side and give more detail about each match.

## ->match()

`->match(text)` gives the first match as `{ text, index, groups, captures }`: the matched text, where it starts, the named groups `(?<name>...)` by name, and the numbered groups in a list. It gives `null` when nothing matches, so check before reading its fields:

```kscript
$due = /(?<year>\d{4})-(?<month>\d\d)/->match('Due 2026-11, paid 2026-12')
echo $due.text           // '2026-11' because the first match wins
echo $due.index          // 4 because the match starts after 'Due '
echo $due.groups.month   // '11' because the month group caught the two digits after the dash
```

## ->match_all()

`->match_all(text)` gives every match, in order, each as `{ text, index, groups, captures }`. Use it to pull every number, tag or code out of a piece of text:

```kscript
$pets = /\d+/->match_all('3 cats, 12 dogs')
echo $pets->map(.text)                  // ['3', '12'] because each run of digits is a match
echo $pets->map(.text->to_number())->sum()   // 15 because 3 + 12 is 15
```

## ->replace()

`->replace(text, with)` gives the text with every match replaced. `with` is text, where `$1` is the first group and `${name}` a named one, or a function that gets each match and returns the text to put in its place:

```kscript
$date = /(\d{4})-(\d\d)/
echo $date->replace('2026-11', '$2/$1')                          // '11/2026' because the groups swap places
echo /\d+/->replace('3 cats', fn(found) => $found.text->to_number() * 2)   // '6 cats' because the function doubles each number
```

## ->split()

`->split(text)` cuts the text at every match and gives the pieces between. Use it when the separator varies, such as commas and semicolons with spaces or without:

```kscript
echo /\s*[,;]\s*/->split('tea, coffee;milk ;juice')   // ['tea', 'coffee', 'milk', 'juice'] because any comma or semicolon, with spaces round it, separates
```

## ->test()

`->test(text)` is true when the pattern matches anywhere in the text. Use `^` and `$` to make it match the whole text, which is what a check on a form field usually wants:

```kscript
echo /^[a-z]+$/i->test('Hello')       // true because the i flag lets upper case match too
echo /^[a-z]+$/->test('Hello')        // false because H is upper case
echo /\d/->test('room 12')            // true because there is a digit somewhere
```
