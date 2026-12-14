"""Rust cost reading (#1831) on a synthetic run-arms-epoch.py epoch."""
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("rust_cost_analyze", BENCH / "rust-cost-analyze.py")
rca = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rca)


def write(path, doc):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(doc) if not isinstance(doc, str) else doc, encoding="utf-8")


def make_epoch(root, shape, model="claude-opus-5-5"):
    """shape(task, arm, k) -> None (absent), "invalid", or (cost, accepted)."""
    write(root / "pins.json", {"mode": "live", "modelPin": "claude-opus-5-5"})
    for task in rca.TASKS:
        for arm in rca.ARMS:
            for k in range(1, rca.RUNS + 1):
                value = shape(task, arm, k)
                if value is None:
                    continue
                slot = root / task / arm / ("run-%d" % k)
                if value == "invalid":
                    write(slot / "result.json", {"invalid": True})
                    continue
                cost, accepted = value
                write(slot / "result.json", {"invalid": False, "taskSuccess": accepted, "iterationsToGreen": 1 + k % 2})
                write(slot / "agent.json", {"total_cost_usd": cost, "modelUsage": {model: {
                    "inputTokens": 10, "cacheCreationInputTokens": 100, "cacheReadInputTokens": 1000,
                    "outputTokens": int(cost * 1000)}}})
                write(slot / "journal.jsonl", json.dumps({"edited": True, "exit": 0 if k % 2 else 1}) + "\n")


def base(task, arm, k):
    jitter = (k % 3) * 0.01
    return ({"csharp": 0.10, "calor+initialized": 0.20, "rust": 0.10}[arm] + jitter, True)


class RustCostAnalyzeTests(unittest.TestCase):
    def analyse(self, shape, model="claude-opus-5-5"):
        with tempfile.TemporaryDirectory() as tmp:
            make_epoch(Path(tmp), shape, model)
            return rca.analyse(rca.collect(tmp))

    def test_registered_readings(self):
        report = self.analyse(base)
        rust = report["readings"]["rust/csharp"]
        self.assertEqual(set(rust["perTask"].values()), {"Rust equals C# at the floor on this task."})
        self.assertEqual(rust["acrossTasks"], "equal")
        calor = report["readings"]["calor+initialized/rust"]
        self.assertEqual(set(calor["perTask"].values()), {"Calor costs more than Rust here."})
        cell = next(c for c in report["cells"] if c["task"] == "OR-001-csv-row" and c["arm"] == "rust")
        self.assertEqual((cell["valid"], cell["accepted"], cell["firstBuildPassRate"]), (10, 10, 0.5))

    def test_cost_per_accepted_counts_rejected_runs_in_the_numerator(self):
        report = self.analyse(lambda t, a, k: (0.10, k <= 5) if a == "rust" else base(t, a, k))
        cell = next(c for c in report["cells"] if c["task"] == "OR-001-csv-row" and c["arm"] == "rust")
        self.assertAlmostEqual(cell["costPerAccepted"], 1.0 / 5)

    def test_mixed_and_not_measurable(self):
        def shape(task, arm, k):
            if arm == "rust":
                return (0.30 if task == "OR-001-csv-row" else 0.03, True)
            return base(task, arm, k)
        self.assertEqual(self.analyse(shape)["readings"]["rust/csharp"]["acrossTasks"], "mixed")

        def sparse(task, arm, k):
            return "invalid" if (task, arm) == ("OR-002-kv-journal", "rust") and k > 7 else base(task, arm, k)
        report = self.analyse(sparse)
        self.assertEqual(report["readings"]["rust/csharp"]["perTask"]["OR-002-kv-journal"], "not measurable")
        self.assertEqual(report["readings"]["rust/csharp"]["acrossTasks"], "not pooled")

        none = self.analyse(lambda t, a, k: (0.1, False) if a == "csharp" else base(t, a, k))
        self.assertEqual(set(none["readings"]["rust/csharp"]["perTask"].values()), {"not measurable"})

    def test_other_model_is_an_abort(self):
        with self.assertRaisesRegex(rca.AnalysisError, "abort trigger"):
            self.analyse(base, model="claude-sonnet-5")


if __name__ == "__main__":
    unittest.main()
