"""Native Intel Mac QoS comparison; randomized, full process, with actual worker classes recorded per run."""
import argparse
from collections import Counter
import json
import os
from pathlib import Path
import platform
import random
import shutil
import statistics
import struct
import subprocess
import tempfile
import time

BENCH = Path(__file__).resolve().parents[1]
FIELDS = ("stage","parent_qos","before_qos","flag","attempt","return_code","actual_qos",
          "time_ns","thread_user_us","thread_sys_us")
HIGH = (0x19, 0x21)


def now():
    return time.clock_gettime_ns(time.CLOCK_MONOTONIC)


def sample(argv, expected, mode):
    with tempfile.TemporaryFile() as marks:
        # A private file per sample. Both treatments do precisely the same native reads and writes.
        env = dict(os.environ, KSCRIPT_QOS_REPORT_FD=str(marks.fileno()), KSCRIPT_QOS_INHERIT=str(int(mode=="inherit")))
        start = now()
        with Child(argv, stdout=subprocess.PIPE, stderr=subprocess.PIPE, cwd=BENCH, env=env,
                   pass_fds=(marks.fileno(),)) as child:
            try:
                output, error = child.communicate(timeout=120)
            except subprocess.TimeoutExpired:
                child.kill()
                child.communicate()
                raise
            end = now()
            if child.returncode or error or output != expected: raise RuntimeError((argv, output, error, child.returncode))
            usage = child.usage
        result = dict(start_ns=start, wall_ns=end-start, user_us=round(usage.ru_utime*1e6),
                      sys_us=round(usage.ru_stime*1e6), voluntary=usage.ru_nvcsw, involuntary=usage.ru_nivcsw,
                      minor=usage.ru_minflt, major=usage.ru_majflt)
        marks.seek(0)
        snapshots = [dict(zip(FIELDS,v)) for v in struct.iter_unpack("=10q", marks.read())]
        if mode != "node":
            if [v["stage"] for v in snapshots] != [1, 2]: raise ValueError(f"worker stages {snapshots!r}")
            enter, leave = snapshots
            if not start <= enter["time_ns"] <= leave["time_ns"] <= end: raise ValueError("worker clock")
            should_attempt = mode=="inherit" and enter["parent_qos"] in HIGH and enter["before_qos"]<enter["parent_qos"]
            if enter["flag"] != (mode=="inherit") or enter["attempt"] != should_attempt: raise ValueError("policy gate")
            result.update(worker_start=enter, worker_end=leave, worker_wall_ns=leave["time_ns"]-enter["time_ns"],
                          worker_user_us=leave["thread_user_us"]-enter["thread_user_us"],
                          worker_sys_us=leave["thread_sys_us"]-enter["thread_sys_us"])
        elif snapshots: raise ValueError("unexpected Node worker record")
        return result


class Child(subprocess.Popen):
    # Preserve CPython's actual communicate(timeout) path and collect the rusage for this exact process.
    def _try_wait(self, flags):
        pid, status, usage = os.wait4(self.pid, flags)
        if pid: self.usage = usage
        return pid, status


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--cli", type=Path, required=True)
    p.add_argument("--report", type=Path, required=True)
    p.add_argument("--runs", type=int, default=101)
    a = p.parse_args()
    cli, node = str(a.cli.resolve()), shutil.which("node")
    if not node: p.error("Node required")
    rng = random.Random(6501)
    report = {}
    for work, expected in (("fib", b"832040\n"), ("hello", b"hello\n")):
        rows = []
        for _ in range(a.runs):
            row = {}
            for mode in rng.sample(["unchanged","inherit","node"],3):
                cmd = [node, f"node/{work}.js"] if mode=="node" else [cli, f"kscript/{work}.kscript"]
                row[mode] = sample(cmd, expected, mode)
            rows.append(row)
        report[work] = rows
        print(work, f"({a.runs} rounds)")
        for mode in ("unchanged","inherit","node"):
            samples = [r[mode] for r in rows]
            wall = statistics.median(v["wall_ns"]/1e6 for v in samples)
            cpu = statistics.median((v["sys_us"]+v["user_us"])/1000 for v in samples)
            print(f"  {mode:10} wall {wall:.3f} ms    CPU {cpu:.3f} ms")
            if mode!="node":
                status = Counter((v["worker_start"]["parent_qos"],v["worker_start"]["before_qos"],
                                  v["worker_start"]["attempt"],v["worker_start"]["return_code"],
                                  v["worker_start"]["actual_qos"],v["worker_end"]["actual_qos"]) for v in samples)
                for (parent,before,attempt,rc,after,end), n in status.items():
                    print(f"    {n} workers: parent {parent:#x}, worker {before:#x} to {after:#x}, exit {end:#x}, "
                          f"attempted {attempt}, return {rc}")
                w = statistics.median(v["worker_wall_ns"]/1e6 for v in samples)
                c = statistics.median((v["worker_user_us"]+v["worker_sys_us"])/1000 for v in samples)
                print(f"    worker wall {w:.3f} ms    thread CPU {c:.3f} ms")
        for other in ("unchanged","node"):
            delta = [(r["inherit"]["wall_ns"]-r[other]["wall_ns"])/1e6 for r in rows]
            print(f"  inherit minus {other}: paired median {statistics.median(delta):+.3f} ms, "
                  f"faster {sum(d<0 for d in delta)}/{len(delta)}")
    a.report.write_text(json.dumps({"runs":a.runs, "seed":6501, "commit":os.getenv("GITHUB_SHA"),
                                    "platform":platform.platform(),"python":platform.python_version(),
                                    "node":subprocess.check_output([node,"--version"],text=True).strip(),
                                    "rounds":report}, indent=2) + "\n")


if __name__=="__main__": main()
