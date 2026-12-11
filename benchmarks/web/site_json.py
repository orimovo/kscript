#!/usr/bin/env python3
"""Writes one run of run.py into the website's benchmark data (site/_data/benchmarks.json).

  python3 benchmarks/web/run.py --kscript kscript=/path/to/kscript | tee run.txt
  python3 benchmarks/web/site_json.py --kscript-version 0.68.0 --run URL < run.txt

Run it on the machine that ran the benchmark, straight after: it reads the machine (CPU, cores, memory, OS) and the
versions of wrk, Node, PHP, nginx and the FastAPI packages from there. It takes the results, memory and process
counts from run.py's table, and keeps everything else in the file (names, which servers get bars, setup wording),
changing only the version numbers and core counts inside each setup.
"""
import argparse, datetime, json, os, platform, re, subprocess, sys
from importlib import metadata

HERE = os.path.dirname(os.path.abspath(__file__))
SITE_JSON = os.path.join(HERE, '..', '..', 'site', '_data', 'benchmarks.json')
PAGES = {'/hello': 'hello', '/api/users/42': 'api', '/page': 'page'}


def server_id(name):
    """The site's id for a row of run.py's table."""
    if name.startswith('kscript'):
        return 'kscript'
    if name.startswith('node cluster'):
        return 'node_cluster'
    if name == 'node':
        return 'node'
    if name.startswith('php'):
        return 'php'
    if name.startswith('fastapi'):
        return 'fastapi'
    if name == 'go':
        return 'go'
    sys.exit(f'unknown server in the table: {name}')


def table(text):
    """{id: (results by page, memory MB, processes)} from run.py's markdown table."""
    lines = [line for line in text.splitlines() if line.startswith('|')]
    if len(lines) < 3:
        sys.exit("no results table in the input: pipe run.py's output in")
    columns = [c.strip() for c in lines[0].strip('|').split('|')]
    pages = [PAGES[c] for c in columns[1:] if c in PAGES]
    rows = {}
    for line in lines[2:]:
        cells = [c.strip() for c in line.strip('|').split('|')]
        results = {}
        for page, cell in zip(pages, cells[1:]):
            m = re.fullmatch(r'([\d,]+) \(([\d.]+) / ([\d.]+) ms\)', cell)
            if not m:
                sys.exit(f'{cells[0]} {page}: not a clean result ({cell}); a run with errors is not published')
            results[page] = {'rps': int(m.group(1).replace(',', '')), 'p50': float(m.group(2)), 'p99': float(m.group(3))}
        memory = int(re.fullmatch(r'(\d+) MB', cells[-2]).group(1))
        rows[server_id(cells[0])] = (results, memory, int(cells[-1]))
    return rows


def output(*command):
    run = subprocess.run(command, capture_output=True, text=True)
    return run.stdout + run.stderr


def version(pattern, text):
    m = re.search(pattern, text)
    if not m:
        sys.exit(f'no version matching {pattern!r} in: {text!r}')
    return m.group(1)


def machine():
    cpu = version(r'model name\s*:\s*(.+)', open('/proc/cpuinfo').read())
    # "AMD EPYC 7763 64-Core Processor" names the host's chip, not this machine's share of it.
    cpu = re.sub(r'\((R|TM)\)|\bCPU\b|\d+-Core|\bProcessor\b', '', cpu)
    cpu = re.sub(r'\s+', ' ', cpu).strip()
    kb = int(version(r'MemTotal:\s+(\d+) kB', open('/proc/meminfo').read()))
    os_name = version(r'PRETTY_NAME="([^"]+)"', open('/etc/os-release').read())
    kernel = '.'.join(platform.release().split('.')[:2])
    return {'cpu': f'{cpu} cloud virtual machine', 'cores': os.cpu_count(),
            'memory': f'{round(kb / 1024 / 1024)} GB', 'os': f'{os_name}, Linux {kernel}'}


def versions():
    return {
        'wrk': version(r'wrk (?:debian/)?(\d+\.\d+\.\d+)', output('wrk', '-v')),
        'node': version(r'v(\d[\w.]*)', output('node', '--version')),
        'php': version(r'PHP (\d[\w.]*)', output('php-fpm8.3', '-v')),
        'nginx': version(r'nginx/(\d[\w.]*)', output('nginx', '-v')),
        'python': platform.python_version(),
        **{p: metadata.version(p) for p in ['fastapi', 'uvicorn', 'uvloop', 'httptools', 'pydantic', 'jinja2']},
    }


def setup_text(server, v, cores):
    """The setup wording with this run's version numbers and core counts in place of the last run's."""
    text = server['setup']
    swaps = {
        'fastapi': [(r'Python [\d.]+', f'Python {v["python"]}'), (r'uvicorn [\d.]+', f'uvicorn {v["uvicorn"]}'),
                    (r'uvloop [\d.]+', f'uvloop {v["uvloop"]}'), (r'httptools [\d.]+', f'httptools {v["httptools"]}'),
                    (r'Pydantic [\d.]+', f'Pydantic {v["pydantic"]}'), (r'Jinja2 [\d.]+', f'Jinja2 {v["jinja2"]}'),
                    (r'\d+ worker processes', f'{cores} worker processes')],
        'php': [(r'nginx [\d.]+', f'nginx {v["nginx"]}')],
        'node_cluster': [(r'\(\d+ here\)', f'({cores} here)'), (r'all \d+ processes', f'all {cores + 1} processes')],
    }
    for pattern, replacement in swaps.get(server['id'], []):
        text, count = re.subn(pattern, replacement, text)
        if count != 1:
            sys.exit(f'{server["id"]} setup: expected one {pattern!r}')
    return text


def dump(data):
    text = json.dumps(data, indent=2, ensure_ascii=False)
    # Keep the file's layout: each page and each result on one line.
    return re.sub(r'(?m)^( {4,}(?:"\w+": )?)\{\n([^{}\[\]]*?)\n\s*\}',
                  lambda m: m.group(1) + '{ ' + ', '.join(line.strip().rstrip(',') for line in m.group(2).splitlines()) + ' }',
                  text) + '\n'


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--kscript-version', required=True, help='the released kscript that was measured, such as 0.68.0')
    parser.add_argument('--run', help="the link to this run's output, such as a GitHub Actions run")
    parser.add_argument('--json', default=SITE_JSON)
    args = parser.parse_args()
    rows = table(sys.stdin.read())
    with open(args.json) as f:
        data = json.load(f)
    v, cores = versions(), os.cpu_count()
    data['measured'] = datetime.date.today().isoformat()
    if args.run:
        data['run'] = args.run
    data['machine'] = machine()
    data['load']['tool'] = f'wrk {v["wrk"]}'
    own = {'kscript': args.kscript_version.lstrip('v'), 'fastapi': v['fastapi'], 'php': v['php'],
           'node': v['node'], 'node_cluster': v['node']}
    for server in data['servers']:
        if server['id'] not in rows:
            sys.exit(f'{server["id"]} is not in this run')
        results, memory, processes = rows[server['id']]
        server.update(version=own[server['id']], setup=setup_text(server, v, cores), memory_mb=memory,
                      processes=processes, results=results)
    with open(args.json, 'w') as f:
        f.write(dump(data))
    # The homepage's lede (home.bench.title and lede in site/locales) says KScript has the most requests per
    # second and the lowest p99 on every page: say so when this run doesn't bear that out.
    kscript = rows['kscript'][0]
    for page, result in kscript.items():
        others = [r[0][page] for i, r in rows.items() if i != 'kscript' and page in r[0]]
        if any(o['rps'] >= result['rps'] or o['p99'] < result['p99'] for o in others):
            print(f'warning: KScript is not first on {page}: reword home.bench.title and lede in site/locales', file=sys.stderr)


if __name__ == '__main__':
    main()
