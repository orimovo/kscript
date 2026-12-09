#!/usr/bin/env python3
"""Makes failed tests easy to find in a CI run, from the files the test assemblies write to KSCRIPT_TEST_TIMES_DIR
(TimeLimitFramework): one <assembly>.failures.jsonl per assembly, a JSON line per failed test.

For each failure it
  - prints a "Failed tests" block (name, message, where, stack) at the end of the log, after dotnet test's own output;
  - adds an error annotation on the test's own line, so it shows on the run's page and in the pull request's files;
  - adds a table of them to the job summary ($GITHUB_STEP_SUMMARY), with the full messages below it.

It prints nothing and exits 0 when no test failed. Usage: test-failures.py <folder> [job name]
"""
import glob
import html
import json
import os
import re
import sys

# Windows runners print in cp1252, which has no ✓ or ✗: a test's message would stop this script instead of showing.
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
sys.stderr.reconfigure(encoding="utf-8", errors="replace")

folder = sys.argv[1]
job = sys.argv[2] if len(sys.argv) > 2 else ""
workspace = os.environ.get("GITHUB_WORKSPACE", os.getcwd()).replace("\\", "/").rstrip("/") + "/"

failures = []
for path in sorted(glob.glob(os.path.join(folder, "*.failures.jsonl"))):
    assembly = os.path.basename(path)[: -len(".failures.jsonl")]
    with open(path, encoding="utf-8") as f:
        for line in f:
            if line.strip():
                failure = json.loads(line)
                failure["assembly"] = assembly
                failures.append(failure)
if not failures:
    sys.exit(0)

FRAME = re.compile(r"^\s*at (?P<method>[^(]+)\(.*\) in (?P<file>.+):line (?P<line>\d+)\s*$")


def where(failure):
    """The file and line of the test method itself in the stack (not a helper it called), else the first frame in
    the repository, as a path from the repository's root; (None, None) when the stack has neither."""
    name = failure["name"].split("(", 1)[0]
    frames = []
    for text in failure.get("stack", "").splitlines():
        m = FRAME.match(text)
        if not m:
            continue
        file = m.group("file").replace("\\", "/")
        if file.lower().startswith(workspace.lower()):
            frames.append((m.group("method").strip(), file[len(workspace):], int(m.group("line"))))
    for method, file, line in frames:
        if method == name:
            return file, line
    return (frames[0][1], frames[0][2]) if frames else (None, None)


def escape_data(text):
    return text.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")


def escape_property(text):
    return escape_data(text).replace(":", "%3A").replace(",", "%2C")


bar = "=" * 100
print(bar)
print(f"{len(failures)} failed test{'s' if len(failures) != 1 else ''}{' in ' + job if job else ''}:")
print(bar)
for i, failure in enumerate(failures, 1):
    file, line = where(failure)
    print(f"\n{i}. {failure['name']}")
    if file:
        print(f"   at {file}:{line}")
    print("   " + failure["message"].strip().replace("\n", "\n   "))
    if failure.get("stack"):
        print("\n   Stack trace:\n" + "\n".join("     " + l.strip() for l in failure["stack"].strip().splitlines()))
    if failure.get("output", "").strip():
        print("\n   Output:\n     " + failure["output"].strip().replace("\n", "\n     "))
print()
print(bar)

# GitHub shows at most 10 error annotations a step; the summary below has every failure.
for failure in failures[:10]:
    file, line = where(failure)
    location = f"file={escape_property(file)},line={line}," if file else ""
    print(f"::error {location}title={escape_property('Failed: ' + failure['name'][:200])}::{escape_data(failure['message'].strip())}")

summary = os.environ.get("GITHUB_STEP_SUMMARY")
if summary:
    def cell(text):
        return text.replace("|", "\\|").replace("\n", " ").strip()

    with open(summary, "a", encoding="utf-8") as out:
        out.write(f"### ❌ {len(failures)} failed test{'s' if len(failures) != 1 else ''}{' in ' + job if job else ''}\n\n")
        out.write("| Test | Where | Message |\n|---|---|---|\n")
        for failure in failures:
            file, line = where(failure)
            # The whole message on one line (most say what was expected on the first and what came on the next).
            message = " · ".join(l.strip() for l in failure["message"].strip().splitlines() if l.strip())
            out.write(f"| `{cell(failure['name'])}` | {f'`{file}:{line}`' if file else ''} | {cell(message)[:300]} |\n")
        out.write("\n")
        for failure in failures:
            out.write(f"<details><summary><code>{html.escape(failure['name'])}</code></summary>\n\n```\n{failure['message'].strip()}\n```\n\n</details>\n\n")
