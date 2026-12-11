#!/usr/bin/env python3
"""The test map: which C# methods each test class runs, so a pull request's check can run every test class that
reaches the code it changed, directly or through other code (.github/scripts/affected-tests.py reads it).

  test-map.py run --shard I/N [--jobs J] --out DIR
      Runs each test class of the shard (every Nth class of both test assemblies, already built in Release) in its
      own process under dotnet-coverage, and writes DIR/<class>.json: the methods the class ran, as file and line
      span. One process per class keeps each class's coverage its own: a class's tests, its fixtures and the code they
      reach, and nothing another class ran.
  test-map.py merge DIR... --sha SHA -o MAP
      Joins the shards' class files into one map: every method with its file, first and last line, and the classes
      that ran it.

DOTNET_COVERAGE is the dotnet-coverage command (default: dotnet-coverage on PATH). Paths in the map are from the
repository's root.
"""
import argparse
import concurrent.futures
import glob
import gzip
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

ASSEMBLIES = [
    "KScript.Language.Tests/bin/Release/net11.0/KScript.Language.Tests.dll",
    "KScript.Tests/bin/Release/net11.0/KScript.Tests.dll",
]


def list_classes(dll):
    out = subprocess.run(["dotnet", "test", dll, "--list-tests"], capture_output=True, text=True, check=True).stdout
    classes = set()
    listing = False
    for line in out.splitlines():
        if line.startswith("The following Tests are available"):
            listing = True
            continue
        if listing and line.startswith("    "):
            name = line.strip().split("(", 1)[0]
            classes.add(name.rsplit(".", 1)[0])
    return sorted(classes)


def covered_methods(cobertura, root):
    """[file, first line, last line] of each method the run reached, from a Cobertura report."""
    prefix = root.replace("\\", "/").rstrip("/") + "/"
    methods = set()
    file = None
    for event, el in ET.iterparse(cobertura, events=("start", "end")):
        if event == "start" and el.tag == "class":
            file = (el.get("filename") or "").replace("\\", "/")
        elif event == "end" and el.tag == "method":
            numbers = [(int(l.get("number")), int(l.get("hits", "0"))) for l in el.iter("line")]
            if numbers and any(h > 0 for _, h in numbers) and file and file.startswith(prefix):
                lines = [n for n, _ in numbers]
                methods.add((file[len(prefix):], min(lines), max(lines)))
            el.clear()
        elif event == "end" and el.tag == "class":
            el.clear()
    return sorted(methods)


def run_class(dll, cls, out_dir, root, coverage):
    started = time.time()
    with tempfile.TemporaryDirectory() as tmp:
        report = os.path.join(tmp, "coverage.xml")
        command = [*coverage, "collect", "--nologo", "-f", "cobertura", "-o", report,
                   f"dotnet test {dll} --filter FullyQualifiedName~{cls}. --logger console;verbosity=quiet"]
        run = subprocess.run(command, capture_output=True, text=True)
        methods = covered_methods(report, root) if os.path.exists(report) else []
    with open(os.path.join(out_dir, cls + ".json"), "w", encoding="utf-8") as f:
        json.dump({"class": cls, "passed": run.returncode == 0, "methods": methods}, f)
    return cls, run.returncode, len(methods), time.time() - started


def run(args):
    root = os.getcwd()
    coverage = (os.environ.get("DOTNET_COVERAGE") or "dotnet-coverage").split()
    index, count = (int(x) for x in args.shard.split("/"))
    os.makedirs(args.out, exist_ok=True)
    work = [(dll, cls) for dll in ASSEMBLIES for cls in list_classes(dll)]
    mine = [w for i, w in enumerate(work) if i % count == index - 1]
    print(f"Shard {index}/{count}: {len(mine)} of {len(work)} test classes, {args.jobs} at a time.", flush=True)
    failed = 0
    with concurrent.futures.ThreadPoolExecutor(args.jobs) as pool:
        for cls, code, n, seconds in pool.map(lambda w: run_class(*w, args.out, root, coverage), mine):
            failed += code != 0
            print(f"  {cls}: {n} methods, {seconds:.0f} s{'' if code == 0 else ' (some tests failed: still mapped)'}", flush=True)
    print(f"Done: {len(mine)} classes, {failed} with failing tests.")


def merge(args):
    classes, methods = [], {}
    for folder in args.dirs:
        for path in sorted(glob.glob(os.path.join(folder, "**", "*.json"), recursive=True)):
            with open(path, encoding="utf-8") as f:
                data = json.load(f)
            index = len(classes)
            classes.append(data["class"])
            for file, first, last in data["methods"]:
                methods.setdefault((file, first, last), []).append(index)
    files = {}
    for (file, first, last), users in sorted(methods.items()):
        files.setdefault(file, []).append([first, last, users])
    with gzip.open(args.o, "wt", encoding="utf-8") as f:
        json.dump({"sha": args.sha, "made": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "classes": classes, "files": files}, f)
    print(f"Map of {len(classes)} test classes over {len(methods)} methods in {len(files)} files: {args.o}")


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    r = sub.add_parser("run")
    r.add_argument("--shard", default="1/1")
    r.add_argument("--jobs", type=int, default=max(1, (os.cpu_count() or 2) - 1))
    r.add_argument("--out", required=True)
    m = sub.add_parser("merge")
    m.add_argument("dirs", nargs="+")
    m.add_argument("--sha", required=True)
    m.add_argument("-o", required=True)
    args = parser.parse_args()
    (run if args.command == "run" else merge)(args)


if __name__ == "__main__":
    main()
