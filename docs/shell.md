# The shell and inline code

## Introduction

Not everything needs a file. When you want to try a method, check a sum, or poke at your project's data, you may run KScript straight from the terminal. `kscript -r` runs code you write on the command line, `kscript -` runs code piped in, and `kscript shell` lets you type KScript a line at a time, seeing each value as you go.

```sh
kscript -r 'echo 1 + 2'        # Prints 3.
kscript - < notes.kscript      # Runs the code piped in.
kscript shell                  # Starts the interactive shell.
```

All three run as if the code were a `.kscript` file in the current folder. Imports are found from there, and the project's `kscript.json` gives the code its packages and `$config`, just as it does for a script.

## Running code with -r

Write the code after `-r` (or `--run`), in single quotes. Single quotes stop your terminal's shell from reading `$names` itself, so KScript sees them as written:

```text
kscript -r '$prices = [2.5, 4, 1.25]; echo $prices->sum()'
```

That prints `7.75`. A `;` separates statements on one line, as it does in a file.

Words after the code become `$args`, the same as a script's arguments:

```text
kscript -r 'echo "Hello, {$args[0]}! You are {$args[1]}."' Joan 42
```

That prints `Hello, Joan! You are 42.` because `$args` is `['Joan', '42']`.

A mistake is reported against `inline.kscript`, the name the code runs under, with its line and column. Here `$total =` is missing its value:

```text
kscript -r '$total ='
```

```text
   ERROR  inline.kscript:1:9: Syntax: Expected an expression after '='.
```

The exit code is the one a script would give: `0` when it ran, `3` for a mistake in the code, or the code given to `exit`.

## Piping code in

`kscript -` reads the code from its input until the input ends, then runs it. This is handy when another program writes the code, or when the code is in a file whose name doesn't end in `.kscript`:

```text
echo "echo ['tea', 'cake']->count()" | kscript -
```

That prints `2`. Words after `-` become `$args`, and mistakes are reported against `stdin.kscript`.

## The shell

`kscript shell` starts an interactive shell. Type a line and press Enter: it runs at once, and the next line sees everything it declared. A line that is a value, rather than a statement, prints that value and its type:

```text
KScript 0.65.3 shell. A line that is a value prints it; exit or Ctrl+D leaves.
ks> $prices = [2.5, 4, 1.25]
ks> $prices->sum()
7.75  number
ks> $prices->map(fn(price) => $price * 2)
[5, 8, 2.5]  list
ks> 'kscript'->upper()
'KSCRIPT'  string
```

`$prices = [...]` is a statement, so it prints nothing. `$prices->sum()` is a value, so the shell prints `7.75`, followed by its type, `number`. Text is shown in quotes, so `'KSCRIPT'` can't be mistaken for a number or a name. A value of `null` prints nothing, which keeps calls that only do something quiet.

`echo` prints as it does in a script, without quotes or a type:

```text
ks> echo "{$prices->count()} prices"
3 prices
```

### Blocks over several lines

When a line leaves a `{`, `[` or `(` open, the shell waits for the rest, showing `...` instead of `ks>`. The block runs once it is closed:

```text
ks> fn total(prices: number[], tax: number) {
...   return $prices->sum() * (1 + $tax)
... }
ks> @total($prices, tax: 0.2)
9.3  number
```

A ```` ``` ```` text block waits for its closing ```` ``` ````, and a line ending in `\` waits for the next line too. Write `} else {` on one line, as the formatter does: a block that is closed has already run, so an `else` on a line of its own has no `if` to follow.

### Types stay types

Each line is checked together with the lines before it, before it runs, so the shell catches the same mistakes a script would. A variable declared with a type keeps that type:

```text
ks> $count: int = 1
ks> $count = 'three'
             ^
   ERROR  Type: $count must be an int, but got the string 'three'.
ks> $count
1  number
```

The `^` points at the mistake in the line you typed. A line with a mistake the check finds doesn't run at all, so `$count` is still `1`. A line that fails while it runs keeps whatever it did before the failure.

### Imports and your project

Packages and scripts are imported as they are in a file, and stay imported for the rest of the shell:

```text
ks> import KScript.Math
ks> @sqrt(16)
4  number
ks> import "lib/cart.kscript"
```

Start the shell inside a project and it has the project's packages and settings, so `$config` and the project's models are there to try out. `--env` picks an environment's settings, as it does for `kscript run`:

```text
kscript shell --env staging
```

### Keys

At a terminal, the shell edits lines the way most shells do:

| Key | What it does |
| --- | --- |
| Left, Right, Home, End | Move along the line. Ctrl+A and Ctrl+E also go to its start and end. |
| Up, Down | Go through the lines typed before, in this shell and earlier ones. |
| Tab | Finish a variable or function name. Press it again to list the names that fit. |
| Ctrl+U, Ctrl+K, Ctrl+W | Delete to the start of the line, to its end, or the word before the cursor. |
| Ctrl+C | Drop the line being typed, or stop the line that is running. |
| Ctrl+L | Clear the screen. |
| Ctrl+D | Leave the shell (on an empty line). |

Typing `exit` also leaves, and `exit 2` leaves with exit code 2. The lines you type are kept in a file called `shell_history` in kscript's state folder (`~/.local/state/kscript` on Linux, `~/Library/Application Support/kscript` on macOS, and `%LOCALAPPDATA%\kscript\State` on Windows), so Up finds them again next time.

### Piping lines into the shell

The shell reads piped lines too, without prompts. Each entry runs on its own, values print as they do at the terminal, and a mistake names its line in the input and the shell goes on to the next entry:

```text
printf '$price = 4\n$price * 2\n$nope + 1\n' | kscript shell
```

```text
8  number
   ERROR  line 3:2: Name: $nope is not defined. Declare it with $nope = ....
```

When an entry has failed, the shell's exit code is `3`. Use `kscript -` instead when the piped code is one script that should stop at its first mistake.
