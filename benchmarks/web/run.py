#!/usr/bin/env python3
"""Load-tests the same three pages served by kscript serve, Node, PHP (nginx + PHP-FPM),
FastAPI (uvicorn) and Go.

  python3 benchmarks/web/run.py --kscript native=/path/to/kscript [--kscript jit="dotnet /path/KScript.dll"]
      [--only node,go] [--duration 10] [--connections 64] [--rounds 3] [--https]

Each server answers:
  /hello           a short text body
  /api/users/{id}  a small JSON object built from the path
  /page            an HTML page listing 100 items through the language's usual templates

--https serves and loads every page over HTTPS (TLS 1.3, one ECDSA P-256 certificate made for the run, kept-alive
connections as browsers use), for the servers that answer HTTPS themselves: kscript serve and Node (http and cluster).
Its table adds /hello on a new connection for every request, which is mostly the TLS handshake.

Needs wrk. PHP needs php-fpm8.3 and nginx; FastAPI needs `pip install fastapi uvicorn uvloop httptools jinja2`.
A server whose program is missing is skipped. Every server and wrk share this machine, so compare servers within one
run, not across machines. A shared machine also drifts by several percent from one minute to the next, so each server
runs --rounds times, taking turns (every server once, then every server again), and the table gives each page's median
round: one server's numbers never all come from a busier minute than another's.
"""
import argparse, os, re, shlex, shutil, signal, socket, subprocess, sys, tempfile, time, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
PAGES = ['/hello', '/api/users/42', '/page']


SCHEME = 'http'


def wait_for(port, timeout=30):
    import ssl
    unverified = ssl._create_unverified_context()
    end = time.time() + timeout
    while time.time() < end:
        try:
            urllib.request.urlopen(f'{SCHEME}://127.0.0.1:{port}/hello', timeout=2, context=unverified).read()
            return True
        except Exception:
            time.sleep(0.2)
    return False


def certificate(tmp):
    """A self-signed ECDSA P-256 certificate for 127.0.0.1, as PEM files, for --https."""
    cert, key = os.path.join(tmp, 'cert.pem'), os.path.join(tmp, 'key.pem')
    subprocess.run(['openssl', 'req', '-x509', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:prime256v1', '-nodes',
                    '-keyout', key, '-out', cert, '-days', '2', '-subj', '/CN=127.0.0.1', '-addext', 'subjectAltName=IP:127.0.0.1'],
                   check=True, capture_output=True)
    return cert, key


# kscript's own settings for a server: a secret, and the young generation size, call-counting delay and collector the
# installed kscript gives the JIT runtime it hands kscript serve to (JitHandover), so a JIT build run here directly
# measures what installs run. The heap count is the most JitHandover gives, as this machine has 4 processors or more.
KSCRIPT_ENV = {'KSCRIPT_SECRET': 'x' * 40, 'DOTNET_GCgen0size': '2000000', 'DOTNET_TC_CallCountingDelayMs': '0',
               'DOTNET_gcServer': '1', 'DOTNET_GCDynamicAdaptationMode': '0', 'DOTNET_GCHeapCount': '4'}


def servers(args):
    tmp = tempfile.mkdtemp(prefix='webbench')
    if args.https:
        cert, key = certificate(tmp)
        # The same site, with serve.https naming the certificate: plain HTTP moves to a port nobody loads.
        site = os.path.join(tmp, 'kscript')
        shutil.copytree(os.path.join(HERE, 'kscript'), site)
        with open(os.path.join(site, 'kscript.json'), 'w') as f:
            f.write('{ "name": "web-bench", "serve": { "https": { "port": 8101, "cert": "%s", "key": "%s" } } }\n' % (cert, key))
        for name, command in args.kscript:
            yield f'kscript {name}', 8101, [shlex.split(command) + ['serve', site, '--port', '8111', '--no-reload', '--env', 'production']], \
                KSCRIPT_ENV
        if shutil.which('node'):
            tls = {'PORT': '8102', 'CERT': cert, 'KEY': key}
            yield 'node', 8102, [['node', os.path.join(HERE, 'node', 'server.js')]], tls
            yield f'node cluster ({os.cpu_count()})', 8102, [['node', os.path.join(HERE, 'node', 'server.js')]], {**tls, 'WORKERS': str(os.cpu_count())}
        return
    for name, command in args.kscript:
        yield f'kscript {name}', 8101, [shlex.split(command) + ['serve', os.path.join(HERE, 'kscript'), '--port', '8101',
                                                                  '--no-reload', '--env', 'production']], KSCRIPT_ENV
    if shutil.which('node'):
        yield 'node', 8102, [['node', os.path.join(HERE, 'node', 'server.js')]], {'PORT': '8102'}
        yield f'node cluster ({os.cpu_count()})', 8102, [['node', os.path.join(HERE, 'node', 'server.js')]], {'PORT': '8102', 'WORKERS': str(os.cpu_count())}
    fpm, nginx = shutil.which('php-fpm8.3') or shutil.which('php-fpm'), shutil.which('nginx')
    if fpm and nginx:
        conf = os.path.join(tmp, 'nginx.conf')
        with open(os.path.join(HERE, 'php', 'nginx.conf')) as f:
            text = f.read().replace('ROOT', os.path.join(HERE, 'php')).replace('PIDFILE', os.path.join(tmp, 'nginx.pid'))
        with open(conf, 'w') as f:
            f.write(text)
        pool = os.path.join(tmp, 'php-fpm.conf')
        with open(os.path.join(HERE, 'php', 'php-fpm.conf')) as f:
            text = f.read()
        fpm_command = [fpm, '-F', '-y', pool]
        if os.geteuid() == 0:
            # PHP-FPM won't run its pool as root without being told to.
            text += 'user = root\ngroup = root\n'
            fpm_command.append('-R')
        with open(pool, 'w') as f:
            f.write(text)
        yield 'php (nginx + fpm)', 8103, [fpm_command, [nginx, '-c', conf, '-e', '/dev/stderr']], {}
    try:
        import fastapi, uvicorn, uvloop, httptools, jinja2  # noqa: F401
        yield f'fastapi (uvicorn, {os.cpu_count()} workers)', 8105, [[sys.executable, os.path.join(HERE, 'python', 'app.py')]], \
            {'PORT': '8105', 'WORKERS': str(os.cpu_count())}
    except ImportError:
        pass
    if shutil.which('go'):
        binary = os.path.join(tmp, 'webbench-go')
        subprocess.run(['go', 'build', '-o', binary, '.'], cwd=os.path.join(HERE, 'go'), check=True)
        yield 'go', 8104, [[binary]], {'PORT': '8104'}


def memory_of(pids):
    """The resident memory (KB) and the number of processes of each server: the processes started and every process
    under them (Node's cluster workers, uvicorn's workers, PHP-FPM's pool and nginx's workers), all added up."""
    children, rss = {}, {}
    out = subprocess.run(['ps', '-e', '-o', 'pid=,ppid=,rss='], capture_output=True, text=True).stdout
    for line in out.splitlines():
        pid, ppid, kb = (int(x) for x in line.split())
        children.setdefault(ppid, []).append(pid)
        rss[pid] = kb
    seen, todo = set(), list(pids)
    while todo:
        pid = todo.pop()
        if pid in seen or pid not in rss:
            continue
        seen.add(pid)
        todo.extend(children.get(pid, []))
    return sum(rss[p] for p in seen), len(seen)


def wrk(port, page, seconds, connections, new_connections=False):
    close = ['-H', 'Connection: close'] if new_connections else []
    out = subprocess.run(['wrk', '-t', '2', '-c', str(connections), '-d', f'{seconds}s', '--latency', *close, f'{SCHEME}://127.0.0.1:{port}{page}'],
                         capture_output=True, text=True).stdout
    rps = float(re.search(r'Requests/sec:\s+([\d.]+)', out).group(1))
    def ms(label):
        m = re.search(rf'{label}\s+([\d.]+)(us|ms|s)', out)
        value, unit = float(m.group(1)), m.group(2)
        return value / 1000 if unit == 'us' else value * 1000 if unit == 's' else value
    errors = re.search(r'Non-2xx or 3xx responses: (\d+)', out)
    return rps, ms('50%'), ms('99%'), int(errors.group(1)) if errors else 0


def median_by_rate(results):
    """The middle result by requests a second (the lower middle one of an even count), latencies and all."""
    ordered = sorted(results, key=lambda r: r[0])
    return ordered[(len(ordered) - 1) // 2]


def measure(name, port, commands, env, runs, connections, duration):
    """Starts a server, loads each page (a 3 s warm-up, then the measured run), and stops it: (results, MB, processes)."""
    procs = [subprocess.Popen(c, env={**os.environ, **env}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                              cwd=HERE, start_new_session=True) for c in commands]
    try:
        if not wait_for(port):
            print(f'{name}: did not start', file=sys.stderr)
            return None
        results = []
        for page, new in runs:
            wrk(port, page, 3, connections, new)  # warm up
            results.append(wrk(port, page, duration, connections, new))
        kb, count = memory_of([p.pid for p in procs])
        return results, kb / 1024, count
    finally:
        for p in procs:
            try:
                os.killpg(p.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
        for p in procs:
            p.wait()
        time.sleep(1)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--kscript', action='append', default=[], type=lambda s: s.split('=', 1), help='name=command')
    parser.add_argument('--only', help='comma-separated server name prefixes')
    parser.add_argument('--duration', type=int, default=10)
    parser.add_argument('--connections', type=int, default=64)
    parser.add_argument('--rounds', type=int, default=3, help='runs of every server, taking turns; the table gives the median')
    parser.add_argument('--https', action='store_true', help='serve and load over HTTPS (kscript and Node only)')
    args = parser.parse_args()
    global SCHEME
    SCHEME = 'https' if args.https else 'http'
    # Over HTTPS, a fourth column: /hello with a new connection (a full TLS handshake) for every request.
    runs = [(page, False) for page in PAGES] + ([('/hello', True)] if args.https else [])
    columns = [page for page in PAGES] + (['/hello, new connection each'] if args.https else [])
    if not shutil.which('wrk'):
        sys.exit('wrk is needed: apt-get install wrk')
    chosen = [server for server in servers(args)
              if not args.only or any(server[0].startswith(p) for p in args.only.split(','))]
    rounds = {}  # name: [(results, memory MB, processes)] in round order
    for round_number in range(1, args.rounds + 1):
        for name, port, commands, env in chosen:
            measured = measure(name, port, commands, env, runs, args.connections, args.duration)
            if measured is None:
                continue
            rounds.setdefault(name, []).append(measured)
            results, memory, count = measured
            print(f'{name} (round {round_number}): ' + ', '.join(f'{p} {r[0]:,.0f}/s' for p, r in zip(columns, results))
                  + f', {memory:.0f} MB in {count} processes', file=sys.stderr)
    rows = []
    for name, _, _, _ in chosen:
        if name not in rounds:
            continue
        taken = rounds[name]
        # Each page's median round by requests a second (its latency with it), and the median memory.
        results = [median_by_rate([t[0][i] for t in taken]) for i in range(len(columns))]
        memory = sorted(t[1] for t in taken)[len(taken) // 2]
        rows.append((name, results, memory, taken[-1][2]))
    print(f'\nRequests per second (p50 / p99 latency){" over HTTPS" if args.https else ""}, {args.connections} connections, {args.duration} s each, '
          f'median of {args.rounds} rounds, {os.cpu_count()} cores\n')
    print('| server | ' + ' | '.join(columns) + ' | memory (all processes) | processes |')
    print('|---' * (len(columns) + 3) + '|')
    for name, results, memory, count in rows:
        cells = [f'{r[0]:,.0f} ({r[1]:.1f} / {r[2]:.1f} ms)' + (f' {r[3]} errors' if r[3] else '') for r in results]
        print(f'| {name} | ' + ' | '.join(cells) + f' | {memory:.0f} MB | {count} |')


if __name__ == '__main__':
    main()
