#!/usr/bin/env python3
"""Makes .github/test-weights.json: how long each test class took, per test assembly, from the test times a CI run
wrote (TimeLimitFramework, KSCRIPT_TEST_TIMES_DIR: one "ms<TAB>Passed|Failed<TAB>Name" line per test in
<assembly>.tsv). CI splits a full run across machines by these times (TestShards in KScript.Tests/TimeLimitFramework.cs),
so that each machine gets about the same time of tests.

Every full run uploads its times as the "test-times-<system>-*" artifacts (linux, windows, macos). To refresh the
weights, download one run's and point this at them; Linux's go in test-weights.json, the others' in
test-weights-<system>.json:

    gh run download <run id> --pattern 'test-times-linux-*' --dir /tmp/linux
    python3 .github/scripts/test-weights.py /tmp/linux > .github/test-weights.json
    gh run download <run id> --pattern 'test-times-windows-*' --dir /tmp/windows
    python3 .github/scripts/test-weights.py /tmp/windows > .github/test-weights-windows.json

Several runs' times can be given together, to even out one run's noise: --runs N divides the sums by N, so the
weights stay seconds a run (.github/scripts/plan-shards.py reads them as that).

Usage: test-weights.py [--runs N] <folder>... (searched for *.tsv, a shard's files added to the others')
"""
import json
import os
import sys
import time
from collections import defaultdict


def class_of(name):
    # "KScript.Tests.FastLoopTests.StepsAreCountedTheSame(part: 3)" -> "KScript.Tests.FastLoopTests"
    method = name.split("(", 1)[0]
    return method.rsplit(".", 1)[0]


def main(folders, runs=1):
    seconds = defaultdict(lambda: defaultdict(float))
    for folder in folders:
        for root, _, files in os.walk(folder):
            for file in files:
                if not file.endswith(".tsv"):
                    continue
                assembly = file[: -len(".tsv")]
                with open(os.path.join(root, file), encoding="utf-8") as f:
                    for line in f:
                        parts = line.rstrip("\n").split("\t")
                        if len(parts) == 3 and parts[0].isdigit():
                            seconds[assembly][class_of(parts[2])] += int(parts[0]) / 1000
    if not seconds:
        sys.exit(f"No test times (*.tsv) in {', '.join(folders)}.")
    weights = {
        "made": time.strftime("%Y-%m-%d", time.gmtime()),
        "assemblies": {a: {c: round(s / runs, 1) for c, s in sorted(classes.items())} for a, classes in sorted(seconds.items())},
    }
    json.dump(weights, sys.stdout, indent=1)
    sys.stdout.write("\n")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    args = sys.argv[1:]
    runs = 1
    if args[:1] == ["--runs"]:
        runs, args = int(args[1]), args[2:]
    main(args, runs)
