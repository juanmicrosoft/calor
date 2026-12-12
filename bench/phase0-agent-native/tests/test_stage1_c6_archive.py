"""Guards the published eval-030-stage1-c6 report archive (#1605).

The archive holds reviewed portable inputs only. The replay must reproduce the committed
tables byte for byte, each run's cost must match its cost-guard record, and no local path,
session or credential marker may enter the directory.
"""
import csv
import json
import math
import re
from decimal import Decimal
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

EPOCH = Path(__file__).resolve().parents[1] / "epochs" / "eval-030-stage1-c6"
FILES = {
    "README.md", "compare.py", "comparisons.json", "cost-guard.json", "extract-metrics.py",
    "pins.json", "render-tables.py", "report.json", "report.md", "rollup.json", "runs.csv",
    "tables.md", "token-budget.md", "unknown-effects.json", "unknown-effects.md",
}
PRIVATE = ("/Users/", "/home/", "/private/", "/tmp/claude", ".copilot", "session-state",
           "authorizationMessageId", "sk-ant", "CLAUDE_CODE_OAUTH")
UUID = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", re.IGNORECASE)


def run(*args):
    return subprocess.run([sys.executable, *args], cwd=EPOCH, check=True,
                          capture_output=True).stdout


class Stage1C6ArchiveTests(unittest.TestCase):
    def test_file_set_is_exact(self):
        self.assertEqual({p.name for p in EPOCH.iterdir()}, FILES)

    def assert_same(self, fresh, committed, path="$"):
        self.assertIs(type(fresh), type(committed), path)
        if isinstance(committed, dict):
            self.assertEqual(fresh.keys(), committed.keys(), path)
            for key in committed:
                self.assert_same(fresh[key], committed[key], f"{path}.{key}")
        elif isinstance(committed, list):
            self.assertEqual(len(fresh), len(committed), path)
            for index, pair in enumerate(zip(fresh, committed)):
                self.assert_same(*pair, f"{path}[{index}]")
        elif isinstance(committed, float):
            self.assertTrue(math.isclose(fresh, committed, rel_tol=1e-12), path)
        else:
            self.assertEqual(fresh, committed, path)

    def test_replay_reproduces_comparisons_and_tables(self):
        fresh = run("compare.py", "runs.csv")
        if sys.version_info >= (3, 12):
            self.assertEqual(fresh, (EPOCH / "comparisons.json").read_bytes())
        else:
            # Before 3.12, sum() over floats is uncompensated; a few interval bounds move by an ulp.
            self.assert_same(json.loads(fresh), json.loads((EPOCH / "comparisons.json").read_text()))
        with tempfile.TemporaryDirectory() as scratch:
            replayed = Path(scratch) / "comparisons.json"
            replayed.write_bytes(fresh)
            self.assertEqual(run("render-tables.py", "runs.csv", "cost-guard.json", str(replayed)),
                             (EPOCH / "tables.md").read_bytes())

    def test_unknown_effect_table_renders_from_its_counts(self):
        sys.path.insert(0, str(EPOCH.parents[1]))
        import eval_unknown
        data = json.loads((EPOCH / "unknown-effects.json").read_text())
        table = "\n".join(eval_unknown.markdown(data["unknownEffects"]))
        self.assertTrue((EPOCH / "unknown-effects.md").read_text().endswith(table + "\n"))
        self.assertEqual({"A", "B", "B-prime"}, data["unknownEffects"].keys())
        self.assertEqual(150, sum(arm["summary"]["runs"] for arm in data["unknownEffects"].values()))
        self.assertEqual(0, data["unknownEffects"]["A"]["summary"]["measuredRuns"])

    def test_runs_match_cost_guard(self):
        guard = json.loads((EPOCH / "cost-guard.json").read_text(), parse_float=Decimal)
        costs = {(r["label"], r["pair"], int(r["run"])): Decimal(r["estimatedUsd"])
                 for r in guard["records"]}
        with open(EPOCH / "runs.csv", newline="") as stream:
            rows = list(csv.DictReader(stream))
        self.assertEqual(len(rows), 200)
        self.assertEqual({(r["arm"], r["pair"], int(r["run"])): Decimal(r["costUsd"]) for r in rows}, costs)
        self.assertTrue(all(r["valid"] == "1" and r["censored"] == "0" and r["taskSuccess"] == "1"
                            for r in rows))
        self.assertEqual(sum(costs.values()), Decimal(guard["estimatedTotalUsd"]))
        self.assertTrue(guard["costComplete"])
        self.assertFalse(guard["stopped"])

    def test_registered_readings(self):
        data = json.loads((EPOCH / "comparisons.json").read_text())
        self.assertEqual(data["closeRule"]["reading"], "not resolved")
        self.assertEqual(len(data["comparisons"]), 266)
        readings = [r["reading"] for r in data["comparisons"] if r["denominator"] != "csharp"]
        self.assertEqual((readings.count("regression"), readings.count("improvement"), len(readings)),
                         (14, 7, 42))

    def test_no_private_material(self):
        for path in EPOCH.iterdir():
            text = path.read_text(encoding="utf-8")
            for marker in PRIVATE:
                self.assertNotIn(marker, text, f"{path.name} contains {marker!r}")
            self.assertIsNone(UUID.search(text), f"{path.name} contains a session-shaped identifier")
        pins = json.loads((EPOCH / "pins.json").read_text())
        dlls = {arm["calorDll"].split("/", 1)[0] for arm in pins["armList"] if arm.get("calorDll")}
        self.assertEqual(dlls, {"<arm-a-v0.29-root>", "<eval-root>"})


if __name__ == "__main__":
    unittest.main()
