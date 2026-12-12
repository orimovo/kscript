import hashlib
import io
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import restore_candidate as candidate


class CandidateTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.addCleanup(os.chdir, Path.cwd())
        os.chdir(tmp.name)
        Path("VERSION").write_text("1.2.3\n")
        self.run_info = {
            "repository": {"full_name": "org/repo"}, "head_repository": {"full_name": "org/repo"},
            "path": ".github/workflows/ci.yml", "event": "pull_request", "actor": {"login": "mergify[bot]"},
            "head_branch": "mergify/merge-queue/abc", "run_attempt": 1, "status": "completed",
            "conclusion": "success", "head_sha": "sha",
        }

    @patch.object(candidate, "api", return_value={"tree": {"sha": "tree"}})
    def test_only_successful_queue_for_same_tree(self, api):
        self.assertTrue(candidate.trusted(self.run_info, "org/repo", "tree"))
        self.assertFalse(candidate.trusted(self.run_info, "org/repo", "different"))
        for key, value in dict(actor={"login": "user"}, head_repository={"full_name": "fork/repo"},
                               path="other.yml", event="workflow_dispatch", head_branch="feature",
                               run_attempt=2, status="in_progress", conclusion="failure").items():
            with self.subTest(key=key):
                self.assertFalse(candidate.trusted({**self.run_info, key: value}, "org/repo", "tree"))

    def archive(self, extra=None, binaries=("native/KScript", "lean/KScriptLean", "runtime/KScript")):
        data = io.BytesIO()
        with zipfile.ZipFile(data, "w") as archive:
            for path in binaries:
                archive.writestr(path, "#!/bin/sh\necho 1.2.3\n")
            if extra:
                archive.writestr(extra, "unexpected")
        content = data.getvalue()
        return content, "sha256:" + hashlib.sha256(content).hexdigest()

    def test_windows_only_reuses_the_runtime(self):
        data, digest = self.archive(binaries=("runtime/KScript.exe",))
        with self.assertRaises(ValueError):
            candidate.unpack(data, digest, "1.2.3", "linux-x64")
        candidate.unpack(data, digest, "1.2.3", "win-x64")
        self.assertTrue(Path("candidate/runtime/KScript.exe").exists())

    def test_missing_runtime_requires_a_clean_build(self):
        data, digest = self.archive(binaries=("native/KScript", "lean/KScriptLean"))
        with self.assertRaises(FileNotFoundError):
            candidate.unpack(data, digest, "1.2.3")
        self.assertFalse(Path("candidate").exists())

    def test_bad_downloads_leave_clean_build_directory(self):
        data, digest = self.archive()
        for args in [(data, "wrong", "1.2.3"), (data, digest, "2.0.0"),
                     (*self.archive("native/../../escape"), "1.2.3")]:
            with self.assertRaises(ValueError):
                candidate.unpack(*args)
            self.assertEqual(list(Path.cwd().iterdir()), [Path.cwd() / "VERSION"])

    @patch.dict(os.environ, GITHUB_REF="refs/tags/v1.2.3", GITHUB_REPOSITORY="org/repo")
    def test_lookup_and_restore(self):
        data, digest = self.archive()
        item = dict(id=123, workflow_run={"id": 42}, name="linux-x64-release-tree-sdk-1.2.3",
                    expired=False, size_in_bytes=len(data), digest=digest)
        responses = {"actions/artifacts?name=" + item["name"] + "&per_page=5": {"artifacts": [item]},
                     "actions/runs/42": self.run_info, "git/commits/sha": {"tree": {"sha": "tree"}}}
        real = candidate.subprocess.check_output

        def command(args, **kwargs):
            if args[0] == "git":
                return "tree"
            if args[0] == "dotnet":
                return "sdk"
            return real(args, **kwargs)

        with patch.object(candidate, "api", side_effect=responses.__getitem__), \
             patch.object(candidate, "fetch", return_value=data) as fetch, \
             patch.object(candidate.subprocess, "check_output", side_effect=command):
            item["expired"] = True
            self.assertFalse(candidate.restore())
            fetch.assert_not_called()
            item["expired"] = False
            self.assertTrue(candidate.restore())
            fetch.assert_called_once_with("actions/artifacts/123/zip")
            self.assertTrue(os.access("candidate/native/KScript", os.X_OK))
            self.assertTrue(os.access("candidate/lean/KScriptLean", os.X_OK))


if __name__ == "__main__":
    unittest.main()
