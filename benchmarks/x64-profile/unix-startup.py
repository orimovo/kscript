"""Collect whole-process costs outside the acceptance pass, with all counters from one untimed wait4."""
import argparse
import json
import os
from pathlib import Path
import platform
import random
import shutil
import signal
import statistics
import tempfile
import time

BENCH = Path(__file__).resolve().parents[1]
EXPECTED = {"hello": b"hello\n", "lists": b"1000000 749998500000 999999\n",
            "json": b"6640741 100000 14999850000\n", "files": b"19999900000\n"}
DIRECT_RETURN = "--kscript-profile-immediate-return"


def timeout(signum, frame):
    raise TimeoutError("child timed out")


def run(command, expected):
    with tempfile.TemporaryFile() as output:
        fd = output.fileno()
        actions = [(os.POSIX_SPAWN_DUP2, fd, 1), (os.POSIX_SPAWN_DUP2, fd, 2)]
        signal.alarm(30)
        start = time.monotonic_ns()
        try:
            pid = os.posix_spawn(command[0], command, os.environ, file_actions=actions)
            try:
                _, status, ru = os.wait4(pid, 0)
            except TimeoutError:
                os.kill(pid, signal.SIGKILL)
                os.wait4(pid, 0)
                raise
            wall = time.monotonic_ns() - start
        finally:
            signal.alarm(0)
        output.seek(0)
        answer = output.read()
    if status or answer != expected:
        raise ValueError(f"{command}: status={status} output={answer[:400]!r}")
    return dict(wall_ns=wall, user_cpu_s=ru.ru_utime, system_cpu_s=ru.ru_stime,
                minor_faults=ru.ru_minflt, major_faults=ru.ru_majflt,
                voluntary_switches=ru.ru_nvcsw, involuntary_switches=ru.ru_nivcsw)


def measure(commands, rounds, rng):
    result = []
    for _ in range(rounds):
        row = {}
        for name in rng.sample(list(commands), len(commands)):
            row[name] = run(*commands[name])
        result.append(row)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True)
    parser.add_argument("--candidate", type=Path, required=True)
    parser.add_argument("--early-return", type=Path, required=True)
    parser.add_argument("--tiny", type=Path)
    parser.add_argument("--no-dehydrate", type=Path)
    parser.add_argument("--runs", type=int, default=101)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    report = args.report.resolve()
    hello = ["kscript/hello.kscript"]
    base, candidate, early = (str(v.resolve()) for v in (args.baseline, args.candidate, args.early_return))
    commands = {"baseline": ([base, *hello], EXPECTED["hello"]),
                "candidate": ([candidate, *hello], EXPECTED["hello"]),
                "early-return": ([early, DIRECT_RETURN], b""),
                "php": ([shutil.which("php"), "-n", "-d", "memory_limit=512M", "php/hello.php"], EXPECTED["hello"])}
    if args.tiny and args.tiny.is_file():
        commands["tiny-aot"] = ([str(args.tiny.resolve()), "hello"], EXPECTED["hello"])
    no_dehydrate = str(args.no_dehydrate.resolve()) if args.no_dehydrate else None
    if no_dehydrate:
        commands["no-dehydrate"] = ([no_dehydrate, *hello], EXPECTED["hello"])
    os.chdir(BENCH)
    signal.signal(signal.SIGALRM, timeout)
    # The same binary must still execute the normal script when the special argument is absent.
    run([early, *hello], EXPECTED["hello"])
    rng = random.Random(6501)
    results = {"hello": measure(commands, args.runs, rng)}
    if no_dehydrate:
        for work in ("lists", "json", "files"):
            pair = {key: ([path, f"kscript/{work}.kscript"], EXPECTED[work])
                    for key, path in (("baseline", base), ("no-dehydrate", no_dehydrate))}
            results[work] = measure(pair, 9, rng)
    for work, rows in results.items():
        for key in rows[0]:
            med = statistics.median(r[key]["wall_ns"] for r in rows)
            delta = statistics.median(r[key]["wall_ns"]-r["baseline"]["wall_ns"] for r in rows)
            print(f"{work:6} {key:14} median {med/1e6:.3f} ms; paired difference to baseline {delta/1e6:+.3f} ms")
    rows = results["hello"]
    for name in ("baseline", "early-return", "candidate", "no-dehydrate"):
        if name in commands:
            differences = [(r[name]["wall_ns"] - r["php"]["wall_ns"]) / 1e6 for r in rows]
            print(f"hello {name} minus PHP: paired median {statistics.median(differences):+.3f} ms; "
                  f"{sum(d < 0 for d in differences)}/{len(differences)} wins")
    report.write_text(json.dumps({"platform": platform.platform(), "seed": 6501, "rounds": results,
                                  "commands": {name:config[0] for name, config in commands.items()}}, indent=2) + "\n")


if __name__ == "__main__":
    main()
