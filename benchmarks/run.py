#!/usr/bin/env python3
"""Times each benchmark in KScript, Node, Python, PHP and Go and checks they print the same answer.

    python3 benchmarks/run.py [--kscript PATH] [--runs N] [--only fib,loop] [--json out.json]

--kscript may be given more than once (e.g. a native build and the JIT runtime) as NAME=PATH.
Each run is timed from process start to exit, so startup is included. The best of N runs is shown.
"""
import argparse
import atexit
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
NAMES = ["hello", "fib", "loop", "strings", "lists", "maps", "sieve", "json", "files"]
SEQUENCES = ["early", "pipeline", "combinations", "permutations"]


def run_once(cmd, timeout):
    start = time.perf_counter()
    try:
        done = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, cwd=HERE)
    except subprocess.TimeoutExpired:
        return None, "timed out", ""
    took = time.perf_counter() - start
    if done.returncode != 0:
        return None, "exit %d" % done.returncode, (done.stderr or done.stdout).strip()
    return took, None, done.stdout.strip()


def available_runners(kscript):
    runners = []
    for item in kscript or ["kscript=" + (shutil.which("kscript") or "kscript")]:
        name, _, path = item.partition("=")
        if not path:
            name, path = "kscript", name
        runners.append((name, lambda f, p=path: [p, os.path.join("kscript", f + ".kscript")]))
    if shutil.which("node"):
        runners.append(("node", lambda f: ["node", os.path.join("node", f + ".js")]))
    runners.append(("python", lambda f: [sys.executable, "-I", os.path.join("python", f + ".py")]))
    if shutil.which("php"):
        runners.append(("php", lambda f: ["php", os.path.join("php", f + ".php")]))
    return runners


def time_workload(name, runners, args):
    row, answers = {}, {}
    for runner, make in runners:
        best, failure, answer = None, None, ""
        for _ in range(args.runs):
            took, failure, answer = run_once(make(name), args.timeout)
            if took is None:
                break
            best = took if best is None else min(best, took)
        row[runner] = best if failure is None else failure
        answers[runner] = answer if failure is None else None
        if failure:
            print("  %s %s: %s %s" % (runner, name, failure, answer[:300]), file=sys.stderr)
    expected = answers.get("node") or answers.get("python")
    for runner, answer in answers.items():
        if answer is not None and expected is not None and answer != expected:
            print("  %s %s printed %r, expected %r" % (runner, name, answer[:80], expected[:80]), file=sys.stderr)
    return row


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--kscript", action="append", default=[], help="NAME=PATH of a kscript to time (default: kscript on PATH)")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--timeout", type=float, default=120)
    parser.add_argument("--only", default="", help="comma-separated workloads: " + ", ".join(NAMES + SEQUENCES))
    parser.add_argument("--json", default="")
    args = parser.parse_args()

    runners = available_runners(args.kscript)

    names = NAMES
    if args.only:
        selected = {n.strip() for n in args.only.split(",")}
        unknown = selected.difference(NAMES + SEQUENCES)
        if unknown:
            parser.error("unknown benchmark: " + ", ".join(sorted(unknown)))
        names = [n for n in NAMES + SEQUENCES if n in selected]
    if shutil.which("go"):
        # Go is built first, so its times are the program's alone, as they would be for a Go program you ship.
        built = tempfile.mkdtemp(prefix="kscript-bench-go-")
        atexit.register(shutil.rmtree, built, True)
        for name in names:
            subprocess.run(["go", "build", "-o", os.path.join(built, name), os.path.join("go", name + ".go")], check=True, cwd=HERE)
        runners.append(("go", lambda f: [os.path.join(built, f)]))
    results = {}
    width = max(9, max(map(len, names)))
    print(" " * width, *("%12s" % r[0] for r in runners))
    for name in names:
        row = time_workload(name, runners, args)
        results[name] = row
        print(name.ljust(width), *("%12s" % (("%.3fs" % v) if isinstance(v, float) else v) for v in row.values()))
    if args.json:
        with open(args.json, "w") as out:
            json.dump(results, out, indent=2)


if __name__ == "__main__":
    main()
