"""Collect interleaved whole-process timings and combine the three Actions reports for the site."""
import argparse
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import platform
import random
import shutil
from statistics import median
import subprocess
import sys
import tempfile

from run import run_once

PLATFORMS = {"linux-x64": "Linux x64", "win-x64": "Windows x64", "osx-x64": "Intel macOS"}
NAMES = {"kscript": "KScript", "node": "Node.js", "python": "Python", "php": "PHP"}
EXT = {"kscript": "kscript", "node": "js", "python": "py", "php": "php"}
EXPECTED = {"hello": "hello", "fib": "832040", "loop": "19999999",
            "strings": "200000 1180000 true", "lists": "1000000 749998500000 999999",
            "maps": "50000 5000000", "sieve": "148933", "json": "6640741 100000 14999850000",
            "files": "19999900000"}
SEED = 6501


def sample(commands, workloads, count):
    rng = random.Random(SEED)
    results = {}
    for name in workloads:
        rounds = []
        for _ in range(count):
            row = {}
            for runtime in rng.sample(list(commands), len(commands)):
                script = Path(runtime) / f"{name}.{EXT[runtime]}"
                seconds, error, answer = run_once([*commands[runtime], str(script)], 120)
                if error or answer != EXPECTED[name]:
                    raise ValueError(f"{runtime}/{name}: {error or 'wrong answer'}: {answer[:300]!r}")
                row[runtime] = seconds * 1000
            rounds.append(row)
        results[name] = rounds
        print(name, medians(rounds, commands, count), flush=True)
    return results


def measure(binary):
    env = os.environ
    commands = {"kscript": [str(binary.resolve())], "node": [shutil.which("node")],
                "python": [sys.executable, "-I"], "php": [shutil.which("php"), "-n", "-d", "memory_limit=512M"]}
    versions = {key: subprocess.check_output([*cmd, "--version"], text=True).splitlines()[0]
                for key, cmd in commands.items()}
    versions["node"] = versions["node"].removeprefix("v")
    versions["python"] = versions["python"].split()[1]
    versions["php"] = versions["php"].split()[1]
    if "v" + versions["kscript"] != env["TAG"]:
        raise ValueError(f"Expected {env['TAG']}, got {versions['kscript']}")
    repo = f"{env['GITHUB_SERVER_URL']}/{env['GITHUB_REPOSITORY']}"
    report = {"rid": env["RID"], "machine": platform.platform(), "seed": SEED,
              "started": datetime.now(timezone.utc).isoformat(), "versions": versions,
              "commit": env["RELEASE_COMMIT"], "source": f"{repo}/tree/{env['GITHUB_SHA']}/benchmarks",
              "run": f"{repo}/actions/runs/{env['GITHUB_RUN_ID']}"}
    # The file scripts use fixed temporary filenames. Isolate them from other runs.
    with tempfile.TemporaryDirectory() as tmp:
        env.update(TMP=tmp, TEMP=tmp, TMPDIR=tmp)
        startup = {key: commands[key] for key in ("kscript", "php")}
        report["hello_ms"] = sample(startup, ["hello"], 101)["hello"]
        report["workloads_ms"] = sample(commands, EXPECTED, 15)
    return report


def medians(rounds, runtimes, count):
    if len(rounds) != count or any(set(row) != set(runtimes) for row in rounds):
        raise ValueError(f"Expected {count} complete rounds for {list(runtimes)}")
    if any(not math.isfinite(t) or t <= 0 for row in rounds for t in row.values()):
        raise ValueError("Invalid elapsed time")
    return {key: median(row[key] for row in rounds) for key in runtimes}


def combine(directory):
    reports = {rid: json.loads((directory / f"{rid}.json").read_text()) for rid in PLATFORMS}
    first = next(iter(reports.values()))
    platforms = []
    wins = 0
    for rid, name in PLATFORMS.items():
        report = reports[rid]
        if report["rid"] != rid or report["seed"] != SEED or any(
                first[key] != report[key] for key in ("versions", "commit", "source", "run")):
            raise ValueError(f"Inconsistent provenance for {rid}")
        workloads = []
        for work in EXPECTED:
            times = medians(report["workloads_ms"][work], NAMES, 15)
            best = min(times.values())
            leaders = [key for key in times if times[key] == best]
            fastest = leaders[0] if len(leaders) == 1 else None
            wins += fastest == "kscript"
            workloads.append({"workload": work, "fastest": fastest,
                              "ms": {key: round(t, 3) for key, t in times.items()}})
        hello = medians(report["hello_ms"], ["kscript", "php"], 101)
        platforms.append({"name": name, "workloads": workloads,
                          "hello": {key: round(t, 3) for key, t in hello.items()}})
    return {"measured": min(r["started"] for r in reports.values())[:10], "commit": first["commit"][:7],
            "wins": wins, "total": len(EXPECTED) * len(platforms), "run": first["run"], "source": first["source"],
            "runtimes": [{"id": k, "name": v, "version": first["versions"][k]} for k, v in NAMES.items()],
            "platforms": platforms}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["measure", "combine"])
    parser.add_argument("source", type=Path, help="released binary for measure, report directory for combine")
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    data = measure(args.source) if args.action == "measure" else combine(args.source)
    args.output.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
