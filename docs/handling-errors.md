# Errors

## Introduction

Things go wrong while a script runs: a file isn't there, a number is divided by zero, someone types their age as `-1`. When that happens KScript stops what it was doing and *throws* an error. An error is a value that says what went wrong: its **type**, such as `FileNotFound` or `Validation`, a **message** in words, where it happened, and any details its type carries.

An error goes back up through the functions that were running until something *catches* it. If nothing does, the script stops and prints it. This guide covers throwing your own errors, catching them, what a caught error holds, declaring error types of your own, and every error type built into KScript, with an example of each.

```kscript try
fn check_age(age: int): int {
  if $age < 0 => throw Validation "Age must be positive, got { $age }"
  return $age
}

try {
  @check_age(-1)
} catch err {
  echo "{ $err.type }: { $err.message }"
}
```

```text
Validation: Age must be positive, got -1
```

Mistakes that KScript can see before a script starts, such as a misspelt name or a missing argument, are reported by `kscript check` and the editor with a code such as `KS5011`. Those are on the [Error codes](errors.md) page. This guide is about the errors that happen while a script runs.

## Throwing an error

`throw` stops the current work with an error. Write the error type, then the message in double quotes, so the message can show values:

```kscript try
fn withdraw(balance: number, amount: number): number {
  if $amount > $balance {
    // Validation because the amount asked for isn't allowed, not because anything broke.
    throw Validation "Cannot take { $amount } from a balance of { $balance }"
  }
  return $balance - $amount
}

echo @withdraw(50, 20) catch => $err.message        // 30 because 20 fits in the balance, so nothing threw
echo @withdraw(50, 80) catch => $err.message        // 'Cannot take 80 from a balance of 50' because 80 is more than 50
```

A message on its own makes a plain `Error`: `throw "The printer is on fire"`. Pick a type that says what kind of problem it is, though, because that is what the code that catches it chooses by. The [built-in types](#the-built-in-error-types) cover most cases, and you may [declare your own](#your-own-error-types).

To give an error more than a message, call the type with named arguments. `message:` is the message, `cause:` is an earlier error that led to this one, and any other name becomes a field of the error:

```kscript try
try {
  throw Validation(message: 'That email is taken', field: 'email')
} catch Validation as err {
  echo $err.field          // 'email' because field: was passed when it was thrown
  echo $err.message        // 'That email is taken'
}
```

A map with a `type`, a `message` and any other fields can be thrown as it is: `throw { type: 'Network', message: 'The server is down', code: 503 }`. In XML, `throw Validation "Invalid age"` is `<throw type="Validation" message="Invalid age" />`, and a made error is `<throw value="Validation(message: 'Invalid age', field: 'age')" />`.

### Throwing only when something is wrong

`throw if` throws only when its condition holds. Its block lists the error's fields, one per line, and they are worked out only when the condition is true:

```kscript try
fn reply_value(reply: map) {
  throw if $reply->has('error') {
    type: 'Network'
    message: "The server said: { $reply.error }"
  }
  return $reply.value
}

echo @reply_value({ value: 'ready' }) catch Network => $err.message     // 'ready' because the reply has no error
echo @reply_value({ error: 'busy' }) catch Network => $err.message      // 'The server said: busy'
```

`guard condition else { ... }` is the other way round: it carries on only when the condition holds, and its block must leave with `return`, `throw`, `break`, `continue` or `exit`. See [Early returns](language.md#early-returns-instead-of-else).

### Throw where a value goes

`throw` is a value as well as a statement, so a `match` arm, the right of `??` or one side of `? :` can stop with an error instead of giving a value. It never gives a value, so it fits wherever any type is expected: a function that returns an `int` can end its `match` with a `throw` arm.

```kscript try
fn press(display: int, button: string): int {
  return match $button {
    '[oct]' => $display * 8
    '[two]' => $display * 2
    // Every other button stops here, with the button in the message.
    _ => throw Validation "No press for { $button } yet"
  }
}

echo @press(4, '[oct]') catch => $err.message      // 32 because [oct] has an arm
echo @press(4, '[mem]') catch => $err.message      // 'No press for [mem] yet' because no arm fits [mem]
```

After `??` a throw runs only when the value on the left is missing, so a lookup that must find something says so in one line:

```kscript try
$prices = { tea: 3, coffee: 4 }

fn price_of(item: string, prices: map): int {
  return $prices[$item] ?? throw NotFound "There is no price for { $item }"
}

echo @price_of('tea', $prices) catch NotFound => 0      // 3 because tea has a price, so the throw never ran
echo @price_of('cake', $prices) catch NotFound => 0     // 0 because cake has no price, so the throw ran
```

The same goes for `? :`, where only the side that is chosen runs: `$count > 0 ? $count : throw Validation "A basket holds at least one item"`.

## Catching errors

`try { } catch { }` runs the `try` block, and if anything in it throws, runs the `catch` block instead of stopping the script. A lower-case name after `catch` holds the error, and catches every type:

```kscript try
$cart = ['tea', 'cake']

try {
  echo $cart[5]->upper()
} catch err {
  echo "Couldn't read the item: { $err.message }"
}
echo 'The script carries on'
```

### Catching one type

Name a type after `catch` to handle only that kind of error, and `as` to keep it. Any other error goes on up, past this `try`. A type also catches every type that extends it, so `catch NotFound` catches a `ModelNotFound`, and `catch IO` catches a `FileNotFound`:

```kscript try
fn load(name: string) {
  if $name == '' => throw Validation "A name is needed"
  throw NotFound "No settings called { $name }"
}

fn try_load(name: string): string {
  try {
    @load($name)
  } catch NotFound as missing {
    return "using defaults ({ $missing.message })"
  } catch Validation | BadRequest as wrong {
    return "fix the name: { $wrong.message }"
  }
  return 'loaded'
}

echo @try_load('dark')      // 'using defaults (No settings called dark)' because NotFound is caught first
echo @try_load('')          // 'fix the name: A name is needed' because the second catch takes Validation
```

Catches are tried in order and the first that fits runs, so put the narrow types before the broad ones. `|` joins types that are handled the same way. `when` adds a test, and a catch whose test is false is passed over: `catch Network as err when $err.status == 503`.

### A fallback in one line

`catch` after a value gives a fallback for when working it out throws. The error is `$err` inside the fallback. Name a type to catch only that type, and `as` to give the error another name:

```kscript try
fn halve(text: string): number => $text->to_int() / 2

echo @halve('10') catch => 0                       // 5 because '10' is a number, so nothing threw
echo @halve('ten') catch Type => 0                 // 0 because 'ten' isn't a number, which is a Type error
echo @halve('ten') catch Type as problem => $problem.type      // 'Type'
```

The fallback covers everything to its left: in `@a() + @b() catch => 0` it covers both calls and the `+`, and in `@a() + (@b() catch => 0)` only `@b()`. A fallback of `null` doesn't hide the error: it goes on up as if there were no `catch`.

### finally

A `finally` block runs after the `try` and any `catch`, whether or not something threw, and even when a `catch` throws again or the function returns. Use it to tidy up:

```kscript try
$steps = []

fn save(steps: list): list {
  try {
    $steps = $steps->push('open the file')
    throw IO "The disk is full"
  } catch IO {
    $steps = $steps->push('report the problem')
  } finally {
    $steps = $steps->push('close the file')
  }
  return $steps
}

echo @save($steps)        // ['open the file', 'report the problem', 'close the file'] because finally runs last, after the catch
```

### Handlers on functions and types

A `catch` can follow a function, or a type, to handle errors for every caller. On a type it covers each of the type's methods. The nearest handler that fits runs first. A value it returns (even `false`, `0` or `''`) is the call's result. A bare `throw`, a `null` return, or reaching the end of the handler passes the error on:

```kscript try
type Directory {
  fallback: string

  fn lookup(key: string): string {
    if !$key->is_blank() => return $key
    if !$this.fallback->is_blank() => return $this.fallback
    throw Validation "A key is required"
  }
} catch Validation as err {
  return $err.message
}

$directory = Directory(fallback: 'guest')
echo $directory->lookup('owner')    // 'owner' because a key was given
echo $directory->lookup('')         // 'guest' because the fallback stands in for a blank key

$empty = Directory(fallback: '')
echo $empty->lookup('')             // 'A key is required' because the type's handler returned the message
```

## What an error holds

A caught error is read like a map, with a dot: `$err.message`. Every error has these fields, whatever its type:

| Field | Type | What it holds |
| --- | --- | --- |
| `type` | `string` | The error type's name, such as `'NotFound'`. |
| `message` | `string` | What went wrong, in words. |
| `line` | `number?` | The line it was thrown on, or `null` when it didn't come from a script. |
| `column` | `number?` | The column it was thrown at, or `null`. |
| `file` | `string?` | The file it was thrown in, or `null`. |
| `status` | `number?` | The HTTP status its type carries, such as `404`, or `null`. A `Network` error's is the response's status. |
| `cause` | `Error?` | The error that led to this one, or `null`. |
| `calls` | `string[]` | The calls it came up through before it was caught, innermost first. |

```kscript try
try {
  throw NotFound "No order 7"
} catch err {
  echo $err.type          // 'NotFound'
  echo $err.message       // 'No order 7'
  echo $err.line          // 2 because the throw is on line 2
  echo $err.status        // 404 because NotFound answers 404 in a web route
  echo $err.cause         // null because nothing led to it
  echo $err.calls         // [] because it was thrown right here, not inside a function
}
```

Some types carry more. A `Shape` error has `problems`, a `ModelNotFound` has `model` and `id`, a `UniqueViolation` has `fields` and `table`. Each type's extra fields are listed with it [below](#the-built-in-error-types), and on the [Error types](/reference/errors) reference page. A field you pass when you throw (`Validation(field: 'email')`) is there too, and an error type you declare has the fields you give it.

The editor knows these fields. After `catch ModelNotFound as err`, typing `$err.` offers `model` and `id` as well as the fields every error has, and hovering one says what it holds.

### The calls it came through

`calls` lists the functions the error left on its way to the `catch`, innermost first, each with where it was called from. It is the same list KScript prints under an error that nothing catches, so it is useful in a log:

```kscript try
fn average(scores: list): number {
  return $scores->sum() / $scores->count()     // fails when a class has no scores
}

fn report(classes: list): list => $classes->map(fn(class) => @average($class))

try {
  @report([[4, 6], []])
} catch Math as err {
  echo $err.type                   // 'Math' because no number divides by zero
  echo $err.calls->count()         // 3 because the error left @average(), the callback and @report()
  echo $err.calls[2]->starts_with('in @report(), called at')      // true because @report() was the outermost call
}
```

Each line reads `in @average(), called at app.kscript:6:62`: the function the error left, then where that function was called from. A callback says what called it: `in fn(class), called by ->map() at app.kscript:6:45`. Recursion is one line with a count, `(12 times)`.

### Checking the type in code

`$err->is(type)` is true when the error is that type or one that extends it, and `$err->chain()` lists its type and every type it extends. They are handy in a `catch err` that takes everything:

```kscript try
try {
  throw FileNotFound "No settings.json"
} catch err {
  echo $err->is(IO)           // true because FileNotFound extends IO
  echo $err->is(Network)      // false because a missing file isn't a network error
  echo $err->chain()          // ['FileNotFound', 'IO', 'Error']
}
```

The error types are values too. `NotFound.status` is `404`, `FileNotFound.extends` is `'IO'`, and `ModelNotFound.fields` lists the fields that type carries, each with its `name`, `type`, `optional` and `description`.

## Throwing it again

A bare `throw` inside a `catch` throws the error it is handling again, unchanged, so the code further up can deal with it. Use it when a catch only needs to note something on the way past:

```kscript try
$notes = []

fn charge(amount: number) {
  throw Network "The bank is not answering a charge of { $amount }"
}

try {
  try {
    @charge(20)
  } catch err {
    $notes = $notes->push("charge failed: { $err.message }")
    throw
  }
} catch Network as err {
  echo $notes                 // ['charge failed: The bank is not answering a charge of 20'] because the inner catch noted it first
  echo $err.type              // 'Network' because the same error was thrown again
}
```

`throw $err` does the same with an error you kept. In a one-line fallback, `catch => throw` passes the error on.

### Wrapping an error

To add what you were doing, throw a new error with the old one as its `cause`. The code that catches it reads the outer message for the summary and `cause` for what went wrong underneath:

```kscript try
fn read_age(text: string): int {
  try {
    return $text->to_int()
  } catch Type as original {
    throw Validation(message: 'Could not save the profile', value: $text, cause: $original)
  }
}

try {
  @read_age('forty')
} catch Validation as err {
  echo $err.message             // 'Could not save the profile'
  echo $err.value               // 'forty' because value: was passed when it was thrown
  echo $err.cause.type          // 'Type' because the first error is kept as the cause
}
```

## Your own error types

Declare an error type with `error`, and say which type it extends. Its fields work as a [`type`](types.md)'s do, and its message can use them:

```kscript try
/// No person has that id.
error PersonNotFound(message: "No person with id { $id }") extends NotFound {
  id: int
}

fn find_person(id: int) {
  throw PersonNotFound(id: $id)
}

try {
  @find_person(42)
} catch PersonNotFound as err {
  echo $err.message        // 'No person with id 42' because the type's message uses its id field
  echo $err.id             // 42
  echo $err.status         // 404 because PersonNotFound extends NotFound
}
```

- **Extending.** `extends NotFound` makes it a kind of `NotFound`: `catch NotFound` catches it, and it takes `NotFound`'s status, `404`. Without `extends`, it extends `Error`. Extend the built-in type that fits best, so code that catches the broad type still catches yours.
- **Fields.** `throw PersonNotFound(id: 42)` passes the fields by name, with `message:` and `cause:` as well. A field without a default must be given, and the editor flags missing and unknown fields. A field can't be named like one every error has (`type`, `message`, `line`, `column`, `file`, `status`, `cause` or `calls`).
- **Status.** `error PaymentFailed(status: 402)` gives a type an HTTP status of its own. A type takes its status, fields and message from the type it extends when it doesn't give its own.
- **Making one without throwing.** `PersonNotFound(id: 42)` gives the error as a value, to return or throw later.
- **Names.** Error type names start with a capital letter, which is how `catch` tells them from the name of the variable, and don't end in `Error`: they are all errors.

### One type per file

Like other types, each error type goes in a file of its own in the project's `errors/` folder, and the scripts that throw or catch it import it. `kscript make error` writes one:

```sh
kscript make error PaymentFailed --status 402 --extends Validation --fields "order: int"   # errors/payment-failed.kscript
```

```kscript
// errors/payment-failed.kscript
/// A payment the bank turned down.
error PaymentFailed(status: 402, message: "Payment for order { $order } failed") extends Validation {
  order: int
}
```

```kscript
import "errors/payment-failed.kscript"

fn pay(order: int) {
  throw PaymentFailed(order: $order)
}
```

## The built-in error types

KScript raises these itself, and you may throw or extend any of them. They form a tree: `catch Error` catches every error, `catch IO` catches `IO` and the three types under it, and so on. The [Error types](/reference/errors) reference page has the whole tree in one table, with each type's status and fields.

| Group | Types |
| --- | --- |
| [Mistakes in a script](#mistakes-in-a-script) | `Syntax`, `Name`, `Null`, `Argument`, `Value`, `Index`, `Const`, `Math`, `Type`, `Shape` |
| [Text in the wrong format](#text-in-the-wrong-format) | `Format`, `Json`, `Yaml` |
| [Files](#files) | `IO`, `FileNotFound`, `Permission`, `Access` |
| [Requests](#requests) | `Network`, `Timeout`, `Http` |
| [For your own code](#for-your-own-code) | `Validation`, `BadRequest`, `Unauthorized`, `Forbidden`, `NotFound`, `Conflict`, `TooManyRequests` |
| [Databases](#databases) | `Query`, `MultipleRecordsFound`, `Connection`, `Migration`, `ModelNotFound`, `UniqueViolation`, `ForeignKeyViolation` |
| [Queues](#queues) | `JobFailed`, `JobTimeout` |
| [Running scripts](#running-scripts) | `Import`, `Config`, `Input`, `Limit`, `Context`, `Platform`, `Cancelled`, `Retired`, `AI`, `UI`, `Reference`, `Assertion`, `Internal` |

### Mistakes in a script

These say the script asked for something that can't be done. Most of them are bugs to fix rather than errors to catch, and the editor warns about many of them before the script runs.

- **`Syntax`**: a script that can't be read, such as a missing `}`. It is usually reported before the script starts, with an [error code](errors.md).
- **`Name`**: a name that doesn't exist: a variable, function, field or method.
- **`Null`**: `null` where a value is needed, such as calling a method on it.
- **`Argument`**: a call with the wrong arguments, such as a name the function doesn't take.
- **`Value`**: a value that isn't allowed there. **`Index`** extends it, for a position outside a list.
- **`Const`**: changing a `const`.
- **`Math`**: a calculation with no answer, such as dividing by zero.
- **`Type`**: a value of the wrong type, such as text where a number is needed. **`Shape`** extends it, for data that doesn't fit a [type](types.md).

```kscript try wrong
fn kind(work: fn): string => $work() catch => $err.type

$names = ['Ada', 'Grace']
const $seats = 3

echo @kind(fn() => $missing + 1)           // 'Name' because there is no $missing
echo @kind(fn() => null->upper())          // 'Null' because null has no ->upper()
echo @kind(fn() => @retry(0, fn(attempt) => $attempt))     // 'Argument' because @retry() tries at least once
echo @kind(fn() { $names[5] = 'Joan' })    // 'Index' because the list has two items
echo @kind(fn() { $seats = 4 })            // 'Const' because $seats can't change
echo @kind(fn() => 10 / 0)                 // 'Math' because nothing divides by zero
echo @kind(fn() => 5 - 'a')                // 'Type' because '-' needs two numbers
```

A `Shape` error lists every problem it found in `problems`, each with its JSON `path`, the `field` and the `message`, so a form or an API can show them all at once:

```kscript try
type Signup {
  name: string
  age: int(min: 13)
}

try {
  echo Signup({ name: 'Ada', age: 9 })
} catch Shape as err {
  echo $err.problems->count()          // 1 because only the age is wrong
  echo $err.problems[0].path           // '$.age'
}
```

| Type | Fields it adds |
| --- | --- |
| `Shape` | `problems`: `{ path: string, field: string?, message: string }[]` |

### Text in the wrong format

- **`Format`**: text that isn't in the format it should be, such as a date.
- **`Json`** and **`Yaml`** extend `Format`, for text that isn't valid JSON or YAML.

```kscript try
echo 'next friday'->to_date() catch Format => $err.type           // 'Format' because that isn't a date KScript reads
echo '{ name: }'->convert(from: json) catch Format => $err.type     // 'Json' because the text isn't valid JSON, and Json extends Format
```

### Files

- **`IO`**: reading or writing a file failed.
- **`FileNotFound`**: a file or folder that isn't there.
- **`Permission`**: a file outside the folder the script may use, or a change to read-only files.
- **`Access`**: the operating system refused to open the file.

All three extend `IO`, so `catch IO` handles any of them:

```kscript try
import KScript.IO

$settings = @read(./settings.json) catch FileNotFound => '{}'
echo $settings          // '{}' because settings.json isn't there yet
```

### Requests

- **`Network`**: a request that failed, or that got an error status back. `status` is the response's status, when there was one.
- **`Timeout`** extends `Network`: a request that took too long. A regular expression that runs for more than a second is stopped with a `Timeout` too.
- **`Http`**: a mistake in a KScript.Http app, or a request to it that failed.

```kscript
import KScript.Net

$rates = { eur: 0.86 }      // yesterday's rates, for when the service is busy

try {
  $rates = @api('https://rates.example.com/today')
} catch Network as err when $err.status == 503 {
  echo 'The rates service is busy, so the rates from yesterday stay'
}
echo $rates.eur
```

### For your own code

These are for your own code to throw, or extend, when the input or the request is wrong. Each has the HTTP status a [web route](#errors-in-web-routes) answers with when nothing catches it:

| Type | Status | Throw it when |
| --- | --- | --- |
| `Validation` | 422 | The input isn't valid. |
| `BadRequest` | 400 | The request can't be handled as it was sent. |
| `Unauthorized` | 401 | The request needs someone to sign in. |
| `Forbidden` | 403 | The signed-in user isn't allowed to do it. |
| `NotFound` | 404 | The thing asked for isn't there. |
| `Conflict` | 409 | The change clashes with how things are now. |
| `TooManyRequests` | 429 | Too many requests in a short time, such as failed sign-ins. |

| Type | Fields it adds |
| --- | --- |
| `Validation` | `field`: `string?`, `problems`: `{ path: string, field: string?, message: string }[]?`, set by KScript.Auth, or by you |
| `TooManyRequests` | `retry_after`: `number?`, the seconds until another try is allowed |

```kscript try
fn rename(user: map, name: string): map {
  if $user.role != 'admin' => throw Forbidden "Only admins can rename people"
  if $name->count() < 2 => throw Validation(message: 'A name needs two letters or more', field: 'name')
  return { name: $name, role: $user.role }
}

$admin = { name: 'Ada', role: 'admin' }
echo @rename($admin, 'A') catch => $err.field ?? $err.message      // 'name' because the new name is too short
echo @rename({ role: 'guest' }, 'Al') catch => $err.type      // 'Forbidden' because only admins may rename, which a web route answers with 403
```

### Databases

[KScript.Data](data.md#errors) raises these:

| Type | Extends | Raised when | Fields it adds |
| --- | --- | --- | --- |
| `Query` | `Error` | The database refused a query, or a condition can't be turned into SQL. | |
| `MultipleRecordsFound` | `Query` | `->sole()` found more than one row. | |
| `Connection` (503) | `Error` | The database can't be reached or opened. | |
| `Migration` | `Error` | A migration can't be read or run, or a `kscript db` command can't go ahead. | |
| `ModelNotFound` (404) | `NotFound` | `->find_or_fail()` or `->first_or_fail()` found nothing. | `model: string`, `id: any` |
| `UniqueViolation` (409) | `Conflict` | A save would give two records the same value in a unique field. | `fields: string[]`, `table: string?` |
| `ForeignKeyViolation` (409) | `Conflict` | A save or delete would leave a record pointing at one that isn't there. | `table: string?` |

```kscript
import KScript.Data

try {
  User->create({ email: 'ada@example.com' })
} catch UniqueViolation as err {
  echo "Already taken: { $err.fields->join(', ') }"     // Already taken: email
}
```

### Queues

[KScript.Queue](queues.md) raises these:

- **`JobFailed`**: a job that used up its tries. Its `cause` is the error the last try threw, and the job's `fn failed(err)` is given it.
- **`JobTimeout`** extends `Timeout`: a job that ran longer than its timeout.

### Running scripts

- **`Import`**: an import that can't be found, or a command from a package that isn't imported.
- **`Config`**: a [setting](projects.md) that is missing or wrong.
- **`Input`**: input that couldn't be read, such as from the keyboard.
- **`Limit`**: a limit was reached, such as too many calls inside each other, or a whole number past 100,000 bits.
- **`Context`**: something used where it doesn't work, such as a `break` outside a loop.
- **`Platform`**: something this operating system can't do.
- **`Cancelled`**: the script was stopped.
- **`Retired`**: a feature KScript no longer has. Its message says what replaced it.
- **`AI`**: a call to a [language model](ai.md) that failed.
- **`UI`**: a [desktop window](desktop.md) that can't be opened.
- **`Reference`**: a [document](documents.md) that refers to a section, figure or source it doesn't have.
- **`Assertion`**: a failed check in a [test](testing.md).
- **`Internal`**: a fault in KScript itself, not in the script. See [When KScript itself fails](#when-kscript-itself-fails).

```kscript try
fn kind(work: fn): string => $work() catch => $err.type

fn forever(n: int): int => @forever($n + 1)

echo @kind(fn() => @forever(1))      // 'Limit' because a function can't call itself without end
echo @kind(fn() => @assert(true))    // 'Import' because @assert() is part of KScript.Test, which isn't imported
```

## Errors in web routes

In a [KScript.Http](http.md#errors-and-status-codes) app, an error that nothing in the route catches becomes the answer. An error with a status answers with it and its message: `NotFound` answers `404`, `Validation` `422`, and your own type the status it declares or inherits. API routes answer in JSON with the error's type and fields. Anything else answers `500`.

```kscript
import KScript.Http
import "errors/person-not-found.kscript"

$people = { 1: { name: 'Ada' } }

fn show(id: int) {
  // GET /api/people/7 answers 404: { "error": "No person with id 7", "status": 404, "type": "PersonNotFound", "id": 7 }
  return $people[$id] ?? throw PersonNotFound(id: $id)
}
```

`@abort(status)` stops the request straight away with a status and an optional message, from a controller, a function it calls, or middleware. It isn't an error, so a `try` doesn't catch it:

```kscript
import KScript.Http

fn destroy(id: int) {
  // The first post is the welcome page, which stays.
  if $id == 1 => @abort(403, message: 'The welcome post stays')
  echo "Deleting post { $id }"
}
```

While you work on a site, a `500` shows the error's message, file and line, and the server's log shows it too. In production (`kscript serve --env production`) a visitor sees only `Something went wrong on our side. Please try again later.`, and the details go to the log. A `TooManyRequests` with a `retry_after` field answers with a `Retry-After` header. [Web pages](web.md#files-errors-and-safety) work the same way.

## Errors in tests

[KScript.Test](testing.md#errors) checks that code fails the way it should. `throws:` passes when working out a value throws that type, or a type that extends it. `expect_error { }` fails unless its block throws: `type:` checks the type, `contains:` the message, and `as:` keeps the error to check its fields:

```kscript
import KScript.Test

fn check_age(age: int): int {
  if $age < 0 => throw Validation "Age must be positive, got { $age }"
  return $age
}

test(name: 'a negative age is refused') {
  expect(@check_age(-1), throws: Validation)
}

test(name: 'the error says which age was wrong') {
  expect_error(type: Validation, contains: 'positive', as: err) {
    @check_age(-1)
  }
  expect($err.message, equals: 'Age must be positive, got -1')
  expect($err.calls->count(), same: 1)
}
```

## Trying again

Some failures go away on their own: a busy database, a network blip, an API that is rate limiting you. `@retry(times, work)` calls `work`, and calls it again each time it throws, up to `times` calls in all. It returns what `work` returns, or throws the last error. `work` is given the attempt, `1` for the first:

```kscript try
fn fetch_rates(attempt: int) {
  if $attempt < 3 => throw Timeout "The rates service is busy"
  return { eur: 0.86 }
}

$rates = @retry(3, @fetch_rates)
echo $rates.eur          // 0.86 because the third try worked
```

`backoff:` waits between calls, such as `backoff: 100ms`. `when:` is given the error and says whether to try again, so a mistake that will never work fails at once: `@retry(5, @charge, when: fn(err) => $err->is(Timeout))`.

To try several ways of reading a value until one works, use [`try each`](language.md#trying-each-in-turn): an item that throws `Validation` or `Shape` passes the value to the next item, and any other error goes on up.

## Errors nothing catches

An error that nothing catches stops the script. KScript prints it with where it happened and its type, then the calls that led there, innermost first, and the script exits with code `3`:

```text
   ERROR  app.kscript:2:26: Math: Division by zero in '$scores->sum() / $scores->count()'.
          in @average(), called at app.kscript:5:62
          in fn(class), called by ->map() at app.kscript:5:45
          in @report(), called at app.kscript:7:6
```

The first line is where it broke. Each line under it is a call the error left, with where that call was made: `@average()` was called by the callback on line 5, which `->map()` called for each class, and `@report()` was called on line 7. A function that calls itself is one line with how many times, such as `(12 times)`.

An error lists the innermost eight calls and counts the rest. To see them all, put `--stack-trace` before the script's path, or set `KSCRIPT_STACK_TRACE=1`, which also works for `kscript serve`, `kscript test` and compiled programs:

```sh
kscript --stack-trace app.kscript              # every call, not just the first eight
KSCRIPT_STACK_TRACE=1 kscript serve            # the same for a site
```

`kscript check` and the editor warn when an error that a function is known to throw can reach the top of a script with nothing to catch it ([KS5016](errors.md#ks5016)). Say what a function throws with `/// @throws Network` in its doc comment, and hovers show it to its callers.

### When KScript itself fails

A failure that comes from the computer rather than the script gets the type that fits, such as `FileNotFound`, `Access` or `Network`. One that KScript didn't expect is an `Internal` error: a bug in KScript, not in your script. It still says where in the script it happened and which built-in failed, such as `->at() failed: an index was past the end of a list.`, and it saves a crash report: a text file in `~/.kscript/crash-reports` (`%LOCALAPPDATA%\kscript\crash-reports` on Windows), which the message names. Please attach it when you [report the bug](https://github.com/orimovo/kscript/issues).

## Error codes

`kscript check` and the editor find many mistakes before a script runs, each with a code: `KS1xxx` for syntax, `KS2xxx` to `KS5xxx` for names, types and calls, and `KS6xxx` for style. The [Error codes](errors.md) page lists each one with an example and how to fix it. A few that come up with errors:

- [KS5011](errors.md#ks5011): an error type in `catch` or `throw` that isn't declared or built in, usually a typo.
- [KS5016](errors.md#ks5016): an error that can escape the script with nothing to catch it.
