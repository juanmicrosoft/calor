"""Provider-free controls for API-price-equivalent telemetry, not actual charges."""
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

BENCH = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("epoch_cost_guard", BENCH / "epoch-cost-guard.py")
guard = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(guard)
STAGE1 = ({"label": "A", "arm": "calor"}, {"label": "B-prime", "arm": "calor"},
          {"label": "B", "arm": "calor"}, {"label": "csharp", "arm": "csharp"})


class CostGuardTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.state = self.root / "cost-guard.json"

    def initialize(self, runs=10, pairs=("task",), entries=STAGE1):
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"armList": list(entries)}))
        guard.initialize(self.state, pins, runs, list(pairs))

    def observe(self, cost, *, raw=None, invalid=False, retries=False, runner_exit=0):
        state = self.read()
        position = len(state["records"])
        cell = state["cells"][position % len(state["cells"])]
        run = position // len(state["cells"]) + 1
        out = self.root / ("slot-%d" % position)
        out.mkdir()
        (out / "result.json").write_text(json.dumps(
            {"pair": cell["pair"], "run": run, "invalid": invalid}))
        if raw is not None:
            (out / "agent.json").write_text(raw)
        elif cost is not None:
            (out / "agent.json").write_text(json.dumps({"total_cost_usd": cost}))
        if retries:
            (out / "invalid.txt").write_text("synthetic earlier attempt\n")
        return guard.observe(self.state, out, cell["pair"], cell["label"], run, runner_exit)

    def read(self):
        return json.loads(self.state.read_text())

    def test_single_run_limit_is_strict_and_records_the_stopping_cost(self):
        self.initialize(runs=2)
        self.observe(20)
        with self.assertRaisesRegex(ValueError, "single-run-estimate-exceeds-20"):
            self.observe(20.000001)
        self.assertEqual(self.read()["estimatedTotalUsd"], "40.000001")
        self.assertTrue(self.read()["stopped"])

    def test_missing_invalid_or_duplicate_costs_stop_without_a_zero_fallback(self):
        reports = (None, "{}", '{"total_cost_usd":null}', '{"total_cost_usd":true}',
                   '{"total_cost_usd":"1.0"}', '{"total_cost_usd":-0.01}',
                   '{"total_cost_usd":NaN}', '{"total_cost_usd":Infinity}', "{",
                   '{"total_cost_usd":1,"total_cost_usd":0}')
        for index, report in enumerate(reports):
            with self.subTest(report=report):
                self.state = self.root / ("state-%d.json" % index)
                self.initialize()
                # Each plan owns separate output slots.
                output = self.root / ("invalid-%d" % index)
                output.mkdir()
                (output / "result.json").write_text('{"pair":"task","run":1,"invalid":false}')
                if report is not None:
                    (output / "agent.json").write_text(report)
                with self.assertRaisesRegex(ValueError, "missing-or-invalid-cost-data"):
                    guard.observe(self.state, output, "task", "A", 1)
                state = self.read()
                self.assertFalse(state["costComplete"])
                self.assertIsNone(state["records"][0]["estimatedUsd"])
                self.assertIsNone(state["estimatedTotalUsd"])
                self.assertTrue(state["stopped"])

    def test_only_the_registered_stage1_arms_initialize_a_plan(self):
        a, prime, b, csharp = STAGE1
        cases = {
            "missing": [a, prime, csharp],
            "extra": [*STAGE1, {"label": "C", "arm": "calor"}],
            "B'": [a, {"label": "B'", "arm": "calor"}, b, csharp],
            "duplicate": [*STAGE1, a],
            "duplicate replacing a label": [a, a, b, csharp],
            "csharp on calor": [a, prime, b, {"label": "csharp", "arm": "calor"}],
            "A on csharp": [{"label": "A", "arm": "csharp"}, prime, b, csharp],
            "B-prime without arm": [a, {"label": "B-prime"}, b, csharp],
        }
        for name, entries in cases.items():
            with self.subTest(case=name):
                self.state = self.root / ("rejected-%s.json" % name)
                with self.assertRaisesRegex(ValueError, "exactly the arm labels A, B-prime, B and csharp"):
                    self.initialize(entries=entries)
                self.assertFalse(self.state.exists())
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"armList": cases["csharp on calor"]}))
        result = subprocess.run([sys.executable, str(BENCH / "epoch-cost-guard.py"), "init",
                                 str(self.state), str(pins), "10", "task"],
                                capture_output=True, text=True, timeout=60)
        self.assertEqual(result.returncode, 4)
        self.assertIn("Stage-1 cost guard STOP", result.stderr)
        self.assertFalse(self.state.exists())
        self.state = self.root / "reordered.json"
        self.initialize(pairs=("task1", "task2"), entries=[csharp, b, prime, a])
        self.assertEqual([(cell["pair"], cell["label"]) for cell in self.read()["cells"]],
                         [(pair, label) for pair in ("task1", "task2")
                          for label in ("csharp", "B", "B-prime", "A")])

    def test_projection_waits_for_exactly_two_runs_of_every_cell(self):
        self.initialize(runs=10, pairs=tuple("task%d" % n for n in range(5)))
        for _ in range(39):
            self.observe(4.01)
            self.assertIsNone(self.read()["projectionUsd"])
        with self.assertRaisesRegex(ValueError, "two-run-projection-exceeds-800"):
            self.observe(4.01)
        self.assertEqual(self.read()["projectionUsd"], "802.00")
        self.assertEqual(len(self.read()["records"]), 40)

    def test_projection_at_800_continues_and_is_not_recomputed(self):
        self.initialize(runs=10, pairs=tuple("task%d" % n for n in range(5)))
        for _ in range(40):
            self.observe(4)
        self.assertEqual(self.read()["projectionUsd"], "800")
        self.observe(20)
        self.assertEqual(self.read()["projectionUsd"], "800")
        self.assertFalse(self.read()["stopped"])

    def test_90_percent_stops_only_while_cells_remain(self):
        # Four registered cells: 36 slots of $20 reach $720 with 4 slots left at
        # 10 runs and none left at 9 runs.
        for runs in (10, 9):
            with self.subTest(runs=runs):
                self.root = Path(self.temp.name) / str(runs)
                self.root.mkdir()
                self.state = self.root / "cost-guard.json"
                self.initialize(runs=runs)
                for _ in range(35):
                    self.observe(20)
                if runs == 10:
                    with self.assertRaisesRegex(ValueError, "estimated-total-reached-90-percent"):
                        self.observe(20)
                else:
                    self.observe(20)
                self.assertEqual(self.read()["estimatedTotalUsd"], "720")
                self.assertEqual(self.read()["stopped"], runs == 10)

    def test_invalid_slots_and_discarded_attempts_cannot_advance(self):
        for option, expected in (({"invalid": True}, "invalid-or-unattested-run"),
                                 ({"retries": True}, "invalid-attempt-costs-not-complete"),
                                 ({"runner_exit": 3}, "pair-runner-failed")):
            with self.subTest(option=option):
                self.root = Path(self.temp.name) / expected
                self.root.mkdir()
                self.state = self.root / "cost-guard.json"
                self.initialize()
                with self.assertRaisesRegex(ValueError, expected):
                    self.observe(1, **option)
                self.assertTrue(self.read()["stopped"])
                self.assertEqual(self.read()["estimatedTotalUsd"], None if option.get("retries") else "1")

    def test_invalid_second_run_never_produces_a_valid_run_projection(self):
        for option in ({"invalid": True}, {"runner_exit": 3}):
            with self.subTest(option=option):
                self.root = Path(self.temp.name) / next(iter(option))
                self.root.mkdir()
                self.state = self.root / "cost-guard.json"
                self.initialize()
                for _ in range(len(STAGE1) * 2 - 1):
                    self.observe(1)
                with self.assertRaises(ValueError):
                    self.observe(1, **option)
                self.assertIsNone(self.read()["projectionUsd"])
                with self.assertRaisesRegex(ValueError, "already stopped"):
                    self.observe(1)


if __name__ == "__main__":
    unittest.main()
