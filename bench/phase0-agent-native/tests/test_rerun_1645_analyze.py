"""#1645 re-run readings (A-1.14 Part B) on a synthetic driver-layout epoch."""
import csv
import importlib.util
import json
import tempfile
import unittest
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("rerun_1645_analyze", BENCH / "rerun-1645-analyze.py")
analyze = importlib.util.module_from_spec(spec)
spec.loader.exec_module(analyze)

CONVERTED = ("X1-001-converted-a", "X1-002-converted-b")


def write(path, doc):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(doc), encoding="utf-8")


def make_epoch(root, shape, model="claude-opus-5-5"):
    """shape(pair, arm, k) -> None (absent), "invalid", or (iterationsToGreen, cost)."""
    write(root / "pins.json", {"mode": "live", "modelPin": "claude-opus-5-5"})
    _, cells = analyze.design(CONVERTED)
    for (pair, arm), runs in cells.items():
        for k in range(1, runs + 1):
            value = shape(pair, arm, k)
            if value is None:
                continue
            slot = root / pair / arm / ("run-%d" % k)
            if value == "invalid":
                write(slot / "result.json", {"nullAgent": False, "invalid": True})
                continue
            itg, cost = value
            write(slot / "result.json", {"nullAgent": False, "invalid": False, "taskSuccess": True,
                                         "censored": itg == 11, "iterationsToGreen": itg})
            write(slot / "agent.json", {"total_cost_usd": cost, "num_turns": 10 + k % 3, "modelUsage": {
                model: {"inputTokens": 100 + k, "cacheCreationInputTokens": 50 + k,
                        "cacheReadInputTokens": 1000 + k, "outputTokens": 200 + k}}})


def baseline(pair, arm, k):
    jitter = (k % 3) * 0.1
    if pair == "N1-003-csv-row" and arm == "calor":
        return (3 + k % 2, 0.30 + jitter / 10)  # clearly slower than A
    return (1 + k % 2, 0.20 + jitter / 10)


class RerunAnalyzeTests(unittest.TestCase):
    def run_epoch(self, shape):
        with tempfile.TemporaryDirectory() as tmp:
            epoch = Path(tmp) / "epoch"
            make_epoch(epoch, shape)
            runs = Path(tmp) / "runs.csv"
            analyze.extract(epoch, runs, CONVERTED)
            with runs.open(newline="") as fh:
                rows = list(csv.DictReader(fh))
            return rows, analyze.compare(runs, CONVERTED)

    def test_readings_per_regressed_pair(self):
        def shape(pair, arm, k):
            if pair == "W2-003-window-stats" and arm == "A" and k > 7:
                return "invalid"
            return baseline(pair, arm, k)

        rows, report = self.run_epoch(shape)
        self.assertEqual(len(rows), 3 * 3 * 10 + 2 * 2 * 15)
        self.assertEqual(report["regressedPairReadings"], {
            "N1-003-csv-row": "not recovered",
            "W3-003-kv-journal": "recovered",
            "W2-003-window-stats": "too few valid runs to decide (fixed, not confirmed)"})
        n1 = [e for e in report["item7RegressionRule"] if e["pairs"] == ["N1-003-csv-row"]]
        self.assertEqual({e["metric"]: e["reading"] for e in n1},
                         {"iterationsToGreen": "regression", "costUsd": "regression"})
        converted = [e for e in report["ratiosToCsharp"] if e["pairs"] == [CONVERTED[0]]]
        self.assertEqual({e["numerator"] for e in converted}, {"calor"})

    def test_absent_slot_counts_as_not_valid(self):
        rows, report = self.run_epoch(lambda p, a, k: None if (p, a, k) == (CONVERTED[1], "calor", 15)
                                      else baseline(p, a, k))
        cell = next(c for c in report["cells"] if c["pair"] == CONVERTED[1] and c["arm"] == "calor")
        self.assertEqual((cell["slots"], cell["valid"]), (15, 14))

    def test_censored_share_flagged(self):
        _, report = self.run_epoch(lambda p, a, k: (11, 0.2) if (p, a) == (CONVERTED[0], "csharp") and k <= 7
                                   else baseline(p, a, k))
        self.assertEqual(report["cellsOver40PercentCensored"], [CONVERTED[0] + "/csharp"])

    def test_other_model_is_an_abort(self):
        with tempfile.TemporaryDirectory() as tmp:
            epoch = Path(tmp) / "epoch"
            make_epoch(epoch, baseline, model="claude-sonnet-5")
            with self.assertRaisesRegex(analyze.AnalysisError, "abort trigger"):
                analyze.extract(epoch, Path(tmp) / "runs.csv", CONVERTED)

    def test_converted_pairs_must_be_two_new_ids(self):
        with self.assertRaises(analyze.AnalysisError):
            analyze.design(("N1-003-csv-row", "X"))


if __name__ == "__main__":
    unittest.main()
