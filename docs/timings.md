# Timings

## Introduction

When a script, a test run or a page feels slow, `--timings` shows where the time goes. Put it before the script (or anywhere after one of kscript's own commands), and when the command ends, kscript prints how long each step of the run took, which functions and built-ins took the most time, and the slowest single calls. Nothing in the script changes, and when the flag is left out, kscript records nothing at all, so normal runs are as fast as ever.

Here is a script that works out Fibonacci numbers the slow way, by calling itself:

```kscript
// fib.kscript
fn fib(n: int) {
  if $n < 2 {
    return $n
  }
  return @fib($n - 1) + @fib($n - 2)
}

$words = 'the quick brown fox'->split(' ')
$long = $words->filter(fn(word) => $word->count() > 3)
echo @fib(20)
echo $long->join(', ')
```

Run it with `--timings`:

```text
kscript --timings fib.kscript
```

The script prints `6765` and `quick, brown` as usual. Then the timings follow, on stderr, so they never mix with what the script prints:

```text
Timings (71.9 ms in all)
  ┌───────────────┬───────┬─────────┬───────┐
  │ Phase         │ Times │ Time    │ Share │
  ├───────────────┼───────┼─────────┼───────┤
  │ start kscript │     1 │ 42.4 ms │ 59.0% │
  │ native types  │     1 │  296 µs │  0.4% │
  │ packages      │     1 │    5 µs │  0.0% │
  │ read          │     1 │   20 µs │  0.0% │
  │ parse         │     1 │  202 µs │  0.3% │
  │ imports       │     1 │ 3.31 ms │  4.6% │
  │ check         │     1 │  179 µs │  0.2% │
  │ run           │     1 │ 14.2 ms │ 19.7% │
  └───────────────┴───────┴─────────┴───────┘

Most time of their own  (own: not counting the calls they made)
  ┌──────────┬───────────────────┬────────┬─────────┬─────────┬─────────┬─────────┐
  │ Kind     │ Name              │ Calls  │ Total   │ Own     │ Average │ Longest │
  ├──────────┼───────────────────┼────────┼─────────┼─────────┼─────────┼─────────┤
  │ function │ fib fib.kscript:2 │ 21,891 │ 13.0 ms │ 13.0 ms │    1 µs │ 13.0 ms │
  │ method   │ list->filter      │      1 │  306 µs │  170 µs │  306 µs │  306 µs │
  │ lambda   │ fn fib.kscript:10 │      4 │  136 µs │  133 µs │   34 µs │  131 µs │
  │ element  │ echo              │      2 │ 13.2 ms │  102 µs │ 6.59 ms │ 13.1 ms │
  │ element  │ statements        │      2 │  405 µs │   63 µs │  202 µs │  322 µs │
  │ method   │ string->split     │      1 │   36 µs │   36 µs │   36 µs │   36 µs │
  │ method   │ list->join        │      1 │   24 µs │   24 µs │   24 µs │   24 µs │
  │ method   │ string->count     │      4 │    3 µs │    3 µs │    1 µs │    1 µs │
  └──────────┴───────────────────┴────────┴─────────┴─────────┴─────────┴─────────┘

Slowest single calls
  ┌──────────┬───────────────────┬─────────┬─────────┐
  │ Kind     │ Name              │ Time    │ At      │
  ├──────────┼───────────────────┼─────────┼─────────┤
  │ element  │ echo              │ 13.1 ms │ 48.1 ms │
  │ function │ fib fib.kscript:2 │ 13.0 ms │ 48.1 ms │
  │ element  │ statements        │  322 µs │ 47.7 ms │
  │ method   │ list->filter      │  306 µs │ 47.8 ms │
  │ lambda   │ fn fib.kscript:10 │  131 µs │ 47.9 ms │
  │ element  │ statements        │   82 µs │ 47.7 ms │
  │ element  │ echo              │   57 µs │ 61.2 ms │
  │ method   │ string->split     │   36 µs │ 47.7 ms │
  │ method   │ list->join        │   24 µs │ 61.2 ms │
  │ lambda   │ fn fib.kscript:10 │    4 µs │ 48.1 ms │
  └──────────┴───────────────────┴─────────┴─────────┘
```

`fib` ran 21,891 times, and its 13.0 ms is nearly all of the 14.2 ms the script spent running, so `fib` is the place to make faster, not `split` or `filter`. Most of the whole 71.9 ms is `start kscript`, the program itself starting, which a script can't change. These are from KScript 0.65.3 on a 4-core Linux machine; the numbers on yours will differ, and what matters is how they compare.

## Reading the summary

### Phases

Every run goes through the same steps, and the first table shows each one:

| Phase | What it is |
| --- | --- |
| `start kscript` | From starting the `kscript` program to its first line of work: the program starting up and loading itself. |
| `native types` | Setting up the built-in types such as `email`, `url` and `money`, once per run. |
| `packages` | Loading a package the script uses, such as `KScript.Data`, once per package. |
| `read` | Reading a script's file from disk. |
| `parse` | Turning a script's text into its structure. |
| `imports` | Bringing in what the script imports, including reading, parsing and checking each imported script. |
| `check` | Checking the script for mistakes before any of it runs. |
| `run` | Running the script. |
| `analyse`, `lint` | What `kscript check` does to each file: its analysis, then its lint rules. |

`Times` is how many times the step happened: a script that imports two others reads three files. `Share` is the step's part of the whole time. Because `imports` holds the reading, parsing and checking of the scripts it brings in, the shares can add up to more than 100%.

### Calls

The second table lists what took the most time of its own, so the top row is where time was really spent. Each row is one of these kinds:

| Kind | What it counts |
| --- | --- |
| `function` | A function written in KScript, such as `fn fib(n: int)`, with the file and line it was declared on. A type's methods and extension methods count here too. |
| `lambda` | A short function such as `fn(word) => $word->count() > 3`, with where it was written. |
| `method` | A built-in method, such as `string->split` or `list->filter`. |
| `command` | A built-in command, such as `@read_file` or `@max`. |
| `element` | A built-in statement, such as `echo` or `expect`. `statements` is a .kscript file's plain lines of assignments and calls. |
| `test` | One test, in `kscript test`. |
| `file` | One file, in `kscript check`. |
| `request` | One request, in `kscript serve`. |

The columns say:

- `Calls`: how many times it ran.
- `Total`: the time from its start to its end, calls it made included. When a function calls itself, only the outermost call counts, so the time isn't counted twice.
- `Own`: `Total` without the time spent in the calls it made. In the example, `list->filter` took 306 µs in all, but 136 µs of that was the lambda it called, so its own time is 170 µs.
- `Average`: `Total` divided by `Calls`.
- `Longest`: the single slowest run of it.

The first time anything runs, kscript compiles it, so a first call is often much slower than the rest. When something runs many times, look at `Average` as well as `Longest`.

### Slowest single calls

The last table lists the slowest single calls, tests, files or requests, longest first, with when each started (`At`, counted from the start of `kscript`). It finds the one slow call among many fast ones, such as the one request that waited on a database.

## Saving the timings to a file

Give `--timings` a file name and the timings are saved there too. The name picks the format:

```text
kscript --timings timings.json fib.kscript
kscript --timings timings.trace.json fib.kscript
kscript --timings timings.speedscope.json fib.kscript
```

| File name ends in | What it holds | Open it with |
| --- | --- | --- |
| `.trace.json` | Every call, one by one, on a timeline. | [Perfetto](https://ui.perfetto.dev) (drag the file in), or `chrome://tracing` in Chrome. |
| `.speedscope.json` | Every call, one by one, as a flame graph. | [speedscope](https://www.speedscope.app) (drag the file in). |
| any other `.json` | The summary's numbers: every phase, every name with its counts and times, and the 100 slowest calls. | Any JSON tool, or a KScript script. |

The file name may come straight after `--timings`, as above, or after `=`, as in `--timings=timings.json`. The word after `--timings` is taken as the file only when it ends in `.json`, because a script never does. kscript makes the file's folder when it isn't there.

The `.json` file reads like this, with times in milliseconds (`_ms`) and the same names the summary shows. `self_bytes` is the memory a name's calls allocated themselves, leaving out the calls they made:

```json
{
  "version": 1,
  "kscript": "0.65.3",
  "command": "--timings timings.json fib.kscript",
  "started": "2026-12-09T10:19:28.7214846Z",
  "wall_ms": 66.141,
  "phases": [
    { "name": "parse", "count": 1, "total_ms": 0.202, "self_ms": 0.202, "max_ms": 0.202 }
  ],
  "calls": [
    { "kind": "function", "name": "fib", "where": "fib.kscript:2", "count": 21891, "total_ms": 13.046, "self_ms": 13.046, "average_ms": 0, "max_ms": 13.046, "self_bytes": 6863328 }
  ],
  "slowest": [
    { "kind": "function", "name": "fib", "where": "fib.kscript:2", "thread": 2, "start_ms": 48.082, "duration_ms": 13.046 }
  ],
  "dropped_events": 0
}
```

Since it is JSON, a KScript script can read it. This one lists the five names that took the most time of their own:

```kscript
// slowest.kscript: kscript slowest.kscript timings.json
import KScript.IO

$timings = @read($args[0])
for call in $timings.calls->take(5) {
  echo "{$call.name}: {$call.self_ms} ms in {$call.count} calls"
}
```

The trace files keep the first million calls one by one. A run with more still counts every call in the summary and the `.json` file, and the summary says how many calls the trace left out.

## Timing tests, checks and servers

`--timings` works with kscript's own commands as well as with scripts. After a command, it may go anywhere:

```text
kscript test --all --timings tests.trace.json
kscript check --timings
kscript serve --timings serve.trace.json
```

- `kscript test` times each test as a `test`, named as the test runner names it, with its file and line. Its functions and built-ins show up as they would in a script.
- `kscript check` times each file as a `file`, with its `analyse` and `lint` phases.
- `kscript serve` times each request as a `request` named by its method and path, such as `GET /about`. The summary prints when the server stops with Ctrl+C. Requests can overlap, so in a `.trace.json` file they sit on a timeline of their own, named `requests`.

## Things to know

- The timings go to stderr. `kscript --timings app.kscript > out.txt` saves what the script printed and still shows the timings.
- For a script, `--timings` goes before the script's name. After it, `--timings` is one of the script's own arguments (`$args`).
- Timing every call makes the run a little slower than it would otherwise be, so compare runs that were both timed.
- A statement such as `if` or a loop is part of the function it is in: its time is that function's own time.
- Use the numbers to find what to make faster in KScript itself, as well as in your scripts: a slow `parse` or `check` is worth reporting with the `.trace.json` file attached.

```sh
kscript --timings report.kscript > report.txt     # the report goes to report.txt, the timings to the terminal
kscript --timings timings.json report.kscript     # also saves timings.json and timings.trace.json
```
