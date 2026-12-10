import json
import os
from pathlib import Path
import random
import statistics
import sys
import tempfile
import time

build = Path(sys.argv[1]).resolve()
source = Path(sys.argv[2]).resolve()
output = Path(sys.argv[3]).resolve()
labels = ['spawn-to-preinit', 'native-constructors', 'RhInitialize', 'register-OS-module', 'prefault-hint',
          'create-type-manager', 'rehydrate-and-allocate-module-arrays', 'type-manager-indirection',
          'initialize-GC-statics', 'register-frozen-segment-and-initializers', 'enter-managed-main',
          'managed-main-and-script', 'exit-and-reap']
runs = {'release': [], 'probe-off': [], 'probe-prefault': []}
rng = random.Random(92071)
for i in range(104):
    order = list(runs)
    rng.shuffle(order)
    for name in order:
        executable = str(build / ('release' if name == 'release' else 'bin') / 'KScriptLean')
        env = os.environ | {'KS_PROBE_PREFAULT':'1' if name == 'probe-prefault' else '0'}
        with tempfile.TemporaryFile() as stdout, tempfile.TemporaryFile() as stderr:
            actions = [(os.POSIX_SPAWN_DUP2, stdout.fileno(), 1), (os.POSIX_SPAWN_DUP2, stderr.fileno(), 2)]
            start = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
            child = os.posix_spawn(executable, [executable, str(source)], env, file_actions=actions)
            _, status, usage = os.wait4(child, 0)
            end = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
            stdout.seek(0)
            stderr.seek(0)
            message = stderr.read()
            assert os.waitstatus_to_exitcode(status) == 0 and stdout.read().strip() == b'hello', (name, status, message)
        sample = {'wall':(end - start)/1e6, 'user':usage.ru_utime*1000, 'system':usage.ru_stime*1000,
                  'minor_faults':usage.ru_minflt, 'major_faults':usage.ru_majflt, 'rss_kib':usage.ru_maxrss}
        if name != 'release':
            *marks, result = map(int,message.split())
            assert result == (1 if name == 'probe-prefault' else 0), (name,result)
            points = [start,*marks,end]
            assert len(points) == len(labels)+1 and all(a<=b for a,b in zip(points,points[1:])),(name,points)
            sample.update({label:(b-a)/1e6 for label,a,b in zip(labels,points,points[1:])})
        else:
            assert not message, message
        if i>=3:runs[name].append(sample)
output.write_text(json.dumps(runs))
for name, records in runs.items():
    print(name)
    for key in records[0]:
        print(f'  {key:42} {statistics.median(row[key] for row in records):.4f}')
for lhs,rhs in [('probe-prefault','probe-off'),('probe-prefault','release')]:
    diffs=[a['wall']-b['wall'] for a,b in zip(runs[lhs], runs[rhs])]
    boot=sorted(statistics.median(rng.choices(diffs,k=len(diffs))) for _ in range(4000))
    print(f'{lhs} vs {rhs}, median paired wall delta {statistics.median(diffs):.4f}ms [95% CI {boot[100]:.4f}, {boot[-101]:.4f}]')
