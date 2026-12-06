"""Provider-free controls for API-price-equivalent telemetry, not actual charges."""
import importlib.util
import json
from pathlib import Path
import re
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
PAIRS = guard.STAGE1_PAIRS
REGISTRATION = BENCH / "registrations" / "eval-0.30.json"


class CostGuardTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.state = self.root / "cost-guard.json"

    def initialize(self, runs=10, pairs=PAIRS, entries=STAGE1):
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
                (output / "result.json").write_text(json.dumps(
                    {"pair": PAIRS[0], "run": 1, "invalid": False}))
                if report is not None:
                    (output / "agent.json").write_text(report)
                with self.assertRaisesRegex(ValueError, "missing-or-invalid-cost-data"):
                    guard.observe(self.state, output, PAIRS[0], "A", 1)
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
                                 str(self.state), str(pins), "10", *PAIRS],
                                capture_output=True, text=True, timeout=60)
        self.assertEqual(result.returncode, 4)
        self.assertIn("Stage-1 cost guard STOP", result.stderr)
        self.assertFalse(self.state.exists())
        self.state = self.root / "reordered.json"
        self.initialize(entries=[csharp, b, prime, a])
        self.assertEqual([(cell["pair"], cell["label"]) for cell in self.read()["cells"]],
                         [(pair, label) for pair in PAIRS
                          for label in ("csharp", "B", "B-prime", "A")])

    def test_stage1_pairs_match_the_registration(self):
        registered = json.loads(REGISTRATION.read_text())["design"]["pairs"]
        self.assertEqual(len(guard.STAGE1_PAIRS), len(set(guard.STAGE1_PAIRS)))
        self.assertEqual(list(guard.STAGE1_PAIRS), registered)
        script = (BENCH / "run-epoch.sh").read_text()
        required = re.search(r"\[([^\]]*)\]\s+as \$required", script)
        self.assertIsNotNone(required)
        self.assertEqual(re.findall(r'"([^"]+)"', required.group(1)), registered)
        message = re.search(r"requires --pairs to select exactly ([^:]*):", script)
        self.assertIsNotNone(message)
        self.assertEqual(re.split(r", | and ", message.group(1)), registered)

    def test_only_the_registered_stage1_pairs_initialize_a_plan(self):
        cases = {
            "missing": PAIRS[1:],
            "extra": (*PAIRS, "N1-001-string-utils"),
            "substituted": ("N1-001-string-utils", *PAIRS[1:]),
            "duplicate": (*PAIRS, PAIRS[0]),
            "duplicate replacing a pair": (PAIRS[0], PAIRS[0], *PAIRS[2:]),
            "single unregistered pair": ("task",),
        }
        for name, pairs in cases.items():
            with self.subTest(case=name):
                self.state = self.root / ("rejected-%s.json" % name)
                with self.assertRaisesRegex(ValueError, "distinct nonempty pairs|exactly the registered pairs"):
                    self.initialize(pairs=pairs)
                self.assertFalse(self.state.exists())
        self.state = self.root / "empty.json"
        with self.assertRaises(ValueError):
            self.initialize(pairs=())
        self.assertFalse(self.state.exists())
        pins = self.root / "pins.json"
        pins.write_text(json.dumps({"armList": list(STAGE1)}))
        for name in ("missing", "substituted"):
            with self.subTest(cli=name):
                result = subprocess.run([sys.executable, str(BENCH / "epoch-cost-guard.py"), "init",
                                         str(self.state), str(pins), "10", *cases[name]],
                                        capture_output=True, text=True, timeout=60)
                self.assertEqual(result.returncode, 4)
                self.assertIn("Stage-1 cost guard STOP", result.stderr)
                self.assertIn("exactly the registered pairs", result.stderr)
                self.assertFalse(self.state.exists())
        self.state = self.root / "reordered-pairs.json"
        self.initialize(pairs=tuple(reversed(PAIRS)))
        self.assertEqual([cell["pair"] for cell in self.read()["cells"][::len(STAGE1)]],
                         list(reversed(PAIRS)))

    def test_projection_waits_for_exactly_two_runs_of_every_cell(self):
        self.initialize(runs=10)
        for _ in range(39):
            self.observe(4.01)
            self.assertIsNone(self.read()["projectionUsd"])
        with self.assertRaisesRegex(ValueError, "two-run-projection-exceeds-800"):
            self.observe(4.01)
        self.assertEqual(self.read()["projectionUsd"], "802.00")
        self.assertEqual(len(self.read()["records"]), 40)

    def test_projection_at_800_continues_and_is_not_recomputed(self):
        self.initialize(runs=10)
        for _ in range(40):
            self.observe(4)
        self.assertEqual(self.read()["projectionUsd"], "800")
        self.observe(20)
        self.assertEqual(self.read()["projectionUsd"], "800")
        self.assertFalse(self.read()["stopped"])

    def test_90_percent_stops_only_while_cells_remain(self):
        # Twenty registered cells at three runs give 60 slots. After free $0 slots,
        # 36 slots of $20 reach $720 with 10 slots left (14 free) or none (24 free).
        # The two-run projection stays under $800 (780 and 480).
        for free in (14, 24):
            with self.subTest(free=free):
                self.root = Path(self.temp.name) / str(free)
                self.root.mkdir()
                self.state = self.root / "cost-guard.json"
                self.initialize(runs=3)
                costs = [0] * free + [20] * 36
                for cost in costs[:-1]:
                    self.observe(cost)
                if free == 14:
                    with self.assertRaisesRegex(ValueError, "estimated-total-reached-90-percent"):
                        self.observe(costs[-1])
                else:
                    self.observe(costs[-1])
                state = self.read()
                self.assertEqual(state["estimatedTotalUsd"], "720")
                self.assertEqual(state["projectionUsd"], "780" if free == 14 else "480")
                self.assertEqual(len(state["records"]), len(costs))
                self.assertEqual(state["stopped"], free == 14)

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
                for _ in range(len(self.read()["cells"]) * 2 - 1):
                    self.observe(1)
                with self.assertRaises(ValueError):
                    self.observe(1, **option)
                self.assertIsNone(self.read()["projectionUsd"])
                with self.assertRaisesRegex(ValueError, "already stopped"):
                    self.observe(1)


if __name__ == "__main__":
    unittest.main()
