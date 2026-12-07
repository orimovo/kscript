# Lists of money

A `money[]` is a list of amounts, such as the lines of an invoice or the parts `->split()` gives. It has every list method, and adds `->total()`, which adds the amounts up as money rather than as plain numbers.

## ->total()

`->total()` adds the amounts in list order and gives the total as money, in the first amount's currency. Amounts in other currencies are converted with the same exchange rates `+` uses, and every amount stays exact to the penny. An empty list gives `null`, because there is no currency to give the total in:

```kscript
$lines: money[] = ['GBP 9.50', 'GBP 0.50', 'GBP 2.25']
echo $lines->total()              // 'GBP 12.25' because 9.50 + 0.50 + 2.25 is 12.25
$none: money[] = []
echo $none->total()               // null because an empty list has no currency
```
