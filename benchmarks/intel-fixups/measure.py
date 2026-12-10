"""Check both Mach-O images, then time independent fresh, output-checked processes."""
import argparse
import hashlib
import json
import os
import pathlib
import random
import re
import statistics
import subprocess
import tempfile
import time

EXPECTED = {"hello": "hello", "fib": "832040", "loop": "19999999",
            "strings": "200000 1180000 true", "lists": "1000000 749998500000 999999",
            "maps": "50000 5000000", "sieve": "148933", "json": "6640741 100000 14999850000",
            "files": "19999900000"}
MODES = ("control", "chains")


def text(*cmd):
    return subprocess.check_output(cmd, text=True).strip()


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def image(binary):
    arch = text("lipo", "-archs", binary)
    commands = text("otool", "-l", binary)
    build = re.findall(r"^\s*cmd LC_BUILD_VERSION\n(.*?)(?=\nLoad command|\Z)", commands, re.M | re.S)
    if len(build) != 1 or arch != "x86_64":
        raise RuntimeError(f"Unexpected Mach-O build version or architecture in {binary}")
    return {
        "arch": arch, "version": dict(re.findall(r"^\s*(platform|minos|sdk)\s+(\S+)", build[0], re.M)),
        "load_commands": re.findall(r"^\s*cmd (LC_\w+)\s*$", commands, re.M),
        "dylibs": text("otool", "-L", binary).splitlines()[1:],
        "companions": {p.name: digest(p) for p in sorted(binary.parent.glob("*.dylib"))},
        "binary_sha256": digest(binary), "bytes": binary.stat().st_size,
    }


def launch(binary, workload, env):
    script = f"kscript/{workload}.kscript"
    with tempfile.TemporaryFile() as output, tempfile.TemporaryFile() as error:
        actions = [(os.POSIX_SPAWN_DUP2, output.fileno(), 1), (os.POSIX_SPAWN_DUP2, error.fileno(), 2)]
        started = time.perf_counter_ns()
        pid = os.posix_spawn(binary, [str(binary), script], env, file_actions=actions)
        _, status, usage = os.wait4(pid, 0)
        elapsed = time.perf_counter_ns() - started
        output.seek(0)
        error.seek(0)
        stdout, stderr = output.read(), error.read()
    if status or stderr or stdout != (EXPECTED[workload] + "\n").encode():
        raise RuntimeError(f"{binary} {script}: exit={status}, stdout={stdout!r}, stderr={stderr!r}")
    return {"wall_ms": elapsed / 1e6, "user_ms": usage.ru_utime * 1000,
            "sys_ms": usage.ru_stime * 1000, "minor_faults": usage.ru_minflt,
            "major_faults": usage.ru_majflt, "rss_bytes": usage.ru_maxrss}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=pathlib.Path)
    parser.add_argument("--hello", type=int, default=101)
    parser.add_argument("--suite", type=int, default=15)
    args = parser.parse_args()
    out = args.directory.resolve()
    bins = {mode: out / mode / "KScriptLean" for mode in MODES}
    meta = {mode: image(binary) for mode, binary in bins.items()}
    (out / "images.json").write_text(json.dumps(meta, indent=2))
    for key in ("arch", "version", "dylibs", "companions"):
        if meta["control"][key] != meta["chains"][key]:
            raise RuntimeError(f"The linker changed {key}: {meta}")
    if set(meta["control"]["version"]) != {"platform", "minos", "sdk"}:
        raise RuntimeError("Missing LC_BUILD_VERSION details")
    for mode, required, forbidden in [("control", "LC_DYLD_INFO_ONLY", "LC_DYLD_CHAINED_FIXUPS"),
                                      ("chains", "LC_DYLD_CHAINED_FIXUPS", "LC_DYLD_INFO_ONLY")]:
        cmds = meta[mode]["load_commands"]
        if required not in cmds or forbidden in cmds:
            raise RuntimeError(f"{mode}: cannot compare the two linkage modes at the original deployment target")
    print("Verified", meta["control"]["version"], flush=True)
    os.chdir("benchmarks")
    rng = random.Random(673901)
    env = dict(os.environ, NO_COLOR="1")
    rows = []
    for phase, workloads, rounds in [("hello", ["hello"], args.hello), ("suite", list(EXPECTED), args.suite)]:
        for turn in range(-2, rounds):
            for workload in rng.sample(workloads, len(workloads)):
                order = rng.sample(MODES, len(MODES))
                results = {mode: launch(bins[mode], workload, env) for mode in order}
                if turn >= 0:
                    rows.append({"phase": phase, "turn": turn, "workload": workload, "order": order, **results})
    (out / "samples.json").write_text(json.dumps(rows, indent=2))
    summaries = []
    for phase, workload in dict.fromkeys((r["phase"], r["workload"]) for r in rows):
        pairs = [r for r in rows if (r["phase"], r["workload"]) == (phase, workload)]
        median = statistics.median
        delta = [r["chains"]["wall_ms"] - r["control"]["wall_ms"] for r in pairs]
        ci = sorted(median(rng.choices(delta, k=len(delta))) for _ in range(2000))
        summaries.append({"phase": phase, "workload": workload, "pairs": len(pairs),
                          **{m: median(r[m]["wall_ms"] for r in pairs) for m in MODES},
                          "paired_delta_ms": median(delta), "paired_bootstrap95_ms": [ci[49], ci[1949]]})
    (out / "summary.json").write_text(json.dumps(summaries, indent=2))
    for row in summaries:
        print(row)


if __name__ == "__main__":
    main()
