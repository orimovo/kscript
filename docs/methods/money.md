# Money

Money is an amount and a currency together, such as `GBP 12.50`. A money value is read from text such as `'GBP 12.50'` or `'£12.50'` when a variable or field is declared `money`, and it keeps every penny exactly: sums never come out a fraction of a penny out, and two currencies are never added by mistake. Its fields are `.amount` and `.currency`.

`+` and `-` work on two amounts in the same currency, and `*` and `/` multiply and divide by a number. The methods below add amounts in another currency, share an amount out exactly and write it for a reader. The [Money](../money.md) guide covers exchange rates and how amounts are rounded.

## ->add()

`->add(other, rate?)` adds another amount and gives the answer in this amount's currency. An amount in the same currency adds as `+` does. A foreign amount is converted first: `rate:` says how many units of this currency one unit of the other is worth, and without it the exchange rates you set with `@set_exchange_rate()` or the project's `money.exchange_rates` are used:

```kscript
$price: money = 'GBP 10.00'
$postage: money = 'GBP 2.50'
$euros: money = 'EUR 5.00'
echo $price->add($postage)              // 'GBP 12.50' because both are pounds
echo $price->add($euros, rate: 0.8)     // 'GBP 14.00' because 5 euros at 0.8 is 4 pounds
```

## ->allocate()

`->allocate(ratios)` shares the amount out by the ratios given, in parts that add up to it exactly. A penny that can't be shared evenly still goes to one of the parts, so nothing is lost. Use it to split a bill by shares, or a payment between partners:

```kscript
$bill: money = 'GBP 10.00'
echo $bill->allocate([1, 1, 2])   // ['GBP 2.50', 'GBP 2.50', 'GBP 5.00'] because the third share is twice the others
echo $bill->allocate([1, 1, 1])   // ['GBP 3.34', 'GBP 3.33', 'GBP 3.33'] because the spare penny goes to the first part
```

## ->format()

`->format(locale?)` writes the amount the way a reader in that locale expects: the right symbol, on the right side, with the right separators. Without a locale it uses the current one. Use it for anything a person reads; the plain value (`GBP 10.00`) is for storing and logs:

```kscript
$price: money = 'GBP 1234.50'
echo $price->format('en-GB')   // '£1,234.50' because British English puts £ first and a comma in the thousands
echo $price->format('de')      // '1.234,50 £' because German puts the symbol last and swaps the comma and the point
```

## ->split()

`->split(parts)` shares the amount into that many equal parts that add up to it exactly. When it doesn't divide evenly, the first parts get a penny more. Use it to split a bill between friends or a price into monthly payments:

```kscript
$bill: money = 'GBP 10.00'
echo $bill->split(3)            // ['GBP 3.34', 'GBP 3.33', 'GBP 3.33'] because 10 pounds doesn't divide by 3, so the first part takes the spare penny
echo $bill->split(4)            // ['GBP 2.50', 'GBP 2.50', 'GBP 2.50', 'GBP 2.50'] because 10 pounds divides evenly by 4
```

## ->subtract()

`->subtract(other, rate?)` takes another amount away and gives the answer in this amount's currency, converting a foreign amount the same way [`->add()`](#-add) does. Use it for fees, refunds and discounts:

```kscript
$paid: money = 'GBP 10.00'
$fee: money = 'GBP 0.50'
echo $paid->subtract($fee)                           // 'GBP 9.50' because the 50p fee comes off
echo $paid->subtract('USD 2.00' as money, rate: 0.75)   // 'GBP 8.50' because 2 dollars at 0.75 is 1.50 pounds
```
