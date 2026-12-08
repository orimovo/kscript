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

## Budgets

`budgets.json` here is different: it is what one call of each built-in cost when it was recorded, and CI fails when a call gets much slower or allocates more. See [Performance budgets](../docs/contributing.md#performance-budgets).
