# Methods on every value

Some methods work on every value, whatever its type: they ask what a value is, give a fallback for an empty one, write it as text, or change its format. They are listed under `any` because that is the type every value has. Each type's own page lists the methods only it has.

## ->convert()

`->convert(from?, to?)` changes a value's format. `from:` reads text written in a format (`json`, `yaml`, `csv`, `markdown` or `latex`) into values, `to:` writes a value in one, and both together turn one format into another. Reading, `as:` checks the data against a type; writing CSV, `headers:` picks the columns; writing JSON, `indented` spreads it over lines. [Converting formats](../convert.md) has the whole story:

```kscript
$order = '{"fruit": "apple", "count": 3}'->convert(from: json)
echo $order.count                                    // 3 because the json text became a map with a count key
echo 'apple: 3'->convert(from: yaml, to: json)       // '{"apple":3}' because the yaml is read, then written as json
echo [{ fruit: 'plum' }]->convert(to: csv)->cells(row: 0)  // { fruit: 'plum' } because the keys make the header line
```

## ->from()

`->from(type:)` reads text written in a format: a shorter way to write `->convert(from: type)` when you only read. It takes the same options, such as `not header` for CSV with no header line and `as:` to check the data against a type:

```kscript
echo 'apple: 3'->from(type: yaml).apple            // 3 because the yaml text is read into a map
echo '[1, 2, 3]'->from(type: json)->sum()          // 6 because the json text is read into a list of numbers
```

## ->is_a()

`->is_a(type)` is true when the value has this type. For text it also checks whether the text would pass as a native type, such as an email address or a uuid, without converting it, which suits checking input before you use it:

```kscript
echo 1h->is_a(duration)                    // true because 1h is a duration
echo 'ada@example.com'->is_a(email)        // true because the text is a valid email address
echo 'not an email'->is_a(email)           // false because there is no @ or domain
```

## ->is_null()

`->is_null()` is true when the value is `null`: a missing field, a setting that isn't set, a search that found nothing. Use `??` to give a fallback for `null` instead of checking first:

```kscript
$person = { name: 'Ada', nickname: null }
echo $person.nickname->is_null()     // true because the nickname is null
echo $person.name->is_null()         // false because Ada is a name
echo $person.nickname ?? 'none'      // 'none' because ?? gives the fallback for null
```

## ->or()

`->or(fallback)` gives the value when it is truthy, and the fallback when it isn't: when it is `null`, `false`, `0`, empty text or an empty list. It differs from `??`, which only steps in for `null`, so `->or()` suits a form field left blank:

```kscript
echo ''->or('nobody')             // 'nobody' because empty text isn't truthy
echo 'Ada'->or('nobody')          // 'Ada' because a name is truthy
echo 0->or(10)                    // 10 because 0 isn't truthy, where 0 ?? 10 would give 0
```

## ->to()

`->to(type:)` writes the value in a format: a shorter way to write `->convert(to: type)` when you only write. `headers:` picks and orders CSV columns, and `indented` spreads JSON over lines for people to read:

```kscript
$basket = [{ fruit: 'apple', count: 3 }]
echo $basket->to(type: json)                      // '[{"fruit":"apple","count":3}]' because the list is written as json
echo $basket->to(type: csv, headers: ['count'])->cells(row: 0)   // { count: 3 } because only the count column was asked for
```

## ->to_string()

`->to_string()` gives the value as text, the same text `echo` prints. Use it to join a number or a date onto other text with `+`, or to call a string method on a value that isn't text:

```kscript
echo 42->to_string() + '!'           // '42!' because the number became text, so + joins them
echo 3.5->to_string()->count()       // 3 because 3.5 written out is three characters
```

## ->type()

`->type()` gives the name of the value's type: `string`, `number`, `bool`, `date`, a record's own type name, a native type's own name, and so on. A list of one type gives that type and `[]`, such as `number[]`; a mixed or empty list gives `any[]`, unless its items are all made from one native type, which it gives instead. Use it in messages and when debugging:

```kscript
echo 'tea'->type()          // 'string' because tea is text
echo [1, 2]->type()         // 'number[]' because every item is a number
echo [1, 'two']->type()     // 'any[]' because the items are of different types
```

A value a [factory](../types.md#factories-one-type-several-kinds) made gives the type the factory picked:

```kscript
type Coin with [string] {
  factory(side) => try each $side |> Heads, Tails
}

type Heads with [Coin] {
  one_of: [heads]
}

type Tails with [Coin] {
  one_of: [tails]
}

echo Coin('heads')->type()                     // 'Heads' because the factory made a Heads
echo (['heads', 'tails'] as Coin[])->type()    // 'Coin[]' because Heads and Tails are both made from Coin
```
