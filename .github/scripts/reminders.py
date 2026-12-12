#!/usr/bin/env python3
"""Reminders kept in .github/reminders.json: a check to run every day, and what to do once its answer changes.

Each reminder is an object with:
  id       a name for it: lower-case words joined by hyphens, unique in the file
  check    a shell command (bash, from the repository's root, with GH_TOKEN for gh). Its output is what `expect` reads:
           stdout and stderr together, trimmed. A command that exits non-zero fails the run rather than the reminder.
  expect   a regular expression (Python syntax) searched for in the output
  match    "pass" when a match means all is well and no match means the reminder is due, or "fail" when a match
           means it is due
  files    the files in this repository it is about: paths, or globs such as "docs/*.md", each matching a file
  message  what to do once it is due (Markdown). Placeholders: {id}, {output} (the check's output), {match} (the whole
           match, empty when nothing matched), {1}, {2}... (its numbered groups) and {name} for a named group (?P<name>...).
           Write {{ and }} for braces.

  reminders.py check          checks the file without running anything (CI runs this on every pull request)
  reminders.py run [--pr N]   runs every check; for each reminder that is due, opens its issue once and comments
                              once on every open pull request (or only pull request N) that changes one of its files

Environment for run: GH_REPO (owner/name) and GH_TOKEN, which writes issues and pull request comments. DRY_RUN=1 only
prints what it would do.
"""
import datetime, fnmatch, json, os, re, subprocess, sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
FILE = os.path.join(ROOT, '.github', 'reminders.json')
ID = re.compile(r'^[a-z0-9]+(-[a-z0-9]+)*$')


def tracked_files():
    out = subprocess.run(['git', 'ls-files'], cwd=ROOT, capture_output=True, text=True, check=True).stdout
    return out.splitlines()


def load():
    with open(FILE, encoding='utf-8') as f:
        return json.load(f)


def check_pattern(r, where, found):
    pattern = None
    if not isinstance(r.get('expect'), str):
        found.append(f'{where}: "expect" must be a regular expression.')
    else:
        try:
            pattern = re.compile(r['expect'])
        except re.error as e:
            found.append(f'{where}: "expect" is not a regular expression: {e}.')
    if r.get('match') not in ('pass', 'fail'):
        found.append(f'{where}: "match" must be "pass" or "fail".')
    if isinstance(r.get('message'), str) and pattern is not None:
        try:
            fill(r['message'], r.get('id', ''), '', None, pattern)
        except (KeyError, IndexError, ValueError) as e:
            found.append(f'{where}: "message" has a placeholder the check can\'t fill: {e}.')


def check_paths(r, where, files, found):
    paths = r.get('files')
    if not isinstance(paths, list) or not paths or not all(isinstance(p, str) and p for p in paths):
        found.append(f'{where}: "files" must be a list of paths or globs.')
    else:
        for p in paths:
            if not any(fnmatch.fnmatchcase(f, p) for f in files):
                found.append(f'{where}: no file in the repository matches "{p}".')


def problems(data, files):
    """Everything wrong with the file, as sentences."""
    found = []
    if not isinstance(data, dict) or not isinstance(data.get('reminders'), list):
        return ['The file must be an object with a "reminders" list.']
    extra = set(data) - {'$comment', 'reminders'}
    if extra:
        found.append(f'Unknown top-level keys: {", ".join(sorted(extra))}.')
    seen = set()
    for i, r in enumerate(data['reminders']):
        where = f'Reminder {i + 1}'
        if not isinstance(r, dict):
            found.append(f'{where} must be an object.')
            continue
        rid = r.get('id')
        if not isinstance(rid, str) or not ID.match(rid):
            found.append(f'{where}: "id" must be lower-case words joined by hyphens.')
        else:
            where = f'Reminder "{rid}"'
            if rid in seen:
                found.append(f'{where} appears twice.')
            seen.add(rid)
        extra = set(r) - {'id', 'check', 'expect', 'match', 'files', 'message'}
        if extra:
            found.append(f'{where}: unknown keys {", ".join(sorted(extra))}.')
        if not isinstance(r.get('check'), str) or not r['check'].strip():
            found.append(f'{where}: "check" must be a shell command.')
        check_pattern(r, where, found)
        check_paths(r, where, files, found)
        if not isinstance(r.get('message'), str) or not r['message'].strip():
            found.append(f'{where}: "message" must say what to do.')
    return found


def gh(*args, data=None):
    """gh api, its JSON answer (None for an empty one)."""
    out = subprocess.run(['gh', 'api', *args], input=data, capture_output=True, text=True, check=True).stdout
    return json.loads(out) if out.strip() else None


def fill(message, rid, output, found, pattern):
    """The message with its placeholders filled from the check's output and the match (None when nothing matched)."""
    groups = list(found.groups()) if found else [None] * pattern.groups
    named = found.groupdict() if found else {name: None for name in pattern.groupindex}
    values = {'id': rid, 'output': output, 'match': found.group(0) if found else ''}
    values.update({name: value or '' for name, value in named.items()})
    numbered = [''] + [g or '' for g in groups]
    return message.format(*numbered, **values)


def result(r):
    """Whether the reminder is due, and its message filled in."""
    done = subprocess.run(['bash', '-c', r['check']], cwd=ROOT, capture_output=True, text=True, timeout=120)
    output = (done.stdout + done.stderr).strip()
    if done.returncode != 0:
        raise RuntimeError(f'the check exited with {done.returncode}: {output}')
    pattern = re.compile(r['expect'])
    found = pattern.search(output)
    is_due = bool(found) == (r['match'] == 'fail')
    return is_due, output, fill(r['message'], r['id'], output, found, pattern)


def pages(path):
    page = 1
    while True:
        items = gh(f'{path}{"&" if "?" in path else "?"}per_page=100&page={page}')
        yield from items
        if len(items) < 100:
            return
        page += 1


def act(say, *args, data=None):
    if os.environ.get('DRY_RUN') == '1':
        say('would: gh api ' + ' '.join(args))
    else:
        gh(*args, data=data)


def run(only_pr):
    repo = os.environ['GH_REPO']
    data = load()
    wrong = problems(data, tracked_files())
    if wrong:
        sys.exit('\n'.join(wrong))
    pulls = None
    failed = False
    for r in data['reminders']:
        say = lambda text, rid=r['id']: print(f'{rid}: {text}')
        try:
            is_due, output, message = result(r)
        except Exception as e:
            print(f'::error title=Reminder {r["id"]}::{e}')
            failed = True
            continue
        if not is_due:
            say(f'not due ({output[:200]})')
            continue
        mark = f'<!-- reminder:{r["id"]} -->'
        body = f'{mark}\n**Reminder `{r["id"]}`**\n\n{message}\n\nFiles: ' + ', '.join(f'`{p}`' for p in r['files']) + \
            '\n\n_From .github/reminders.json: delete the reminder once this is done._'
        # One issue for it, ever: open or closed, an issue with its mark means it is known.
        title = f'Reminder: {r["id"]}'
        known = gh('-X', 'GET', 'search/issues', '-f', f'q=repo:{repo} is:issue in:title "{title}"')['items']
        if any(i['title'] == title for i in known):
            say('issue already open')
        else:
            act(say, f'repos/{repo}/issues', '--input', '-', data=json.dumps({'title': title, 'body': body}))
            say('opened its issue')
        # And once on each open pull request that changes one of its files.
        if pulls is None:
            pulls = [only_pr] if only_pr else [p['number'] for p in pages(f'repos/{repo}/pulls?state=open')]
        for n in pulls:
            changed = [f['filename'] for f in pages(f'repos/{repo}/pulls/{n}/files')]
            if not any(fnmatch.fnmatchcase(f, p) for f in changed for p in r['files']):
                continue
            if any(mark in (c.get('body') or '') for c in pages(f'repos/{repo}/issues/{n}/comments')):
                continue
            act(say, f'repos/{repo}/issues/{n}/comments', '--input', '-', data=json.dumps({'body': body}))
            say(f'commented on #{n}')
    if failed:
        sys.exit(1)


def main():
    args = sys.argv[1:]
    if args[:1] == ['check']:
        wrong = problems(load(), tracked_files())
        for line in wrong:
            print(f'::error file=.github/reminders.json::{line}')
        if wrong:
            sys.exit(1)
        print(f'{len(load()["reminders"])} reminders, all well formed.')
    elif args[:1] == ['run']:
        only = int(args[2]) if args[1:2] == ['--pr'] and len(args) > 2 and args[2] else None
        run(only)
    else:
        sys.exit(__doc__)


if __name__ == '__main__':
    main()
