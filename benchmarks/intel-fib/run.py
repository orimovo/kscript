"""Intel Mac process accounting; the uninstrumented and instrumented experiments have separate reports."""
import argparse
import json
import os
from pathlib import Path
import platform
import random
import shutil
import signal
import statistics
import struct
import subprocess
import tempfile
import time

BENCH = Path(__file__).resolve().parents[1]
SIGNALS = {1: "managed Main", 2: "discovery", 3: "interpreter constructed", 4: "module loaded",
           5: "before interpreter.Run", 6: "before thread.Start", 7: "worker started",
           8: "worker finished work", 9: "caller joined worker", 10: "interpreter.Run returned",
           21: "Node script start (addon loaded)", 22: "first fib done", 23: "last fib done", 24: "script done",
           25: "beforeExit", 26: "exit"}


def clock():
    return time.clock_gettime_ns(time.CLOCK_MONOTONIC)


def timed_out(signum, frame):
    raise TimeoutError("child timed out")


def counters(r):
    return dict(user_us=round(r.ru_utime * 1e6), sys_us=round(r.ru_stime * 1e6),
                voluntary=r.ru_nvcsw, involuntary=r.ru_nivcsw, minor=r.ru_minflt, major=r.ru_majflt)


class AccountedProcess(subprocess.Popen):
    # CPython 3.15's standard communicate/wait paths call _try_wait with these exact flags.
    # Change only the terminal wait syscall so the actual reaped child's rusage is retained.
    def _try_wait(self, flags):
        pid, status, usage = os.wait4(self.pid, flags)
        if pid:
            self.reaped = clock()
            self.usage = usage
        return pid, status


def popen(argv, expected, mode):
    pipe = mode != "popen-file-timeout"
    with tempfile.TemporaryFile() as output, tempfile.TemporaryFile() as errors:
        start = clock()
        with AccountedProcess(argv, cwd=BENCH, stdout=subprocess.PIPE if pipe else output,
                              stderr=subprocess.PIPE if pipe else errors) as child:
            spawned = clock()
            try:
                data, error = child.communicate(timeout=None if mode == "popen-pipe-block" else 120)
            except subprocess.TimeoutExpired:
                child.kill()
                child.communicate()
                raise
            end = clock()
            if not pipe:
                output.seek(0); errors.seek(0)
                data, error = output.read(), errors.read()
            if child.returncode or data != expected or error:
                raise ValueError((argv, child.returncode, data[:200], error[:200]))
            return dict(wall_ns=end-start, spawn_ns=spawned-start, reap_ns=child.reaped-start,
                        parent_after_reap_ns=end-child.reaped, **counters(child.usage))


def spawn(argv, expected, pipe=False, marked=False):
    with tempfile.TemporaryFile() as output, tempfile.TemporaryFile() as errors, tempfile.TemporaryFile() as marks:
        readfd, writefd = os.pipe() if pipe else (-1, -1)
        actions = [(os.POSIX_SPAWN_DUP2, writefd if pipe else output.fileno(), 1),
                   (os.POSIX_SPAWN_DUP2, errors.fileno(), 2)]
        if marked:
            actions.append((os.POSIX_SPAWN_DUP2, marks.fileno(), 3))
        start = clock()
        pid = os.posix_spawn(argv[0], argv, os.environ, file_actions=actions)
        spawned = clock()
        first = eof = None
        if pipe:
            os.close(writefd)
        try:
            if pipe:
                with os.fdopen(readfd, "rb", buffering=0) as stream:
                    data = stream.read(1)
                    first = clock()
                    data += stream.read()
                    eof = clock()
            _, status, usage = os.wait4(pid, 0)
        except TimeoutError:
            os.kill(pid, signal.SIGKILL)
            os.wait4(pid, 0)
            raise
        end = clock()
        if not pipe:
            output.seek(0)
            data = output.read()
        errors.seek(0)
        error = errors.read()
        if status or data != expected or error:
            raise ValueError((argv, status, data[:200], error[:300]))
        sample = dict(wall_ns=end-start, spawn_ns=spawned-start, **counters(usage))
        if pipe:
            sample.update(first_stdout_ns=first-start, stdout_eof_ns=eof-start)
        if marked:
            marks.seek(0)
            stages = []
            for stage, stamp, user, system, voluntary, involuntary in struct.iter_unpack("=6q", marks.read()):
                if not start <= stamp <= end:
                    raise ValueError("child and parent clocks disagree")
                stages.append(dict(stage=SIGNALS[stage], since_spawn_ns=stamp-start, user_us=user,
                                   sys_us=system, voluntary=voluntary, involuntary=involuntary))
            names = [s["stage"] for s in stages]
            expected_ids = list(range(1, 11)) if argv[0].endswith("KScriptLean") else list(range(21, 27))
            if names != [SIGNALS[i] for i in expected_ids]:
                raise ValueError(f"Missing or reordered stage data: {names!r}")
            sample["stages"] = stages
        return sample


def summarize(rows):
    for name in rows[0]:
        samples = [r[name] for r in rows]
        wall = statistics.median(s["wall_ns"]/1e6 for s in samples)
        cpu = statistics.median((s["user_us"]+s["sys_us"])/1000 for s in samples)
        residual = statistics.median(s["wall_ns"]/1e6-(s["user_us"]+s["sys_us"])/1000 for s in samples)
        vol, invol = (statistics.median(s[k] for s in samples) for k in ("voluntary","involuntary"))
        print(f"{name:<33} wall {wall:8.3f} ms  CPU {cpu:8.3f} ms  wall–CPU {residual:8.3f} ms  switches {vol}/{invol}")
        parent = [f"{key.removesuffix('_ns')} {statistics.median(s[key] for s in samples)/1e6:.3f} ms"
                  for key in ("spawn_ns", "parent_after_reap_ns", "first_stdout_ns", "stdout_eof_ns")
                  if key in samples[0]]
        print("  " + ", ".join(parent))
        if "stages" in samples[0]:
            for i, stage in enumerate(samples[0]["stages"]):
                def segment(s):
                    end = s["stages"][i]
                    start = s["stages"][i-1] if i else dict(since_spawn_ns=0, user_us=0, sys_us=0)
                    return ((end["since_spawn_ns"]-start["since_spawn_ns"])/1e6,
                            (end["user_us"] + end["sys_us"] - start["user_us"] - start["sys_us"])/1000)
                values = [segment(s) for s in samples]
                print(f"  to {stage['stage']:<32} wall {statistics.median(v[0] for v in values):8.3f} ms"
                      f"  CPU {statistics.median(v[1] for v in values):8.3f} ms")
            tail = [s["wall_ns"]/1e6 - s["stages"][-1]["since_spawn_ns"]/1e6 for s in samples]
            print(f"  final marker to reap               wall {statistics.median(tail):8.3f} ms")
    for mode in ("popen-pipe-timeout","popen-file-timeout","popen-pipe-block","spawn-file","spawn-pipe"):
        a, b = f"kscript-1/{mode}", f"node-1/{mode}"
        if a in rows[0]:
            deltas = [(r[a]["wall_ns"]-r[b]["wall_ns"])/1e6 for r in rows]
            print(f"{mode}: paired KScript minus Node {statistics.median(deltas):+.3f} ms, "
                  f"KScript faster in {sum(x < 0 for x in deltas)}/{len(deltas)} rounds")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--cli", type=Path, required=True)
    p.add_argument("--control", type=Path, required=True)
    p.add_argument("--addon", type=Path)
    p.add_argument("--report", type=Path, required=True)
    p.add_argument("--runs", type=int, default=101)
    args = p.parse_args()
    cli, control, report = (path.resolve() for path in (args.cli, args.control, args.report))
    addon = args.addon.resolve() if args.addon else None
    node = shutil.which("node")
    if not node: p.error("Node required")
    signal.signal(signal.SIGALRM, timed_out)
    os.chdir(BENCH)
    with tempfile.TemporaryDirectory(prefix="intel-fib-") as temp:
        folder = Path(temp)
        original = (BENCH / "kscript/fib.kscript").read_text()
        warm = folder / "warm.kscript"
        warm.write_text(original.replace("echo @fib(30)", "\n".join(["echo @fib(30)"] * 5)))
        declaration = (BENCH / "node/fib.js").read_text().split("console.log")[0]
        if "function fib(" not in declaration: raise ValueError("missing fib declaration")
        workloads = {}
        for times in (1, 5):
            ks_script = "kscript/fib.kscript" if times == 1 else str(warm)
            js = folder / f"warm-{times}.js"
            if addon:
                js.write_text(f"const mark=require({json.dumps(str(addon))});mark(21);\n" + declaration +
                              f"for(let i=0;i<{times};++i){{const v=fib(30);if(i===0)mark(22);if(i==={times-1})mark(23);console.log(v);}}\n"
                              "mark(24);process.once('beforeExit',()=>mark(25));process.once('exit',()=>mark(26));\n")
            else:
                js.write_text(declaration + "console.log(fib(30));\n" * times)
            js_script = str(js) if addon or times == 5 else "node/fib.js"
            workloads[f"kscript-{times}"] = ([str(cli),ks_script], b"832040\n"*times)
            workloads[f"node-{times}"] = ([node,js_script], b"832040\n"*times)
        control_answer = b"1067173369\n"
        workloads["native-control"] = ([str(control)],control_answer)
        modes = ["spawn-file"] if addon else ["popen-pipe-timeout","popen-file-timeout","popen-pipe-block","spawn-file","spawn-pipe"]
        cases = [(name,mode) for name in workloads for mode in modes
                 if (not addon or name != "native-control") and (not name.endswith("-5") or mode == "spawn-file")]
        rng = random.Random(6501)
        rows = []
        for _ in range(args.runs):
            row = {}
            for name, mode in rng.sample(cases, len(cases)):
                cmd, expected = workloads[name]
                signal.alarm(120)
                try:
                    sample = (spawn(cmd, expected, pipe=mode=="spawn-pipe", marked=bool(addon))
                              if mode.startswith("spawn") else popen(cmd, expected, mode))
                finally:
                    signal.alarm(0)
                row[f"{name}/{mode}"] = sample
            rows.append(row)
        summarize(rows)
        report.write_text(json.dumps({"commit":os.getenv("GITHUB_SHA"),"platform":platform.platform(),"python":platform.python_version(),
                                     "node":subprocess.check_output([node,"--version"],text=True).strip(),"runs":args.runs,"seed":6501,
                                     "image_version":os.getenv("ImageVersion"),"rounds":rows},indent=2) + "\n")


if __name__=="__main__": main()
