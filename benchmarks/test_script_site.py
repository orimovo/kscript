import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import script_site as site


class ScriptBenchmarks(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        versions = dict.fromkeys(site.NAMES, "1.0.0")
        rounds = [{"kscript": t, "node": 3, "python": 4, "php": 5} for t in [1] * 7 + [6] * 8]
        self.report = {"commit": "123456789", "run": "run", "source": "source", "seed": site.SEED,
                       "started": "2026-12-10T00:00:00Z", "versions": versions,
                       "workloads_ms": dict.fromkeys(site.EXPECTED, rounds),
                       "hello_ms": [{"kscript": 1, "php": 2}] * 101}
        for rid in site.PLATFORMS:
            self.write(rid)

    def write(self, rid):
        (self.directory / f"{rid}.json").write_text(json.dumps(dict(self.report, rid=rid)))

    def test_uses_medians_and_counts_only_main_rounds(self):
        self.report["workloads_ms"]["hello"] = [{"kscript": 1, "node": 3, "python": 4, "php": 5}] * 15
        self.write("linux-x64")
        data = site.combine(self.directory)
        self.assertEqual((data["wins"], data["total"]), (1, 27))
        self.assertEqual(data["commit"], "1234567")
        linux = data["platforms"][0]
        self.assertEqual(linux["hello"], {"kscript": 1, "php": 2})
        self.assertEqual(linux["workloads"][1]["fastest"], "node")
        self.assertEqual(linux["workloads"][1]["ms"]["kscript"], 6)

    def test_incomplete_rounds(self):
        self.report["hello_ms"].pop()
        self.write("win-x64")
        with self.assertRaisesRegex(ValueError, "101 complete rounds"):
            site.combine(self.directory)

    def test_mixed_builds(self):
        self.report["commit"] = "different"
        self.write("osx-x64")
        with self.assertRaisesRegex(ValueError, "provenance"):
            site.combine(self.directory)

    def test_wrong_answer(self):
        with patch.object(site, "run_once", return_value=(0.001, None, "oops")):
            with self.assertRaisesRegex(ValueError, "wrong answer"):
                site.sample({"node": ["node"]}, ["hello"], 1)
