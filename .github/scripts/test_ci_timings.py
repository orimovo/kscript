import contextlib
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import ci_timings as ci


class TimingTests(unittest.TestCase):
    def test_excludes_partial_and_overlapping_shards(self):
        artifacts = [{"name": f"test-times-linux-{i}", "size_in_bytes": 10, "expired": False} for i in range(2)]
        times = ("linux", {"KScript.Tests": {"KScript.Tests.Shared": 20}})
        with patch.object(ci, "fetch", return_value=json.dumps({"artifacts": artifacts})), \
             patch.object(ci, "timings", return_value=times):
            self.assertIsNone(ci.snapshot(1, {"linux": 3}))
            self.assertIsNone(ci.snapshot(1, {"linux": 2}))

    def test_median_and_class_changes(self):
        def sample(values):
            return {system: {a: values for a in ci.ASSEMBLIES} for system in ci.SYSTEMS}

        data = ci.combine([sample({"slow": 20, "new": 9}), sample({"slow": 21, "gone": 5}), sample({"slow": 200})])
        self.assertEqual(data["windows"]["assemblies"]["KScript.Tests"], {"slow": 21, "new": 9})

    def test_alert_needs_history_and_both_thresholds(self):
        errors = io.StringIO()
        with contextlib.redirect_stderr(errors), contextlib.redirect_stdout(io.StringIO()):
            for times in ([500, 100, 100], [125, 100, 100, 100], [550, 500, 500, 500]):
                ci.report("ok", times)
            ci.report("slow", [650, 500, 500, 500])
        self.assertNotIn("::warning::ok", errors.getvalue())
        self.assertIn("::warning::slow", errors.getvalue())

    def test_train_planner_exports_the_snapshot_it_used(self):
        with tempfile.TemporaryDirectory() as temp:
            weights = {"assemblies": {"KScript.Tests": {"A": 500}}}
            Path(temp, ".ci-weights.json").write_text(json.dumps({"macos": weights}))
            output = Path(temp, "out")
            env = dict(os.environ, GITHUB_OUTPUT=str(output), CI_TRAIN="true")
            plan = Path(__file__).resolve().with_name("plan-shards.py")
            result = subprocess.check_output([sys.executable, plan, "macos", "--max", "4", "--print-matrix"],
                                             cwd=temp, env=env)
            self.assertEqual(len(json.loads(result)), 4)
            self.assertEqual(json.loads(output.read_text().split("=", 1)[1]), weights)


if __name__ == "__main__":
    unittest.main()
