import json
import os
from pathlib import Path
import random
import shutil
import signal
import statistics
import subprocess
import sys
import tempfile
import time

binpath = Path(sys.argv[1])
report = Path(sys.argv[2]).resolve()
os.chdir(Path(__file__).parent)
expected = {"hello": "hello", "fib": "832040", "loop": "19999999",
            "strings": "200000 1180000 true", "lists": "1000000 749998500000 999999",
            "maps": "50000 5000000", "sieve": "148933", "json": "6640741 100000 14999850000",
            "files": "19999900000"}

def timeout(*_):
    raise TimeoutError

signal.signal(signal.SIGALRM, timeout)
rng = random.Random(16501)

def measure(name, w, temp):
    script = [str(binpath), f"kscript/{w}.kscript"]
    if name == "node":
        script = [shutil.which("node"), f"node/{w}.js"]
    env = dict(os.environ, NO_COLOR="1", TMPDIR=temp)
    env.pop("KSCRIPT_NO_NATIVE", None)
    if name == "typed":
        env["KSCRIPT_NO_NATIVE"] = "1"
    with tempfile.TemporaryFile() as out:
        t0 = time.monotonic_ns()
        pid = os.posix_spawn(script[0], script, env, file_actions=[
            (os.POSIX_SPAWN_DUP2, out.fileno(), 1)])
        signal.alarm(30)
        try:
            _, status, usage = os.wait4(pid, 0)
        except TimeoutError:
            os.kill(pid, signal.SIGKILL)
            os.wait4(pid, 0)
            raise
        finally:
            signal.alarm(0)
        wall = (time.monotonic_ns() - t0) / 1e6
        out.seek(0)
        answer = out.read().decode().strip()
        if status != 0 or answer != expected[w]:
            raise ValueError(f"{w}/{name}: {answer!r}, exit {status}")
        return {"wall_ms": wall, "cpu_ms": (usage.ru_utime + usage.ru_stime) * 1000,
                "involuntary": usage.ru_nivcsw, "output": answer}

results = {}
with tempfile.TemporaryDirectory() as temp:
    for name, answer in expected.items():
        kinds = ["native", "typed", "node"] if name == "fib" else ["native", "typed"]
        results[name] = [{k: measure(k, name, temp) for k in rng.sample(kinds, len(kinds))}
                         for _ in range(101 if name == "fib" else 15)]
        print(name, {k: {m: round(statistics.median(r[k][m] for r in results[name]), 3)
                        for m in ["wall_ms", "cpu_ms", "involuntary"]} for k in kinds}, flush=True)
report.write_text(json.dumps(results, indent=2) + "\n")
