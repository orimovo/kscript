#!/usr/bin/env python3
"""Says how many machines a test run needs, and writes the GitHub Actions matrix for them.

Each machine sets itself up first (Linux about 20 seconds; Windows and macOS about 2.5 minutes, as they build too), so
a run gets enough machines for each to have about --target seconds of tests, no more. The time a machine takes is
estimated from the test weights (.github/test-weights*.json, seconds a run per test class; TestShards in
KScript.Tests/TimeLimitFramework.cs splits by the same): KScript.Language.Tests runs its classes side by side (about
three at once on a 4-core runner), KScript.Tests one test at a time, and the two assemblies run at once, so a machine
takes about the longer of the two.

    plan-shards.py <system> [--target S] [--max N] [--classes A,B,...] [--print-matrix]

<system> is linux, windows or macos. --classes limits the estimate to those test classes (a pull request's affected
tests; a name without a namespace matches by its last part). Prints the shard list, as JSON, and writes `count`,
`shards` (["1/3", "2/3", "3/3"]) and `matrix` (an include list for the system's own build-and-test jobs) to
$GITHUB_OUTPUT when that is set. With --print-matrix it prints the matrix. Train jobs also export the selected weights.
"""
import argparse
import json
import math
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

# Classes of KScript.Language.Tests that run at once on a 4-core runner beside KScript.Tests.
PARALLEL = 3

RUNNERS = {"linux": "ubuntu-latest", "windows": "windows-latest", "macos": "macos-latest"}


def weights(system):
    path = os.path.join(ROOT, ".github", "test-weights.json" if system == "linux" else f"test-weights-{system}.json")
    if not os.path.exists(path):
        path = os.path.join(ROOT, ".github", "test-weights.json")
    with open(path, encoding="utf-8") as f:
        return json.load(f)["assemblies"]


def picked(name, classes):
    return classes is None or name in classes or name.rsplit(".", 1)[-1] in classes


def estimate(assemblies, classes):
    """Seconds one machine would take for every picked test, as above."""
    language = sum(s for c, s in assemblies.get("KScript.Language.Tests", {}).items() if picked(c, classes))
    runtime = sum(s for c, s in assemblies.get("KScript.Tests", {}).items() if picked(c, classes))
    return max(language / PARALLEL, runtime)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("system", choices=sorted(RUNNERS))
    parser.add_argument("--target", type=float, default=90)
    parser.add_argument("--max", type=int, default=8)
    parser.add_argument("--classes", default=None)
    parser.add_argument("--print-matrix", action="store_true", help="print the matrix instead, and write no outputs")
    args = parser.parse_args()
    classes = None if args.classes is None else {c for c in args.classes.split(",") if c}
    assemblies = weights(args.system)
    # Only full train runs consult the daily snapshot. Affected tests use the checkout.
    if os.environ.get("CI_TRAIN") == "true" and os.environ.get("GITHUB_OUTPUT"):
        snapshot = {"assemblies": assemblies}
        if os.path.isfile(".ci-weights.json"):
            with open(".ci-weights.json", encoding="utf-8") as source:
                snapshot = json.load(source)[args.system]
        value = json.dumps(snapshot, separators=(",", ":"))
        # Stay below Windows' single environment variable limit.
        if len(value) < 30000:
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                output.write(f"{args.system}-weights={value}\n")
            assemblies = snapshot["assemblies"]
    seconds = estimate(assemblies, classes)
    count = max(1, min(args.max, math.ceil(seconds / args.target)))
    shards = [f"{i}/{count}" for i in range(1, count + 1)]
    # Shard 1 also checks the samples, so it takes a smaller share of the tests (KSCRIPT_TEST_SHARD_HEAD_START).
    matrix = [{"name": f"{args.system}, {s}", "system": args.system, "os": RUNNERS[args.system], "shard": s,
               "samples": i == 0} for i, s in enumerate(shards)]
    print(f"{args.system}: about {seconds:.0f} s of tests on one machine, so {count} machine(s) "
          f"of about {seconds / count:.0f} s each (target {args.target:.0f} s, at most {args.max}).", file=sys.stderr)
    if args.print_matrix:
        print(json.dumps(matrix))
        return
    print(json.dumps(shards))
    out = os.environ.get("GITHUB_OUTPUT")
    if out:
        with open(out, "a", encoding="utf-8") as f:
            f.write(f"count={count}\nshards={json.dumps(shards)}\nmatrix={json.dumps(matrix)}\n")


if __name__ == "__main__":
    main()
