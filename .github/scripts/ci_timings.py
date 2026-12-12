"""Summarise successful CI runs and refresh class weights from complete Mergify batches."""
import collections
import concurrent.futures
import datetime
import io
import json
import os
from pathlib import Path
import re
import statistics
import subprocess
import sys
import zipfile

SYSTEMS = ("linux", "windows", "macos")
ASSEMBLIES = ("KScript.Tests", "KScript.Language.Tests")


def fetch(path):
    return subprocess.check_output(["gh", "api", f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/{path}"],
                                   timeout=60)


def seconds(start, end):
    return int((datetime.datetime.fromisoformat(end) - datetime.datetime.fromisoformat(start)).total_seconds())


def report(label, samples):
    if not samples:
        return
    latest, *history = samples
    median = statistics.median(history) if history else None
    print(f"| {label} | {latest}s | {str(round(median)) + 's' if median else '–'} | {len(history)} |")
    if len(history) >= 3 and latest > max(median * 1.2, median + 30):
        print(f"::warning::{label} took {latest}s against a median of {median:.0f}s", file=sys.stderr)


def shard_counts(jobs):
    counts = collections.Counter()
    for job in jobs:
        match = re.search(r"(?:Build and test|Test) [(](linux|windows|macos), [0-9]+/[0-9]+[)]$", job["name"])
        if match and job["conclusion"] == "success":
            counts[match[1]] += 1
    return counts


def timings(item):
    system, artifact = item
    result = {}
    with zipfile.ZipFile(io.BytesIO(fetch(f"artifacts/{artifact['id']}/zip"))) as archive:
        for assembly in ASSEMBLIES:
            entry = archive.getinfo(assembly + ".tsv")
            if entry.file_size > 32 * 1024 * 1024:
                raise ValueError("Oversized timing file")
            totals = collections.Counter()
            for line in archive.read(entry).decode().split("\n"):
                parts = line.split("\t", 2)
                if len(parts) == 3 and parts[0].isdigit():
                    name = parts[2].split("(", 1)[0].rsplit(".", 1)[0]
                    if re.fullmatch(r"KScript[.][A-Za-z0-9_.+]+", name):
                        totals[name] += int(parts[0]) / 1000
            if not totals:
                raise ValueError("Missing class timings")
            result[assembly] = totals
    return system, result


def snapshot(run_id, counts):
    artifacts = json.loads(fetch(f"runs/{run_id}/artifacts?per_page=100"))["artifacts"]
    items = []
    for artifact in artifacts:
        match = re.fullmatch(r"test-times-(linux|windows|macos)-[0-9]+", artifact["name"])
        if match and not artifact["expired"] and artifact["size_in_bytes"] < 8 * 1024 * 1024:
            items.append((match[1], artifact))
    if collections.Counter(system for system, _ in items) != counts:
        return None
    data = {system: {a: {} for a in ASSEMBLIES} for system in SYSTEMS}
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
        for system, result in pool.map(timings, items):
            for assembly, classes in result.items():
                target = data[system][assembly]
                if target.keys() & classes.keys():
                    print(f"Skipping run {run_id} with overlapping classes")
                    return None
                target.update(classes)
    return data


def combine(samples):
    # Keep the newest class list. A newly added class has no zeroes from older runs.
    return {system: {"assemblies": {
        assembly: {name: round(statistics.median(s[system][assembly][name] for s in samples
                                                if name in s[system][assembly]), 1)
                   for name in sorted(samples[0][system][assembly])}
        for assembly in ASSEMBLIES}} for system in SYSTEMS}


def main():
    runs = json.loads(fetch("workflows/ci.yml/runs?status=success&per_page=100"))["workflow_runs"]
    metrics = collections.defaultdict(list)
    samples = []
    attempts = 0
    for run in runs:
        if (run["run_attempt"] != 1 or not run["head_repository"]
                or run["head_repository"]["full_name"] != os.environ["GITHUB_REPOSITORY"]):
            continue
        train = run["head_branch"].startswith("mergify/merge-queue/") and run["actor"]["login"] == "mergify[bot]"
        manual = run["event"] == "workflow_dispatch" and run["head_branch"] == "master"
        if run["event"] != "pull_request" and not manual:
            continue
        kind = "Full batch" if train else "PR"
        if len(metrics[kind]) >= 8:
            continue
        jobs = json.loads(fetch(f"runs/{run['id']}/jobs?per_page=100"))["jobs"]
        passed = [j for j in jobs if j["conclusion"] == "success"]
        if train or manual:
            counts = shard_counts(jobs)
            if not all(counts[s] for s in SYSTEMS):
                continue
            if attempts < 3:
                attempts += 1
                data = snapshot(run["id"], counts)
                if data:
                    samples.append(data)
                    print(f"Using timings from run {run['id']}")
        elif not any(j["name"] == "Build (linux)" for j in passed):
            continue
        if manual:
            continue
        metrics[kind].append(seconds(run["created_at"], run["updated_at"]))
        metrics[kind + " total job time"].append(sum(seconds(j["started_at"], j["completed_at"]) for j in passed))
        if train:
            for system in SYSTEMS:
                metrics[system].append(max(seconds(j["started_at"], j["completed_at"]) for j in passed
                                           if f"({system}, " in j["name"]))
    print("\n| CI | Latest | Previous median | Previous runs |\n|---|---:|---:|---:|")
    for label, values in metrics.items():
        report(label, values)
    if len(samples) >= 2:
        Path(".ci-weights.json").write_text(json.dumps(combine(samples), separators=(",", ":")))
    else:
        print("\nWaiting for two complete batches before refreshing weights.")


if __name__ == "__main__":
    main()
