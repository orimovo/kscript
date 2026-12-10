import json
import os
import random
import shutil
import statistics
import subprocess
import sys
import time
from pathlib import Path

out = Path(sys.argv[1]).resolve()
hello = Path("benchmarks/kscript/hello.kscript").resolve()
rng = random.Random(9513)
commands = {name: [str(out / name / "KScriptLean"), str(hello)]
            for name in ["baseline-false", "baseline-true", "nofrozen-false", "nofrozen-true"]}
php = shutil.which("php")
if php:
    commands["php"] = [php, str(Path("benchmarks/php/hello.php").resolve())]
labels = ["spawn through ELF loader", "ELF constructors", "RhInitialize", "register OS module", "type manager",
          "metadata and module arrays", "type-manager table", "GC statics", "frozen segment and initializers",
          "managed transition", "managed CLI", "exit and reap"]
samples = []
for round_ in range(106):
    names = list(commands)
    rng.shuffle(names)
    for name in names:
        before = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
        process = subprocess.run(commands[name], capture_output=True, timeout=30)
        after = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
        if process.returncode or process.stdout != b"hello\n":
            raise ValueError((name, process.returncode, process.stdout, process.stderr))
        row = {"variant": name, "round": round_, "wall_ms": (after-before)/1e6}
        if name.endswith("-true"):
            marks = list(map(int,process.stderr.split()))
            if len(marks)!=11:
                raise ValueError((name, process.stderr))
            row["marks_ns"] = [before, *marks, after]
            # A compiler can elide an entire optional section. Keep missing marks, don't infer phase timings.
            row["stages_ms"] = [(b-a)/1e6 if b>=a>0 else None for a,b in zip(row["marks_ns"],row["marks_ns"][1:])]
        elif process.stderr:
            raise ValueError((name,process.stderr))
        if round_ >= 5:
            samples.append(row)
(out/"samples.json").write_text(json.dumps({"clock":"CLOCK_MONOTONIC","columns":labels,"samples":samples}))
lines = []
for name in commands:
    rows = [r for r in samples if r["variant"] == name]
    lines.append(f"{name}: wall {statistics.median(r['wall_ms'] for r in rows):.4f} ms")
    if name.endswith("-true"):
        for i,label in enumerate(labels):
            available=[r["stages_ms"][i] for r in rows if r["stages_ms"][i] is not None]
            if available:
                lines.append(f"  {label}: {statistics.median(available):.4f} ms")
baseline={r["round"]:r["wall_ms"] for r in samples if r["variant"]=="baseline-false"}
diff=sorted(r["wall_ms"]-baseline[r["round"]] for r in samples if r["variant"]=="nofrozen-false")
lines.append(f"nofrozen minus baseline paired median {statistics.median(diff):.4f} ms, 95% sign interval [{diff[40]:.4f}, {diff[60]:.4f}]")
(out/"summary.txt").write_text("\n".join(lines)+"\n")
print("\n".join(lines))
