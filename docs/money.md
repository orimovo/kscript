# Money

## Introduction

Money is an amount and a currency together, such as `£12.50` or `12.50 EUR`. Keeping the two together means a price can't be added to a price in another currency by mistake, and amounts are kept exactly, never as a floating-point fraction, so a total never comes out a penny short.

| Type | What it holds | Tidied | Methods |
| --- | --- | --- | --- |
| `iban` | A bank account number, checked with its mod-97 digits. | Capitals without spaces. | `.country`, `->formatted()`, `.bban` |
| `card` | A payment card number, checked with the Luhn digit. Like a password, it prints masked: `•••• 4242`, in logs and JSON too. | Spaces and dashes are dropped. | `.last4`, `.brand`, `->reveal()` |
| `money` | An amount in a currency: `GBP 9.50`, `9.50 GBP`, `£9.50`, `$12` (USD), `€3.50`, `¥1200` (JPY). The decimal point is always `.`. | The code, a space and the currency's decimal places: `£9.5` is `GBP 9.50`. | `.amount`, `.currency`, `->format(locale?)`, `->add(other, rate?)`, `->subtract(other, rate?)`, `->split(parts)`, `->allocate(ratios)` |

A compact amount such as `GBP1.0` is a money literal. Use an uppercase ISO currency code followed immediately by an amount. It works in assignments, lists and function arguments. For a negative amount, write `-GBP1.0`. An explicitly typed variable also accepts text such as `$price: money = 'GBP 1.00'`.

Addition returns the left amount's currency. To add euros to pounds, supply the number of pounds per euro. You can set the rate once for the running host.

```kscript
@set_exchange_rate(from: 'EUR', to: 'GBP', rate: 0.80)
$price = GBP1.00
$extra = EUR0.75
echo $price + $extra                  // GBP 1.60
echo $price->add($extra, rate: 0.92)  // GBP 1.69
```

To share rates across fresh runs, put them under `money.exchange_rates` in the `config` section of `kscript.json`. The outer key names the incoming currency and the inner key names the receiving currency.

```json
{
  "config": {
    "money": { "exchange_rates": { "EUR": { "GBP": 0.80 } } }
  }
}
```

You can also attach a quote to a particular balance with `$price: money(rates: { EUR: 0.85 }) = GBP1.00`. For each addition, KScript uses the first available rate in this order.

1. An explicit `rate:` in `->add()`, for one call.
2. The receiving value's `money(rates: ...)` table.
3. A rate registered with `@set_exchange_rate()` for this run.
4. The project's `$config.money.exchange_rates` setting.

`+`, `+=`, `->add()`, `->subtract()` and `money[]->total()` use the same rule. A list accumulates in its first amount's currency. Each incoming amount rounds to the receiving currency's smallest unit before addition, with ties rounded away from zero. A missing direction raises `Type`, even when the reverse or an indirect pair exists. Subtraction, comparison and division between two money amounts still require the same currency.
