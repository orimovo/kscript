# Card numbers

A `card` value is a payment card number. Declaring a value as `card` checks the number's length and its check digit (the Luhn check) when it is set, so a mistyped digit is caught at once. It prints with every digit hidden but the last four, so it never ends up whole in a log or a page by accident.

## ->reveal()

`->reveal()` gives the whole number. Only use it to pass the card straight on to a payment provider; never store it or log it, because printing the card itself keeps the number hidden for that reason:

```kscript
$card: card = '4242 4242 4242 4242'
echo $card->reveal()->count()          // 16 because the whole number has 16 digits, the spaces dropped
echo $card->reveal()->ends_with('4242') // true because the last four digits are 4242
```
