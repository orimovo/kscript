# Functions

A function is a value: `fn(width, height) => $width * $height` can be kept in a variable, put in a list or passed to a method such as `->map()`. A function declared with `fn name(...)` at the top of a script is called with `@name(...)`; one kept in a variable is called with `->call()`.

## ->call()

`->call(arguments...)` calls the function with these arguments and gives what it returns. Use it for a function kept in a variable or a map, such as a handler picked by name:

```kscript
$area = fn(width, height) => $width * $height
echo $area->call(6, 7)                         // 42 because width is 6 and height is 7
$greet = { formal: fn(name) => "Good day, { $name }", casual: fn(name) => "Hi { $name }" }
echo $greet.casual->call('Ada')                // 'Hi Ada' because the casual function was picked
```

Piped in, the function needs brackets, `(fn(name) => 'Hello ' + $name) |> call('Ada')`, or the pipe becomes part of its body.
