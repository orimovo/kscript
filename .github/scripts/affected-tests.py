#!/usr/bin/env python3
"""Picks the C# test classes a pull request's changes are likely to affect, for the pull request's own quick check.
The merge queue's batch still runs every test, so this only has to find most breaks early, not all of them.

Reads the changed files (one per line) on stdin and writes, for GitHub Actions ($GITHUB_OUTPUT, else stdout):
  mode=all|some|none   all: run everything (a change to the build, CI or the tests' shared code, or too many picks);
                       some: run only `filter`; none: no test reads anything that changed.
  filter=...           a dotnet test --filter that runs the picked classes.
  classes=N            how many test classes were picked.
It prints each pick and why to stderr, for the log.

A test class is picked when:
  - its own file changed;
  - its file names a type (class, record, struct, interface, enum) that a changed C# file declares, or the changed
    file's name (Analyzer.Types.cs -> Analyzer);
  - its file names a changed file that isn't C# (a sample, a doc, a library script): by the file's name, or the
    folder it is in.
When more than half of all test classes are picked, it runs them all: that's no slower, and it misses nothing.

With a test map (--map, from .github/scripts/test-map.py: which methods each test class ran on master), a changed C#
file is matched by the code the tests actually run instead: every class that ran a method the change touches, even
through other code, is picked. Only a change the map can't place (a new file or method, a line outside any method)
falls back to the names above. The map's commit has to be in the checkout (git diff reads it).

Usage: git diff --name-only master... | affected-tests.py [--map test-map.json.gz]
"""
import gzip
import json
import os
import re
import subprocess
import sys

TEST_PROJECTS = ("KScript.Tests/", "KScript.Language.Tests/")

# Changes that can affect any test: the build, the test projects' shared code, and CI itself.
ALL = re.compile(
    r"^(Directory\.Build\.props|KScript\.sln|global\.json|nuget\.config|.*\.csproj"
    r"|\.github/workflows/ci[^/]*\.yml|\.github/scripts/affected-tests\.py)$",
    re.IGNORECASE,
)
# Files nothing in the tests reads (see the Changes job in ci.yml): docs-site pages, release notes and the like.
IGNORED = re.compile(r"^(\.github/|deploy/|site/|benchmarks/|LICENSE$|VERSION$|\.mergify\.yml$|install\.(sh|ps1)$)")

# Test code that every test of a project runs through.
GLOBAL_TEST_CODE = re.compile(r"/(AssemblyInfo|GlobalUsings|TimeLimitFramework|\w*WarmUp)\.cs$")

DECLARATION = re.compile(r"\b(?:class|record|struct|interface|enum)\s+([A-Z]\w+)")
TEST_CLASS = re.compile(r"\bclass\s+([A-Z]\w+)")
TEST_ATTRIBUTE = re.compile(r"\[(?:Fact|Theory)\b")


def read(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def test_files(root):
    """Every test source file: path -> (text, its test classes). A file with no [Fact]/[Theory] is shared code."""
    found = {}
    for project in TEST_PROJECTS:
        for folder, dirs, files in os.walk(os.path.join(root, project)):
            dirs[:] = [d for d in dirs if d not in ("bin", "obj")]
            for name in files:
                if name.endswith(".cs"):
                    path = os.path.relpath(os.path.join(folder, name), root).replace("\\", "/")
                    text = read(os.path.join(root, path))
                    classes = TEST_CLASS.findall(text) if TEST_ATTRIBUTE.search(text) else []
                    found[path] = (text, classes)
    return found


def words_for(path, root):
    """The names a test would use to reach a changed file, as (whole words, plain text to find)."""
    name = os.path.basename(path)
    stem = name.split(".")[0]
    if path.endswith(".cs"):
        # The file's own name, and what it declares unless it declares many (a file of shared models would pick
        # nearly every test by those names, which the "over half" rule then turns into all of them anyway).
        words = {stem}
        declared = set(DECLARATION.findall(read(os.path.join(root, path))))
        if len(declared) <= 3:
            words |= declared
        return {w for w in words if len(w) > 4}, set()
    words = {stem} if len(stem) > 5 else set()
    literals = {name}
    # Tests that walk a whole folder (every sample, every doc) name the folder rather than the file.
    top = path.split("/", 1)[0]
    if top in ("samples", "docs", "libraries", "Example Sites"):
        literals |= {f'"{top}', f"{top}/"}
    if path.startswith("editors/vscode/syntaxes/"):
        literals.add("syntaxes")
    if path.startswith("editors/vscode/") and not path.startswith(("editors/vscode/syntaxes/", "editors/vscode/README")):
        return set(), set()  # the extension's own code: its job tests it, no C# test reads it
    return words, literals


HUNK = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+\d+(?:,\d+)? @@")


def load_map(path):
    """The test map, or None when there isn't one or its commit isn't in this checkout."""
    if not path or not os.path.exists(path):
        return None
    with gzip.open(path, "rt", encoding="utf-8") as f:
        data = json.load(f)
    known = subprocess.run(["git", "cat-file", "-e", data["sha"] + "^{commit}"], capture_output=True).returncode == 0
    if not known:
        print(f"The test map's commit {data['sha'][:12]} isn't in this checkout: picking by names.", file=sys.stderr)
        return None
    print(f"Test map of {data['sha'][:12]} ({data['made']}): {len(data['classes'])} test classes.", file=sys.stderr)
    return data


def changed_lines(sha, path):
    """The lines of path at sha that changed since then, as (first, last) spans. An insertion between lines counts as
    touching both."""
    diff = subprocess.run(["git", "diff", "-U0", sha, "HEAD", "--", path], capture_output=True, text=True).stdout
    spans = []
    for line in diff.splitlines():
        m = HUNK.match(line)
        if m:
            start, count = int(m.group(1)), int(m.group(2) or "1")
            spans.append((start, start + count - 1) if count else (start, start + 1))
    return spans


def map_picks(test_map, path):
    """{class: why} for the test classes that ran a method of path that changed, and whether every change fell inside
    a method the map knows (False: the rest needs the names)."""
    methods = test_map["files"].get(path)
    if not methods:
        return {}, False
    picks, placed = {}, True
    for first, last in changed_lines(test_map["sha"], path):
        hit = [m for m in methods if m[0] <= last and first <= m[1]]
        if not hit:
            placed = False
        for start, end, users in hit:
            for u in users:
                picks.setdefault(test_map["classes"][u], f"it runs {path}:{start}-{end}")
    return picks, placed


def pick_by_name(path, root, tests, picked):
    words, literals = words_for(path, root)
    if not words and not literals:
        return
    pattern = re.compile(r"(?<![\w])(" + "|".join(re.escape(w) for w in sorted(words)) + r")(?![\w])") if words else None
    for test_path, (text, classes) in tests.items():
        if not classes:
            continue
        m = pattern.search(text) if pattern else None
        found = m.group(1) if m else next((l for l in sorted(literals) if l in text), None)
        if found:
            for c in classes:
                picked.setdefault(c, f"it names {found} ({path})")


def pick_changed_tests(changed, root, tests, test_map, picked):
    for path in changed:
        if ALL.match(path):
            return f"{path} can affect any test: every test."
        if path.startswith(TEST_PROJECTS):
            if path not in tests:
                continue  # deleted, or not C#
            text, classes = tests[path]
            if GLOBAL_TEST_CODE.search(path):
                return f"{path} sets up every test: every test."
            for c in classes:
                picked.setdefault(c, f"its file {path} changed")
            if classes:
                continue
            # Code some tests share (helpers, scenario lists): picked below by the names it declares.
        if IGNORED.match(path) and not path.startswith(TEST_PROJECTS):
            continue
        if test_map and path.endswith(".cs"):
            picks, placed = map_picks(test_map, path)
            for c, why in picks.items():
                picked.setdefault(c, why)
            if placed:
                continue
        pick_by_name(path, root, tests, picked)
    return None


def main():
    root = os.getcwd()
    map_path = sys.argv[sys.argv.index("--map") + 1] if "--map" in sys.argv else None
    changed = [line.strip() for line in sys.stdin if line.strip()]
    outputs = {}

    def done(mode, classes=(), why=""):
        outputs["mode"] = mode
        outputs["classes"] = str(len(classes))
        # A class from the map is its full name; one picked by name is its short name.
        outputs["filter"] = "|".join(f"FullyQualifiedName~{c}." if "." in c else f"FullyQualifiedName~.{c}." for c in sorted(classes))
        if why:
            print(why, file=sys.stderr)
        target = os.environ.get("GITHUB_OUTPUT")
        text = "".join(f"{k}={v}\n" for k, v in outputs.items())
        if target:
            with open(target, "a", encoding="utf-8") as f:
                f.write(text)
        else:
            sys.stdout.write(text)

    if not changed or len(changed) >= 300:
        return done("all", why="No list of changes (or 300 or more): every test.")
    tests = test_files(root)
    test_map = load_map(map_path)
    all_classes = set(test_map["classes"]) if test_map else {c for _, classes in tests.values() for c in classes}

    picked = {}
    reason = pick_changed_tests(changed, root, tests, test_map, picked)
    if reason:
        return done("all", why=reason)

    if test_map:
        # Classes picked by their own file or by name are short names: give them the map's full names, so each class
        # is counted once.
        full = {}
        for c in test_map["classes"]:
            full.setdefault(c.rsplit(".", 1)[-1], []).append(c)
        picked = {name: why for c, why in picked.items() for name in (full.get(c, [c]) if "." not in c else [c])}
    if len(picked) * 2 > len(all_classes):
        return done("all", picked, f"{len(picked)} of {len(all_classes)} test classes picked, over half: every test.")
    if not picked:
        return done("none", why="No test class names anything that changed.")
    for c in sorted(picked):
        print(f"  {c}: {picked[c]}", file=sys.stderr)
    done("some", picked, f"{len(picked)} of {len(all_classes)} test classes picked.")


main()
