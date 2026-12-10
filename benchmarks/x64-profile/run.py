"""Interleave release, PHP and stage-stop launches. Pair each marker with the parent spawn clock."""
import argparse
import json
import os
from pathlib import Path
import platform
import random
import shutil
import signal
import statistics
import subprocess
import tempfile
import time

root = Path(__file__).resolve().parents[2]
stages = ["main", "discovery", "interpreter", "module-loaded", "executed"]


def now():
    return time.clock_gettime_ns(time.CLOCK_MONOTONIC)


def timeout(signum, frame):
    raise TimeoutError("diagnostic did not exit within 30s")


def run(argv, show_hello, marker):
    with tempfile.TemporaryFile() as out, tempfile.TemporaryFile() as err:
        actions = [(os.POSIX_SPAWN_DUP2, out.fileno(), 1), (os.POSIX_SPAWN_DUP2, err.fileno(), 2)]
        start = now()
        pid = os.posix_spawn(argv[0], argv, os.environ, file_actions=actions)
        signal.alarm(30)
        try:
            _, status = os.waitpid(pid, 0)
        except TimeoutError:
            os.kill(pid, signal.SIGKILL)
            os.waitpid(pid, 0)
            raise
        finally:
            end = now()
            signal.alarm(0)
        out.seek(0)
        err.seek(0)
        stdout, stderr = out.read(), err.read()
    if status or stdout != (b"hello\n" if show_hello else b""):
        raise RuntimeError(f"{argv}: status {status}; stdout={stdout!r}, stderr={stderr!r}")
    sample = {"wall_ns": end - start}
    if marker:
        stamp = int(stderr.strip())
        if not start <= stamp <= end:
            raise RuntimeError(f"marker not within parent clock span: {start} {stamp} {end}")
        sample.update(to_marker_ns=stamp - start, after_marker_ns=end - stamp)
    elif stderr:
        raise RuntimeError(f"{argv}: unexpected stderr {stderr!r}")
    return sample


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("release", "probe", "native", "report"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--runs", type=int, default=101)
    args = parser.parse_args()
    release, probe, native, report = (p.resolve() for p in (args.release, args.probe, args.native, args.report))
    if args.runs < 1:
        parser.error("positive --runs required")
    php = shutil.which("php")
    if not php:
        parser.error("PHP missing")
    os.chdir(root / "benchmarks")
    hello = "kscript/hello.kscript"
    commands = {"native": ([str(native)], False, False), "native-entry": ([str(native), "mark"], False, True),
                "release": ([str(release), hello], True, False),
                "php": ([php, "-n", "-d", "memory_limit=512M", "php/hello.php"], True, False)}
    for number, stage in enumerate(stages, start=1):
        commands[stage] = ([str(probe), hello, str(number)], stage == "executed", True)
    signal.signal(signal.SIGALRM, timeout)
    warmups = {name: run(*config) for name, config in commands.items()}
    samples = []
    rng = random.Random(6501)
    for turn in range(args.runs):
        row = {}
        for name in rng.sample(list(commands), len(commands)):
            row[name] = run(*commands[name])
        samples.append(row)
    print(f"{args.runs} interleaved rounds, medians (ms)")
    for name in commands:
        print(f"{name:18}", *(f"{k}={statistics.median(r[name][k] for r in samples)/1e6:.4f}"
                               for k in samples[0][name]))
    pairs = [(a, b) for a, b in zip(stages, stages[1:])]
    for a, b in pairs:
        difference = statistics.median(r[b]["to_marker_ns"]-r[a]["to_marker_ns"] for r in samples)
        print(f"{a} to {b}: paired median {difference / 1e6:.4f} ms")
    for a, b in (("release", "php"), ("main", "native-entry")):
        metric = "wall_ns" if a == "release" else "to_marker_ns"
        diff = statistics.median(r[a][metric] - r[b][metric] for r in samples)
        print(f"{a} minus {b}: paired median {diff/1e6:.4f} ms")
    report.write_text(json.dumps({"seed": 6501, "runs": args.runs, "commit": os.getenv("GITHUB_SHA"),
                                  "machine": platform.platform(), "architecture": platform.machine(),
                                  "clock": time.CLOCK_MONOTONIC, "unit": "ns", "commands": commands,
                                  "php": subprocess.check_output([php, "-n", "--version"], text=True).strip(),
                                  "warmups": warmups, "rounds": samples}, indent=2) + "\n")


if __name__ == "__main__":
    main()
