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

Give `--kscript NAME=PATH` more than once to compare builds (a release and a build of your branch, say). `--only fib,loop` runs some of them, `--runs 5` takes the best of five runs, and `--json results.json` saves the times. Node, PHP and Go are used when they are installed; each Go program is built before it is timed, so its time leaves out the build. The runner checks that every language printed the same answer, so a faster run that gives a wrong one is reported.

Each time is the whole process, from start to exit, so it includes starting up.

## Sequence benchmarks

The default run keeps the nine workloads above. Select the sequence workloads explicitly with a build that supports `->lazy()`.

```bash
python3 benchmarks/run.py --kscript current="$(which kscript)" --only early,pipeline,combinations,permutations --runs 5
```

| Name | What it does | Expected output |
| --- | --- | --- |
| early | Builds a million numbers starting at zero, doubles the first five above 10 and sums them | `130` |
| pipeline | Builds the same input, triples every even number and sums all the results | `749998500000` |
| combinations | Searches 1,124,250 unordered pairs from 1,500 numbers for the last pair | `1498 1499` |
| permutations | Searches 1,124,760 ordered triples from 105 numbers for the last triple | `104 103 102` |

All four times include building the input list. The first two use explicit lazy evaluation in KScript. The two searches use `->find()` directly on generated picks. Each search visits every candidate, so stopping after the first few items cannot hide the cost of a full scan.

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
