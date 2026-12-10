import json, statistics, subprocess, sys, time
from pathlib import Path
exe = Path(sys.argv[1]).resolve()
script = Path(sys.argv[2]).resolve()
output = Path(sys.argv[3])
names = ['parent-to-ELF-preinit', 'ELF-constructors', 'RhInitialize', 'register-OS-module', 'InitializeModules', 'transition-to-managed-main', 'managed-main-and-script', 'exit-and-reap']
data = []
for i in range(103):
    start = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
    p = subprocess.run([exe, script], capture_output=True, timeout=30)
    end = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
    assert p.returncode == 0 and p.stdout.strip() == b'hello', (p.returncode,p.stdout,p.stderr)
    marks = [start, *map(int,p.stderr.split()), end]
    assert len(marks)==len(names)+1 and all(a<=b for a,b in zip(marks,marks[1:])),marks
    if i>=2:
        data.append([(b-a)/1e6 for a,b in zip(marks,marks[1:])])
output.write_text(json.dumps({'columns':names,'samples_ms':data},indent=1))
for i, n in enumerate(names):
    print(f'{n:30s} {statistics.median(r[i] for r in data):.4f} ms')
