# Benchmarks

The same small programs written in KScript, JavaScript (Node), Python, PHP and Go, to see where KScript's runtime stands against them and to check that a change made it faster.

| Name | What it does |
| --- | --- |
| hello | Starts up and prints one line |
| fib | Recursive function calls: `fib(30)`, 1.6 million calls |
| loop | 10 million steps of whole-number maths in a loop |
| strings | Builds a long text with `+=`, splits it and counts the words |
| lists | Adds a million numbers to a list, then filters, maps and sums it |
| maps | Counts 500,000 keys into a map and looks each one up |
| sieve | The sieve of Eratosthenes up to 2 million, with list reads and writes |
| json | Writes 100,000 records as JSON and reads them back |
| files | Writes 200,000 lines to a file, reads them back and adds them up |

Run them with:

```bash
python3 benchmarks/run.py --kscript kscript=$(which kscript)
```

Give `--kscript NAME=PATH` more than once to compare builds. `--only fib,loop` selects workloads. The default compares installed runtimes and shows the best of three launches. `--languages node,python,php` requires those three comparators. Each Go program is compiled before timing.

To reproduce the CPU comparison used in CI:

```bash
python3 benchmarks/run.py --kscript kscript=./path/to/KScriptLean --languages node,python,php \
  --runs 15 --seed 6501 --clean-php --resources --report report.json --json best.json
```

Each timing starts a fresh process and includes startup. Within each workload the runner shuffles all languages once per round using the seed. Every launch must print the expected answer. A missing required runtime, incorrect answer, timeout or failed process makes the command fail. `--report` shows medians on the console and saves the samples in execution order, expected outputs, first-five minimum, full minimum and median, executable and workload hashes, versions and host details. `--json` saves the original best-of-all timing format (seconds). `--clean-php` skips PHP ini files and sets a 512 MiB memory limit.

With `--resources`, the runner repeats the rounds separately for user, system and total CPU time (seconds) and peak resident memory (bytes). Linux uses a small launcher compiled with `cc` so that Python’s own memory footprint does not inflate the measured program’s peak. On Windows peak memory is the process's peak working set. The separate pass keeps resource collection out of the wall timings. Compare runtimes on the same host.

The [Native CPU benchmarks workflow](../.github/workflows/cpu-benchmarks.yml) runs on request and on `perf/measure-*` branches. It measures each release architecture natively on Linux, Windows and macOS, uploads each report, verifies the compiled desktop app and checks KScript's median against Node, Python and PHP on all nine workloads. Every host uses the same pinned language versions.

## Web servers

`web/` serves the same three pages from `kscript serve`, Node's `http` module (one process, and one per core), PHP behind nginx and PHP-FPM with opcache, FastAPI on uvicorn (one worker per core, async handlers, Jinja2 for the page) and Go's `net/http`:

| Page | What it answers |
| --- | --- |
| `/hello` | A short text body |
| `/api/users/42` | A small JSON object built from the path |
| `/page` | An HTML page listing 100 items through the language's usual templates |

```bash
python3 benchmarks/web/run.py --kscript kscript=$(which kscript)
```

It needs `wrk`; PHP needs `php-fpm` and `nginx`; FastAPI needs `pip install fastapi uvicorn uvloop httptools jinja2`. Each server gets a short warm-up, then `wrk` loads each page (`--duration 10`, `--connections 64`) and the table shows requests per second, the middle and 99th-percentile response times, and the memory the server ended on. `wrk` runs on the same machine as the server, so compare servers within one run. Give `--kscript NAME=COMMAND` more than once to compare builds, and add `--no-jit` to the command to serve from the installed kscript rather than the JIT runtime.

The homepage at kscript.orimovo.co.uk and its /benchmarks page show one run of this, with the machine, versions and settings, from [`site/_data/benchmarks.json`](../site/_data/benchmarks.json). When you run it again for the site, use a released kscript and update that file.

## Budgets

`budgets.json` here is different: it is what one call of each built-in cost when it was recorded, and CI fails when a call gets much slower or allocates more. See [Performance budgets](../docs/contributing.md#performance-budgets).
