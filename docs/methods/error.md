# Errors

An error is what `catch` gives when something goes wrong: a built-in type such as `NotFound` or `FileNotFound`, or one you declare with `error PersonNotFound extends NotFound`. Its fields hold the details, such as `.message`, `.type` and `.status`. Error types build on each other, so a `FileNotFound` is also an `IO` error. [Errors](../language.md#errors) covers throwing and catching; the methods below ask what kind an error is.

## ->chain()

`->chain()` gives the error's type and every type it extends, nearest first. Use it in logs, or to see why a `catch` for a broader type caught it:

```kscript
error PersonNotFound extends NotFound

try {
  throw PersonNotFound()
} catch err {
  echo $err->chain()      // ['PersonNotFound', 'NotFound', 'Error'] because PersonNotFound extends NotFound, which extends Error
}
```

## ->is()

`->is(type)` is true when the error is that type or one that extends it. Use it inside a `catch` that takes everything, to handle one kind of error and pass the rest on:

```kscript
try {
  throw FileNotFound('No settings.json')
} catch err {
  echo $err->is(IO)           // true because FileNotFound extends IO
  echo $err->is(Network)      // false because a missing file isn't a network error
}
```
