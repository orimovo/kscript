# Locales

A `locale` is a language and region, such as `'en-GB'`, `'fr'` or `'de-DE'`. Declaring a value as `locale` checks it when it is set. Locales decide how numbers, dates and money are written for a reader, and which translation `@t()` uses.

## ->format()

`->format(value)` writes a number or a date the way this locale writes it: its decimal separator, its thousands separator, its order of day and month. Use it to show figures to readers in another country:

```kscript
$german: locale = 'de-DE'
echo $german->format(1234.5)           // '1.234,5' because German uses a point for thousands and a comma for decimals
$british: locale = 'en-GB'
echo $british->format(1234.5)          // '1,234.5' because British English does the opposite
```
