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

Usage: test-weights.py <folder>... (searched for *.tsv, a shard's files added to the others')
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


def main(folders):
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
        "assemblies": {a: {c: round(s, 1) for c, s in sorted(classes.items())} for a, classes in sorted(seconds.items())},
    }
    json.dump(weights, sys.stdout, indent=1)
    sys.stdout.write("\n")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    main(sys.argv[1:])
