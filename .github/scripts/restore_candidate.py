"""Reuse only a successful Mergify build of the exact tagged source tree."""
import hashlib
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import zipfile

LIMIT = 320 * 1024 * 1024


def fetch(path):
    # curl drops Authorization on the cross-host redirect to artifact storage.
    url = f"{os.environ['GITHUB_API_URL']}/repos/{os.environ['GITHUB_REPOSITORY']}/{path}"
    return subprocess.check_output([
        "curl", "-fsSL", "--proto", "=https", "--max-time", "30", "--max-filesize", str(LIMIT),
        "--header", "@-", url,
    ], input=f"Authorization: Bearer {os.environ['GH_TOKEN']}\n".encode())


def api(path):
    return json.loads(fetch(path))


def trusted(run, repo, tree):
    return (
        run["repository"]["full_name"] == run["head_repository"]["full_name"] == repo
        and run["path"] == ".github/workflows/ci.yml"
        and run["event"] == "pull_request"
        and run["actor"]["login"] == "mergify[bot]"
        and run["head_branch"].startswith("mergify/merge-queue/")
        and run["run_attempt"] == 1
        and run["status"] == "completed" and run["conclusion"] == "success"
        and api(f"git/commits/{run['head_sha']}")["tree"]["sha"] == tree
    )


BINARIES = {
    "linux-x64": ("native/KScript", "lean/KScriptLean", "runtime/KScript"),
    "win-x64": ("runtime/KScript.exe",),
}


def unpack(data, digest, version, rid="linux-x64"):
    if "sha256:" + hashlib.sha256(data).hexdigest() != digest:
        raise ValueError("artifact digest mismatch")
    # Work in a private directory. A failed download or probe cannot pollute a clean build.
    with tempfile.TemporaryDirectory(dir=".") as tmp, zipfile.ZipFile(io.BytesIO(data)) as archive:
        stage = Path(tmp)
        if sum(entry.file_size for entry in archive.infolist()) > LIMIT:
            raise ValueError("oversized artifact")
        for entry in archive.infolist():
            library = rid == "linux-x64" and re.fullmatch(r"native/lib[a-zA-Z0-9_+.-]+[.]so", entry.filename)
            if not library and entry.filename not in BINARIES[rid]:
                raise ValueError("unexpected artifact layout")
            dest = stage / entry.filename
            dest.parent.mkdir(exist_ok=True)
            with dest.open("xb") as output:
                output.write(archive.read(entry))
        for binary in BINARIES[rid]:
            path = stage / binary
            path.chmod(0o755)
            env = {k: os.environ[k] for k in ("SYSTEMROOT", "TEMP", "TMP") if k in os.environ}
            actual = subprocess.check_output([path.resolve(), "--version"], text=True, env=env, timeout=15)
            if actual.strip() != version:
                raise ValueError("wrong binary version")
        stage.rename("candidate")


def restore(rid="linux-x64"):
    version = "".join(Path("VERSION").read_text().split())
    if os.environ["GITHUB_REF"] != f"refs/tags/v{version}":
        return False
    tree = subprocess.check_output(["git", "-c", f"safe.directory={Path.cwd()}", "rev-parse", "HEAD^{tree}"], text=True).strip()
    sdk = subprocess.check_output(["dotnet", "--version"], text=True).strip()
    name = f"{rid}-release-{tree}-{sdk}-{version}"
    for item in api(f"actions/artifacts?name={name}&per_page=5")["artifacts"]:
        if item["expired"] or item["name"] != name or item["size_in_bytes"] > LIMIT:
            continue
        run_id = item["workflow_run"]["id"]
        if trusted(api(f"actions/runs/{run_id}"), os.environ["GITHUB_REPOSITORY"], tree):
            unpack(fetch(f"actions/artifacts/{item['id']}/zip"), item["digest"], version, rid)
            print(f"Using {rid} binaries from CI run {run_id}")
            return True
    return False


if __name__ == "__main__":
    try:
        hit = restore(sys.argv[1])
    except Exception as error:
        print(f"Candidate unavailable ({type(error).__name__})")
        hit = False
    if hit:
        with open(os.environ["GITHUB_OUTPUT"], "a") as output:
            print("hit=true", file=output)
    else:
        print("Building release binaries from source")
