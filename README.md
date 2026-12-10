<p align="center">
  <a href="https://kscript.orimovo.co.uk">
    <img src="site/assets/art/kscript-logo.png" alt="KScript logo" width="128" height="128">
  </a>
</p>

<h1 align="center">KScript</h1>

<p align="center">
  <sub>An open source language by <a href="https://orimovo.co.uk/open-source/"><img src="site/assets/orimovo.png" alt="" width="14" height="14" align="center"> Orimovo</a></sub>
</p>

<p align="center">
  <strong>One readable language for your scripts, your websites and your desktop apps.</strong>
</p>

<p align="center">
  <a href="https://github.com/orimovo/kscript/actions/workflows/ci.yml"><img src="https://github.com/orimovo/kscript/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/orimovo/kscript/releases/latest"><img src="https://img.shields.io/github/v/release/orimovo/kscript?label=release&color=8A50FF" alt="Latest release"></a>
  <a href="https://kscript.orimovo.co.uk/docs/"><img src="https://img.shields.io/badge/docs-kscript.orimovo.co.uk-245CFA" alt="Documentation"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licence-Apache%202.0-2EA44F" alt="Licence: Apache 2.0"></a>
  <img src="https://img.shields.io/badge/platforms-macOS%20%7C%20Windows%20%7C%20Linux-555" alt="macOS, Windows and Linux">
</p>

<p align="center">
  <a href="https://kscript.orimovo.co.uk">Website</a> ·
  <a href="https://kscript.orimovo.co.uk/docs/">Documentation</a> ·
  <a href="#install">Install</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="https://github.com/orimovo/kscript/releases">Releases</a>
</p>

---

KScript is an open source language for scripts, web pages and desktop apps. The same statements, expressions and functions run a terminal script, render a web page, update that page live as people click and type, and draw native desktop windows. It all ships as one small native binary for Windows, macOS and Linux, with no JavaScript to write, no build step, no `node_modules` and no virtual environment.

```kscript
import KScript.Terminal

input(into: name) "What's your name? "
echo "Hello, { $name->trim()->title() }!"
```

```sh
kscript hello.kscript
```

## Highlights

- **Learn it once, use it everywhere.** Scripts, web pages and desktop windows run on the same interpreter, so a function you write for a script works in a page unchanged.
- **Interactive pages, no JavaScript.** Put a `<live>` block in a page and its buttons, inputs and forms run KScript handlers on the server. Only that block is redrawn.
- **Mistakes caught before anything runs.** Unknown names, bad arguments, missing imports and syntax errors are reported before the first line runs, and each error says what to write instead.
- **An editor that understands your code.** Completion, hover docs, rename, go to definition and inlay hints, driven by the same definitions the interpreter uses, so the editor never disagrees with what runs.
- **Batteries included, loaded only when used.** Files, HTTP, databases, sign-in, queues, mail, documents and desktop UI come as packages. A script imports only what it needs.
- **One binary, every OS.** A native program with nothing else to install, which starts in milliseconds. The same script behaves the same on all three platforms.
- **Tools built in.** `kscript make`, `test`, `check`, `fmt`, `serve`, `compile`, `debug` and `docs` all come with the language.

## Install

macOS and Linux:

```sh
curl -fsSL https://raw.githubusercontent.com/orimovo/kscript/master/install.sh | sh
```

Windows (PowerShell):

```powershell
irm https://raw.githubusercontent.com/orimovo/kscript/master/install.ps1 | iex
```

Run `kscript update` at any time to get the latest release. [Installing KScript](docs/install.md) covers manual downloads, pinning a version per project and editor setup.

## Quick start

```sh
kscript make project my-app    # a web app with a layout, a live page, scripts, tests and editor settings
cd my-app
kscript serve                  # run it, then open http://localhost:8080
kscript test                   # run the tests in tests/
kscript ide install            # add the KScript extension to VS Code, Cursor, VSCodium or Windsurf
```

Or save the first example above as `hello.kscript` and run `kscript hello.kscript`. [Getting started](docs/getting-started.md) is a ten-minute tour with examples to run, and [`samples/scripts/`](samples/scripts) and [`Example Sites/team`](Example%20Sites/team) have more to read.

## A quick tour

### Scripts that read like what they do

Find everything over 1 MB in a folder, list it largest first, and offer to move it into an archive:

```kscript
import KScript.IO
import KScript.Terminal

$folder = $args[0] ?? @known_folder(downloads)
$big = @files($folder, pattern: '*', recursive)
  |> filter(fn(f) => $f.size > 1000000)
  |> sort(by: fn(f) => -$f.size)

for f in $big {
  echo "{ @bold($f.name) }  { ($f.size / 1000000)->round(digits: 1) } MB"
} else {
  echo "Nothing over 1 MB in {$folder}."
}

if $big->count() > 0 {
  confirm(into: ok) "Move them to an archive folder?"
  if $ok {
    for f in $big {
      @move($f, @join_path(base: $folder, ['archive', $f.name]))
    }
  }
}
```

You get real values (strings, numbers, lists, maps, dates, files), methods on all of them with `->`, pipes with `|>`, lambdas with `fn(x) => …`, `try`/`catch`, and functions you call like commands.

### Typed data from any API

Declare the shape of the data once, and the response is checked and turned into records your editor knows the fields of. Every mismatch is reported at once, with its JSON path:

```kscript
import KScript.Net

type Repo {
  name: string
  stars: int from stargazers_count
  owner: string from owner.login
}

$repo = @api('https://api.github.com/repos/orimovo/kscript')->check()->convert(from: json, as: Repo)
echo "{$repo.name} by {$repo.owner} has {$repo.stars} stars"
```

### Web pages that react without JavaScript

`kscript serve` turns a folder of `.html` and `.md` files into a website. KScript elements go straight into the HTML, and `<live>` makes a block interactive:

```html
<live id="todos">
  <state name="todos" value="[]" />
  <state name="draft" value="''" />

  <form on-submit="add: $draft, to: $todos, set: $draft, to: ''">
    <input @bind($draft) placeholder="What needs doing?">
    <button>Add</button>
  </form>

  <ul>
    <for each="t" in="$todos"><li>{$t}</li></for>
    <else><li>Nothing yet.</li></else>
  </ul>
  <p>{ $todos->count() } to do</p>
</live>
```

That's a working to-do list. The state travels with the page and is signed so the browser can't change it, so the server keeps nothing between requests. Layouts, components, Markdown pages, dynamic routes like `people/[id].html` and JSON endpoints are all built in, and values are HTML-escaped by default.

### Desktop apps, still just KScript

A `Window { }` block opens a native window on macOS, Windows or Linux. The variables hold the state, the rest is the layout, and the window is redrawn after every handler:

```kscript
import KScript.UI

Window(title: 'Counter', width: 320, height: 200) {
  $count = 0
  Text(size: 32) "{$count}"
  Button(variant: primary, on_click: $count += 1) "Add one"
}
```

```sh
kscript counter.kscript                        # opens the window
kscript compile counter.kscript --target all   # Counter.app, Counter.exe and a Linux program
```

The programs `kscript compile` builds run on computers without kscript installed. [`samples/life-lab`](samples/life-lab) is Conway's Game of Life with one rules script shared by a terminal version, a web page and a desktop app.

### Tests are KScript too

```kscript
test(name: 'greets by name') {
  expect(@greeting('Joan'), equals: 'Hello, Joan!')
}
```

## Packages

Import what you use. If you use something without importing its package, the error and the editor both tell you which import to add, and the editor can add it for you.

```kscript
import KScript.Math as math // then @math.sqrt(2)
import "lib/strings.kscript" // your own functions
```

| Package | What it gives you |
| --- | --- |
| `KScript.Core` | The language itself, always there: variables, loops, `match`, functions, errors, strings, lists, maps, JSON and dates |
| `KScript.Terminal` | Prompts, menus, confirmations, file pickers, colours |
| `KScript.IO` | Files, folders and paths |
| `KScript.Net` | Sends HTTP requests and downloads files |
| `KScript.Http` | Handles incoming requests with routes, controllers and middleware |
| `KScript.Math` | Maths, random numbers and statistics |
| `KScript.Markdown` | Markdown to HTML |
| `KScript.Web` | Renders pages with layouts, components and `<live>` blocks for `kscript serve` |
| `KScript.Test` | Tests for `kscript test` |
| `KScript.UI` | Native desktop windows, which `kscript compile` turns into Mac, Windows and Linux apps |
| `KScript.AI` | Language models: `@llm`, `@chat` and `llm`, with Claude |
| `KScript.Style` | Stylesheets written in KScript: themes from JSON, breakpoints, fluid sizes and colours |
| `KScript.Storage` | Settings, data, caches and logs in the right folders on macOS, Windows and Linux |
| `KScript.Cache` | A memory and file cache with time limits, and ETags and `Cache-Control` for routes |
| `KScript.Data` | Models with relations, a query builder, transactions, safe raw SQL and migrations, on SQLite, Postgres, MySQL and MariaDB |
| `KScript.Auth` | Accounts, passwords, passkeys, sessions, CSRF protection and API tokens |
| `KScript.Run` | Run environments: where and how a project runs, with providers, `kscript env` and `kscript run --plan` |
| `KScript.Search` | Full-text search: searchable models, `@search()` indexes, database/memory/Meilisearch drivers and `kscript search` |
| `KScript.Queue` | Background jobs with retries, failed jobs, chains, and `kscript worker` to run them |
| `KScript.Mail` | Email over SMTP, to the log or to a fake, now or queued |
| `KScript.Document` | Papers, reports, letters and invoices with LaTeX maths, tables and citations, saved as PDF, Word, LaTeX, Markdown or HTML |

To share functions written in KScript itself, install a source library into your project with `kscript lib add <name>`. See [installing source libraries](docs/projects.md#installing-source-libraries).

## Tooling

```sh
kscript make project           # scaffold a project, or answer a few questions
kscript serve --with-docs      # run a site, with the docs and a page about your project next to it
kscript check                  # report problems in every script and page, for CI
kscript fmt                    # tidy every script and page (--check for CI)
kscript debug                  # step through a script, with breakpoints in VS Code
kscript agents                 # AGENTS.md and compact docs for coding agents, made from your code
kscript compile --target all   # programs for macOS, Windows and Linux that run without kscript
kscript docs                   # open the docs in your browser, with examples you can run
```

## Editor support

- **VS Code** (and Cursor, VSCodium, Windsurf): run `kscript ide install`. You get errors as you type, completion that knows the type of every value, hover docs, go to definition, rename, inlay hints, formatting and debugging. See [the extension](editors/vscode/README.md).
- **FlowIDE** runs KScript out of the box, with the same language server and the KScript docs server for its coding agents.
- **Neovim, Helix, Sublime Text and Emacs** work through `kscript lsp`. See [Language server](docs/language-server.md).

## How it compares

| If you'd normally use | KScript gives you |
| --- | --- |
| Bash or PowerShell | One syntax on every OS, real lists and maps instead of string juggling, and errors caught before the script starts |
| Python or Node for small tools | Nothing to set up: no interpreter version, no `pip`, `venv` or `npm install`. One binary runs the script |
| PHP, Jinja or Liquid templates | The same language in templates and scripts, typed values, components, and live updates without writing JavaScript |
| React or Vue for a small interactive page | No bundler, no build, no client state to sync and no API to write. The handler runs where the data is |

**When KScript isn't the right fit (yet):** large applications that need a big library ecosystem, heavy number crunching, or rich client-side interactions that must work offline. KScript is young, and it is aimed at the scripts, internal tools and small sites that usually end up spread across three languages.

## Documentation

Run `kscript docs` to open the full documentation in your browser. It is built into kscript, so it works offline and always matches your version, with a reference for every package, element, command and method, search, and a **Run** box on each example. Every release's docs are also online at [kscript.orimovo.co.uk/docs](https://kscript.orimovo.co.uk/docs/).

| Guide | What it covers |
| --- | --- |
| [Getting started](docs/getting-started.md) | A ten-minute tour, with examples to run |
| [The language](docs/language.md) | Values, expressions, control flow, functions, errors, settings and every package |
| [Web pages and `<live>`](docs/web.md) | `kscript serve`, layouts, components, routing and reactive blocks |
| [Components](docs/components.md) | Component classes, live actions, forms, streaming and navigation |
| [Routes and controllers](docs/http.md) | Route files, JSON APIs, views and middleware |
| [Desktop apps](docs/desktop.md) and [programs](docs/compile.md) | `Window { }`, its elements, and `kscript compile` |
| [Projects and generators](docs/projects.md) | `kscript make project`, `kscript.json` and `kscript make` |
| [Testing](docs/testing.md) and [debugging](docs/debugging.md) | `kscript test`, every check, breakpoints and stepping |
| [Error codes](docs/errors.md) | What each `KS` code means and how to fix it |
| [What changed](docs/upgrading.md) | Every spelling that was renamed or removed, with what to write now |

## Contributing

KScript is open source, and bug reports and ideas are welcome in [GitHub issues](https://github.com/orimovo/kscript/issues). [Working on KScript](docs/contributing.md) covers building from source, how the repository is laid out and how it is tested.

## Licence

KScript is released under the [Apache License 2.0](LICENSE). Copyright © 2026 Orimovo.

---

<p align="center">
  <a href="https://orimovo.co.uk/open-source/"><img src="site/assets/orimovo.png" alt="" width="20" height="20" align="center"></a>&nbsp;
  KScript is made by <a href="https://orimovo.co.uk/open-source/">Orimovo</a>.
</p>
