# Text

## Introduction

Most data starts out as text: a name typed into a form, a line read from a file, the body of an API's answer. This page covers the jobs that come up again and again: changing the case of a name, cutting at a separator, tidying spaces, splitting text into lines and blocks, pulling the numbers out of it and signing it. Every text method, each with worked examples, is in the [string methods](methods/string.md).

## Working with text

Text has helpers for the jobs that come up again and again: changing the case of a name, cutting at a separator, tidying spaces, and signing a payload.

```kscript
echo 'Order Total'->case(snake)           // order_total
echo 'order_total'->case(camel)           // orderTotal
echo 'order total'->case(pascal)          // OrderTotal
echo 'orderTotal'->case(kebab)            // order-total

$email = 'joan@example.com'
echo "{ $email->before('@') } at { $email->after('@') }" // joan at example.com
echo 'archive.tar.gz'->after('.', last)  // gz

echo '  too   many    spaces '->squish()   // too many spaces
$words = 'Hello, world!'->words()       // ['Hello', 'world']
echo '4242424242424242'->mask('*', keep_end: 4)
```

`->before()` and `->after()` cut at the first separator, or the last with `last`, and give the whole text back when the separator isn't there. `->wrap(width: 60)` breaks text between words so it fits a width, such as `@terminal_width()`. `->is_numeric()` is true for text such as `'42'` or `'-3.5'`.

`->contains()`, `->starts_with()`, `->ends_with()`, `->index_of()` (the last match with `last`) and `->replace()` match case exactly. Pass `ignore_case` to match upper and lower case alike:

```kscript
$query = 'TEA'
echo 'Green tea'->contains($query, ignore_case) // true
```

To check a webhook, work out the signature with `->hmac(key)` (SHA-256 by default, or `sha1` or `sha512`) and compare it with `@secure_equals()`, which takes the same time however much of the two matches:

```kscript
$body = '{"id": 1}'
$signature = $body->hmac('whsec_test')
echo @secure_equals($signature, $body->hmac('whsec_test')) // true
```

`->md5()`, `->sha1()`, `->sha256()` and `->sha512()` give hashes in hex. `@escape_regex(text)` escapes what a user typed so a pattern built from it matches only that text.

## Empty and blank text

`is_empty()` means zero characters on a string, zero items on a list, or zero keys on a map. If you used `$text->is_empty()` to accept whitespace-only input, use `$text->is_blank()` to keep that behavior.

| Text | `->is_empty()` | `->is_blank()` |
| --- | --- | --- |
| `''` | `true` | `true` |
| `'   '` | `false` | `true` |
| `'hello'` | `false` | `false` |

## Characters and emoji

On text, `->count()` and positions (in `->slice()`, `->index_of()` and `$text[0]`) count most characters as one place and a character such as an emoji as two. No method cuts such a character in half: `->chars()`, `->first()`, `->last()` and `->reverse()` work with whole characters as a reader sees them, and `->slice()` and `->truncate()` move a cut that would fall inside one back to before it.

## Lines and blocks

`->lines()` gives one text per line. `->blocks()` splits the text at blank lines instead, so each block is a group of lines. A single line break stays inside a block; only an empty line starts a new one:

````kscript
$pantry = ```text
tea
milk

flour
sugar
eggs
```

$shelves = $pantry->blocks()
// ['tea\nmilk', 'flour\nsugar\neggs'] because the blank line after milk starts a second block

$counts = $shelves->map(.lines()->count())
// [2, 3] because the first block has 2 lines and the second has 3
````

`.lines()` in a function's place is short for `fn(block) => $block->lines()`: the method is called on each item, as `.name` reads each item's field. It works wherever a function goes, such as `->filter(.is_empty())` or `->sort(by: .age)`.

## Numbers in text: numbers

`->numbers()` gives every number written in the text, in order, so you don't need a pattern for it. A minus counts as a sign when it sits right before a number with nothing joined to its left, as in `x=-3`; between two numbers, as in `1-3`, it is a dash, so you get `1` and `3`:

```kscript
echo 'move 3 boxes from -1 to 12'->numbers()  // [3, -1, 12] because -1 has a space before its minus
echo 'pages 4-9'->numbers()                   // [4, 9] because the minus joins 4 and 9, so it is a dash
echo 'price 2.50, qty 4'->numbers()           // [2.5, 4]
```
