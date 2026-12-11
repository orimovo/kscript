#!/usr/bin/env python3
"""Compare whole-process wall times and check every result against the workload's answer."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import random
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
from datetime import datetime, timezone

import process_usage

HERE = Path(__file__).resolve().parent
EXPECTED = {"hello": "hello", "fib": "832040", "loop": "19999999",
            "strings": "200000 1180000 true", "lists": "1000000 749998500000 999999",
            "maps": "50000 5000000", "sieve": "148933", "json": "6640741 100000 14999850000",
            "files": "19999900000"}
EXTENSIONS = {"kscript": "kscript", "node": "js", "python": "py", "php": "php", "go": "go"}


def digest(path):
    with open(path, "rb") as file:
        checksum = hashlib.sha256()
        for chunk in iter(lambda: file.read(1024 * 1024), b""):
            checksum.update(chunk)
        return checksum.hexdigest()


def info(command):
    try:
        return subprocess.check_output(command, cwd=HERE, text=True, stderr=subprocess.STDOUT,
                                       timeout=30).strip()
    except (OSError, subprocess.SubprocessError):
        return None


def machine_info():
    model = platform.processor()
    if sys.platform == "darwin":
        model = info(["sysctl", "-n", "machdep.cpu.brand_string"]) or model
    elif sys.platform.startswith("linux"):
        cpuinfo = Path("/proc/cpuinfo")
        if cpuinfo.exists():
            fields = dict(line.split(":", 1) for line in cpuinfo.read_text().splitlines() if ":" in line)
            model = next((value.strip() for key, value in fields.items()
                          if key.strip() in ("model name", "Hardware")), model)
    elif os.name == "nt":
        model = os.getenv("PROCESSOR_IDENTIFIER", model)
    return {"platform": platform.platform(), "architecture": platform.machine(), "processor": model,
            "logical_cpus": os.cpu_count(), "runner_image": os.getenv("ImageOS"),
            "runner_image_version": os.getenv("ImageVersion"), "release_rid": os.getenv("RID")}


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--kscript", action="append", default=[], metavar="NAME=PATH")
    parser.add_argument("--languages", help="Required comparators, e.g. node,python,php. By default use all installed.")
    parser.add_argument("--only", help="Comma-separated workloads (default: all nine)")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--timeout", type=float, default=120)
    parser.add_argument("--seed", type=int, default=6501)
    parser.add_argument("--resources", action="store_true", help="Repeat samples for CPU time and peak RSS")
    parser.add_argument("--clean-php", action="store_true", help="Use PHP without an ini and with a 512 MiB memory limit")
    parser.add_argument("--json", type=Path, help="Save legacy best-of-all wall times in seconds")
    parser.add_argument("--report", type=Path, help="Save metadata, raw validated samples and statistics")
    args = parser.parse_args()
    if args.runs < 1 or not math.isfinite(args.timeout) or args.timeout <= 0:
        parser.error("runs and timeout must be positive")
    args.workloads = args.only.split(",") if args.only else list(EXPECTED)
    args.comparators = args.languages.split(",") if args.languages else ["node", "python", "php", "go"]
    for selected, allowed in [(args.workloads, EXPECTED), (args.comparators, {"node", "python", "php", "go"})]:
        if set(selected) - set(allowed) or len(set(selected)) != len(selected):
            parser.error(f"invalid or repeated name in {','.join(selected)}")
    args.builds = {}
    for item in args.kscript or ["kscript"]:
        name, sep, executable = item.partition("=")
        if not sep:
            name, executable = "kscript", item
        if not name or not executable or name in args.builds or name in EXTENSIONS.keys() - {"kscript"}:
            parser.error(f"invalid or duplicate KScript runner: {item!r}")
        args.builds[name] = executable
    if args.report and args.json and args.report.resolve() == args.json.resolve():
        parser.error("--report and --json require different files")
    return args


def source(language, workload):
    return Path(language) / f"{workload}.{EXTENSIONS[language]}"


def make_runners(args, root, env, report):
    commands = {}
    for name, exe in [*args.builds.items(), *((k, sys.executable if k == "python" else k) for k in args.comparators)]:
        language = "kscript" if name in args.builds else name
        path = shutil.which(exe)
        if not path:
            message = f"executable unavailable: {exe}"
            if name in args.builds or args.languages:
                report["errors"].append(f"{name}: {message}")
            report["runtimes"][name] = {"unavailable": message}
            print(f"{name}: {message}", file=sys.stderr)
            continue
        path = os.path.abspath(path)
        version_arg = "version" if language == "go" else "--version"
        flags = ["-I"] if language == "python" else []
        if language == "php" and args.clean_php:
            flags = ["-n", "-d", "memory_limit=512M"]
        version = info([path, *flags, version_arg])
        report["runtimes"][name] = {"path": path, "version": version, "flags": flags,
                                    "sha256": digest(path), "language": language}
        if not version:
            report["errors"].append(f"{name}: version probe failed")
        for work in args.workloads:
            script = source(language, work)
            if language == "go":
                binary = root / (work + (".exe" if os.name == "nt" else ""))
                try:
                    subprocess.run([path, "build", "-o", binary, script], cwd=HERE, env=env,
                                   check=True, timeout=max(120, args.timeout))
                except (OSError, subprocess.SubprocessError) as exc:
                    report["errors"].append(f"{work}/{name}: build failed: {exc}")
                    continue
                command = [str(binary)]
            else:
                command = [path, *flags, str(script)]
            commands.setdefault(work, {})[name] = command
    return commands


def measure(command, expected, env, timeout, resource_sampler):
    try:
        if resource_sampler:
            completed, metrics = resource_sampler(command, HERE, env, timeout)
        else:
            start = time.perf_counter_ns()
            completed = subprocess.run(command, cwd=HERE, env=env, capture_output=True, timeout=timeout)
            metrics = {"wall_seconds": (time.perf_counter_ns() - start) / 1_000_000_000}
        answer = completed.stdout.decode("utf-8", errors="replace").rstrip("\r\n")
        if completed.returncode:
            error = completed.stderr.decode("utf-8", errors="replace").strip()
            return {"error": f"exit {completed.returncode}: {error[:400]}"}
        if answer != expected:
            return {"error": f"expected {expected!r}, got {answer[:200]!r}"}
        return dict(metrics, output=answer)
    except (OSError, subprocess.SubprocessError) as exc:
        return {"error": str(exc)}


def summarize(samples, names, runs, resources):
    results = {}
    for name in names:
        valid = [s for s in samples if s["runtime"] == name and "error" not in s]
        if len(valid) != runs:
            continue
        if resources:
            results[name] = {key: statistics.median(s[key] for s in valid)
                             for key in ("user_cpu_seconds", "system_cpu_seconds", "cpu_seconds", "peak_rss_bytes")}
        else:
            values = [s["wall_seconds"] for s in valid]
            results[name] = {"median": statistics.median(values), "best": min(values),
                             "best_first_five": min(values[:5]) if len(values) >= 5 else None}
    return results


def run_pass(args, commands, env, report, resource_sampler=None):
    resources = resource_sampler is not None
    rng = random.Random(args.seed)
    key = "resources" if resources else "wall"
    for work in args.workloads:
        runners = commands.get(work, {})
        samples = []
        failed = set()
        for turn in range(1, args.runs + 1):
            for name in rng.sample(list(runners), len(runners)):
                if name in failed:
                    continue
                sample = measure(runners[name], EXPECTED[work], env, args.timeout, resource_sampler)
                samples.append(dict(sample, runtime=name, round=turn))
                if "error" in sample:
                    failed.add(name)
                    message = f"{work}/{name} ({key} round {turn}): {sample['error']}"
                    report["errors"].append(message)
                    print(message, file=sys.stderr)
        stats = summarize(samples, runners, args.runs, resources)
        row = report["workloads"][work]
        row[key] = {"samples": samples, "summary": stats}
        if not resources:
            row["fastest_median"] = min(stats, key=lambda n: stats[n]["median"]) if stats else None
            statistic = "median" if args.report else "best"
            cells = [f"{stats[n][statistic]:.6f}" if n in stats else "unavailable" for n in report["runtimes"]]
            print(f"{work:9}", *(f"{c:>12}" for c in cells), flush=True)


def main():
    args = parse_args()
    report = {"schema": 1, "created_utc": datetime.now(timezone.utc).isoformat(), "seed": args.seed,
              "runs": args.runs, "timeout_seconds": args.timeout, "resource_pass": args.resources,
              "command": sys.argv[1:], "commit": info(["git", "rev-parse", "HEAD"]),
              "tracked_changes": info(["git", "status", "--short", "--untracked-files=no"]),
              "machine": machine_info(), "dotnet_sdk": info(["dotnet", "--version"]),
              "runtimes": {}, "workloads": {}, "errors": []}
    with tempfile.TemporaryDirectory(prefix="kscript-bench-") as tmp:
        env = dict(os.environ, TEMP=tmp, TMP=tmp, TMPDIR=tmp)
        commands = make_runners(args, Path(tmp), env, report)
        for work in args.workloads:
            paths = [source(lang, work) for lang in ["kscript", *args.comparators]]
            report["workloads"][work] = {"expected": EXPECTED[work],
                                         "sources_sha256": {p.as_posix(): digest(HERE / p) for p in paths}}
        print("Whole-process median, seconds" if args.report else f"Best of {args.runs}, seconds")
        print(" " * 9, *(f"{name:>12}" for name in report["runtimes"]))
        run_pass(args, commands, env, report)
        if args.resources:
            try:
                resource_sampler = process_usage.sampler(Path(tmp))
            except (OSError, subprocess.SubprocessError) as exc:
                message = f"resource counters unavailable: {exc}"
                print(message, file=sys.stderr)
                report["errors"].append(message)
            else:
                run_pass(args, commands, env, report, resource_sampler)
    if args.report:
        args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    if args.json:
        best = {work: {name: row["wall"]["summary"].get(name, {}).get("best", "unavailable")
                       for name in report["runtimes"]} for work, row in report["workloads"].items()}
        args.json.write_text(json.dumps(best, indent=2) + "\n", encoding="utf-8")
    return int(bool(report["errors"]))


if __name__ == "__main__":
    sys.exit(main())
