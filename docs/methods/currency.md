# Currencies

A `currency` is a currency code, such as `'GBP'`, `'EUR'` or `'JPY'`. Declaring a value as `currency` checks it is a real ISO 4217 code when it is set, so a typo like `'GPB'` is caught at once. For an amount with its currency, use [money](money.md).

## ->format()

`->format(amount)` writes an amount in this currency, with its symbol and the number of decimal places the currency uses. Use it for prices shown to a person when you have a plain number rather than a money value:

```kscript
$pounds: currency = 'gbp'
echo $pounds->format(1234.5)     // '£1,234.50' because pounds are written with two decimal places
$euros: currency = 'eur'
echo $euros->format(20)          // '€20.00' because euros are written with two decimal places too
```
