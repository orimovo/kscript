"""Independent fresh launch timing for prefixes of the original strings workload."""
from pathlib import Path
import json
import random
import statistics
import subprocess
import sys
import tempfile
import time

benchmarks = Path(__file__).parent
executable = Path(sys.argv[1]).resolve()
report = Path(sys.argv[2])
program = (benchmarks / "kscript/strings.kscript").read_text()
before_split, after_split = program.split("$words = ", 1)
split_before_sum = "$words = " + after_split.split("$letters = ", 1)[0]
cases = {
    "startup": ("echo 1\n", "1"),
    "build": (before_split + "echo $text->count()\n", "1380000"),
    "split": (before_split + split_before_sum + "echo $words->count()\n", "200000"),
    "sum": (program.rsplit("\necho ", 1)[0] + "\necho $letters\n", "1180000"),
    "whole": (program, "200000 1180000 true"),
}
rng = random.Random(6501)
samples = {name: [] for name in cases}
with tempfile.TemporaryDirectory() as temp:
    for name, (source, _) in cases.items():
        Path(temp, f"{name}.kscript").write_text(source)
    for round_index in range(53):
        for name in rng.sample(list(cases), len(cases)):
            start = time.monotonic_ns()
            out = subprocess.check_output([executable, Path(temp, f"{name}.kscript")], timeout=30)
            elapsed = (time.monotonic_ns() - start) / 1_000_000
            if out.decode().strip() != cases[name][1]:
                raise ValueError(f"{name}: {out!r}")
            if round_index >= 2:
                samples[name].append(elapsed)
report.write_text(json.dumps(samples, indent=2) + "\n")
for name, elapsed in samples.items():
    print(f"{name:15} {statistics.median(elapsed):.3f} ms")
