"""Provider-free controls for API-price-equivalent telemetry, not actual charges."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

BENCH = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("epoch_cost_guard", BENCH / "epoch-cost-guard.py")
guard = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(guard)


class CostGuardTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.state = self.root / "cost-guard.json"

    def initialize(self, runs=10, pairs=("task",), labels=("A",)):
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"armList": [{"label": label} for label in labels]}))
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

    def test_projection_waits_for_exactly_two_runs_of_every_cell(self):
        self.initialize(runs=10, pairs=tuple("task%d" % n for n in range(5)),
                        labels=("A", "B-prime", "B", "csharp"))
        for _ in range(39):
            self.observe(4.01)
            self.assertIsNone(self.read()["projectionUsd"])
        with self.assertRaisesRegex(ValueError, "two-run-projection-exceeds-800"):
            self.observe(4.01)
        self.assertEqual(self.read()["projectionUsd"], "802.00")
        self.assertEqual(len(self.read()["records"]), 40)

    def test_projection_at_800_continues_and_is_not_recomputed(self):
        self.initialize(runs=10, pairs=tuple("task%d" % n for n in range(5)),
                        labels=("A", "B-prime", "B", "csharp"))
        for _ in range(40):
            self.observe(4)
        self.assertEqual(self.read()["projectionUsd"], "800")
        self.observe(20)
        self.assertEqual(self.read()["projectionUsd"], "800")
        self.assertFalse(self.read()["stopped"])

    def test_90_percent_stops_only_while_cells_remain(self):
        for runs in (40, 38):
            with self.subTest(runs=runs):
                self.root = Path(self.temp.name) / str(runs)
                self.root.mkdir()
                self.state = self.root / "cost-guard.json"
                self.initialize(runs=runs)
                self.observe(0)
                self.observe(0)
                for _ in range(35):
                    self.observe(20)
                if runs == 40:
                    with self.assertRaisesRegex(ValueError, "estimated-total-reached-90-percent"):
                        self.observe(20)
                else:
                    self.observe(20)
                self.assertEqual(self.read()["estimatedTotalUsd"], "720")
                self.assertEqual(self.read()["stopped"], runs == 40)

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
                self.observe(1)
                with self.assertRaises(ValueError):
                    self.observe(1, **option)
                self.assertIsNone(self.read()["projectionUsd"])
                with self.assertRaisesRegex(ValueError, "already stopped"):
                    self.observe(1)


if __name__ == "__main__":
    unittest.main()
