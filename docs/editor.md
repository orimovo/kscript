# The editor

## Introduction

The KScript extension for VS Code (and Cursor, VSCodium and Windsurf) checks your scripts as you type, suggests what can come next, explains what is under the mouse, and runs, tests and debugs a script from the line you are on. It uses the same checker as `kscript check`, so what the editor underlines is what CI reports.

Install it with `kscript ide install`, as [Install and editors](install.md#editor-support) shows. Everything on this page works offline: the docs, the checks and the suggestions all come from your installed `kscript`.

## Problems as you type

Each problem is underlined where it is, with its [error code](errors.md) and a message that says what to write instead. Errors stop the script from running; warnings are style rules a [standard](standards.md) can turn up or down. Click the code in the message to open its entry on the error page.

```kscript wrong KS4001
$name = 'Joan'
echo "Hello { $nme }"     // underlined: $nme is not defined. Did you mean $name?
```

Most problems come with a quick fix. Put the caret on the underline and press `Cmd+.` (`Ctrl+.` on Windows and Linux) to see them: here, **Change to $name**. `kscript check --fix` applies the fixes that are always safe to a whole project.

The **Problems** panel lists what is wrong in the files you have open. Turn on `kscript.problems.workspace` to list every KScript file in the project, as `kscript check` would.

## Suggestions

Suggestions open as you type and only offer what fits where the caret is:

- After `$`, the variables in scope.
- After `@`, the functions and commands you can call, including your own.
- After `->` and `.`, the methods and fields of that value. The editor works out each value's type as it goes, so `$person.` offers the fields of a `Person`, and `$names->` offers list methods.
- Inside brackets, the arguments the call still takes, and inside an argument, the values it accepts, such as the words of an enum or the columns of a model.

```kscript
type Person {
  name: string
  age: int
}

$person = Person(name: 'Joan', age: 82)
echo $person.name           // typing $person. offers name and age
echo $person.name->upper()  // typing ->, after .name, offers text methods such as upper
```

When you pick a function, its signature shows above the caret as you fill in the arguments, with the one you are on in bold.

## Hovers and the docs popup

Hover over a name to see what it is: a variable's type, a function's signature and doc comment, or a built-in's description. Grey hints after a name show types you didn't write, such as what a function returns.

`Cmd+click` (`Ctrl+click`) on a built-in, such as `echo`, `@now` or `->count`, shows its docs in a popup at the word, with its signature and examples. **Open full page** opens the page in a tab, where every example can be run. The **KScript** icon in the activity bar opens the **Docs** pane, which searches all the docs.

`Cmd+click` on one of your own names goes to where it is declared, as **Go to Definition** does.

## Finding and renaming

- **Go to Definition** (`F12`) jumps to where a variable, function, type or import is declared, in this file or another.
- **Find All References** (`Shift+F12`) lists every use, across the project. Above each function, a lens shows how many times it is used; click it to see them.
- **Rename Symbol** (`F2`) renames a variable, function, parameter, field or type everywhere it is used. Renaming a file in the explorer updates the imports that name it.
- **Go to Symbol** (`Cmd+Shift+O`) lists the functions, types and blocks of the file, and `Cmd+T` searches them across the project.

## Running, testing and debugging

Lenses above the code run it from where you are:

- **Run** above a script runs it in the terminal, and so does `Ctrl+F5`.
- **Debug** above a script, or `F5`, runs it under the debugger, which stops at breakpoints and shows every variable. See [Debugging](debugging.md).
- **Run test** above each test in a `.test.kscript` file runs just that test, and the Testing panel lists every test in the project. See [Testing](testing.md).

```kscript
fn total(prices: number[]): number => $prices->sum()

echo @total([3, 4.5])    // 7.5, the Run lens above the script prints it
```

Turn the lenses off with `kscript.codeLens.enabled`.

## Formatting

**Format Document** (`Shift+Alt+F`) lays a script out the way `kscript fmt` does: spacing, indentation and lines wrapped at 80 characters. Turn on VS Code's **Format On Save** to do it every time you save. [Formatting](formatting.md) covers the rules and how a project changes them.

## Commands

Every command is in the Command Palette (`Cmd+Shift+P`) under **KScript**:

| Command | What it does |
| --- | --- |
| New Script, New Project… | Make a script, or a project with its `kscript.json` and folders |
| Run Script, Run Project, Serve Site | Run the open script, the project's `main.kscript`, or `kscript serve` |
| Debug Script | Run the open script under the debugger |
| Run Tests, Run Tests in This File | Run the project's tests, or the open file's |
| Check This File, Check Project | Run `kscript check` and list what it finds |
| Format Project | Run `kscript fmt` on every file |
| Search Docs, Open Docs | Search the docs in the Docs pane, or open them in a browser |
| Restart Language Server, Show Language Server Output | For when something looks stuck |

[VS Code commands and settings](/reference/editor) lists every setting too.

## Other editors

Neovim, Helix, Sublime Text, Emacs and any other editor with LSP support get the same checks, suggestions, hovers and renames. `kscript ide config neovim` prints the settings to add. Run lenses, the docs popup and the debugger are VS Code's own, so other editors use `kscript run`, `kscript test` and `kscript debug` from a terminal.
