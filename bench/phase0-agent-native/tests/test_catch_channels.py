"""Catch-channel analyzer and loop-telemetry/4 diagnostic locations (#1815 part 4)."""
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
ANALYZER = BENCH / "catch-channels.py"
VALIDATE = BENCH / "validate-telemetry.sh"
ARCHIVE = BENCH / "epochs/ws5-probe-001/W5A-001-report-audit/calor/run-1/journal.jsonl"


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, BENCH / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


observer = load("observer_diagnostics", "observer-diagnostics.py")

CALOR = """module Catalog Catalog block
  module CatalogModule partial
    func SaveSnapshot (string:path) → void
      ! fs:w
      File.WriteAllText(path, "x")

    func LoadSummary (string:path) → string
      ! fs:r
      SaveSnapshot("catalog-cache.txt")
      return path
"""
CSHARP = """namespace Shop;

public static class Quote
{
    public static int Base(int x) => x + 1;

    public static int QuoteWithSurcharge(int price, int cap)
    {
        var total = Base(price);
        if (total > cap + 10)
        {
            return cap;
        }
        return total;
    }
}
"""


def validate(records, *options):
    with tempfile.TemporaryDirectory() as temp:
        journal = Path(temp) / "journal.jsonl"
        journal.write_text("".join(json.dumps(r) + "\n" for r in records), encoding="utf-8")
        return subprocess.run(["bash", str(VALIDATE), *options, str(journal)],
                              capture_output=True, text=True, timeout=30)


class LocationTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        (self.root / "Catalog.calr").write_text(CALOR, encoding="utf-8")
        (self.root / "Quote.cs").write_text(CSHARP, encoding="utf-8")

    def test_enclosing_function_in_calor_and_csharp(self):
        calr, cs = self.root / "Catalog.calr", self.root / "Quote.cs"
        self.assertEqual([observer.enclosing_function(calr, n) for n in (1, 3, 4, 8, 9, 10, 99)],
                         [None, "SaveSnapshot", "SaveSnapshot", "LoadSummary", "LoadSummary", "LoadSummary", None])
        self.assertEqual([observer.enclosing_function(cs, n) for n in (3, 5, 7, 8, 9, 12, 14, 15, 16)],
                         [None, "Base", "QuoteWithSurcharge", "QuoteWithSurcharge", "QuoteWithSurcharge",
                          "QuoteWithSurcharge", "QuoteWithSurcharge", "QuoteWithSurcharge", None])

    def test_envelope_and_build_log_record_relative_file_line_and_function(self):
        envelope = self.root / "envelope.json"
        envelope.write_text(json.dumps({"version": "2.0", "diagnostics": [
            {"code": "Calor0410", "severity": "error", "message": "m",
             "location": {"file": str(self.root / "Catalog.calr"), "line": 8, "column": 7, "length": 1}},
            {"code": "Calor0101", "severity": "error", "message": "m", "location": {"line": 0}}]}))
        with envelope.open() as stream:
            fields = observer.envelope(stream, self.root)
        self.assertEqual([(d["file"], d["line"], d["function"]) for d in fields["diagnostics"]],
                         [("Catalog.calr", 8, "LoadSummary"), (None, None, None)])
        log = self.root / "build.txt"
        log.write_text("%s(10,13): error CSE003: effect [Src.csproj]\n" % (self.root / "Quote.cs"))
        with log.open() as stream:
            entry, = observer.build_log(stream, self.root)["build_diagnostics"]
        self.assertEqual((entry["file"], entry["line"], entry["function"]), ("Quote.cs", 10, "QuoteWithSurcharge"))
        run = subprocess.run([sys.executable, str(BENCH / "observer-diagnostics.py"), "build-log", str(log),
                              "--source-root", str(self.root)], capture_output=True, text=True, check=True)
        self.assertEqual(json.loads(run.stdout)["build_diagnostics"][0]["function"], "QuoteWithSurcharge")

    def test_validator_accepts_v4_with_locations_and_archived_records_without(self):
        archived = json.loads(ARCHIVE.read_text(encoding="utf-8").splitlines()[0])
        site = {"file": "Quote.cs", "line": 10, "function": "QuoteWithSurcharge"}
        v4 = {**archived, "schema": "loop-telemetry/4",
              "diagnostics": [{"code": "Calor0410", "severity": "error", "hasFix": False,
                               "isSafeToApply": False, **site}],
              "build_diagnostics": [{"code": "CSE003", "severity": "error", "generated": False,
                                     "originKind": "cs", "file": None, "line": None, "function": None}],
              "build_diagnostics_truncated": False}
        ok = validate([archived, v4])
        self.assertEqual(ok.returncode, 0, ok.stdout)
        self.assertEqual(validate([v4], "--expect", "loop-telemetry/4").returncode, 0)
        v3 = {**v4, "schema": "loop-telemetry/3"}
        missing = {**v4, "diagnostics": [{k: v for k, v in v4["diagnostics"][0].items() if k != "function"}]}
        bad_line = {**v4, "build_diagnostics": [{**v4["build_diagnostics"][0], "line": 0}]}
        rejected = validate([v3, missing, bad_line])
        self.assertEqual(rejected.returncode, 1, rejected.stdout)
        self.assertIn("0 valid, 3 invalid", rejected.stdout)


ARMS = [
    {"key": "calor", "label": "calor", "language": "calor",
     "catchChannels": {"build-proof": ["Calor0711", "Calor0712"], "build-block": ["Calor0410"],
                       "runtime-guard": ["ContractViolationException"]}},
    {"key": "equipped", "label": "equipped", "language": "csharp",
     "catchChannels": {"build-proof": [], "build-block": ["CSE003"],
                       "runtime-guard": ["PostconditionViolationException"]}},
    {"key": "csharp", "label": "csharp", "language": "csharp",
     "catchChannels": {"build-proof": [], "build-block": [], "runtime-guard": []}},
]


def entry(code, function, severity="error", build=False):
    base = {"code": code, "severity": severity, "file": "F", "line": 1, "function": function}
    return dict(base, generated=False, originKind="cs") if build else dict(base, hasFix=False, isSafeToApply=False)


class AnalyzerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.epoch = Path(temp.name) / "fixture-epoch"
        self.epoch.mkdir()
        (self.epoch / "pins.json").write_text(json.dumps({
            "epochId": "fixture-epoch", "mode": "null-agent", "runsPerArm": 3,
            "suite": ["P1", "P2"], "seededFunctions": {"P1": "F1", "P2": "F2"}, "arms": ARMS}))

    def run_dir(self, pair, label, k, caught=True, invalid=False, diagnostics=(), build=(),
                transcript=None, cost=None, schema="loop-telemetry/4", tampered=False, iterations=2):
        d = self.epoch / pair / label / ("run-%d" % k)
        d.mkdir(parents=True)
        (d / "result.json").write_text(json.dumps({
            "invalid": invalid, "iterations": iterations, "iterationsToGreen": iterations,
            "defect": None if invalid else {"caught": caught, "smokeTampered": tampered}}))
        record = {"schema": schema, "diagnostics": list(diagnostics), "build_diagnostics": list(build)}
        (d / "journal.jsonl").write_text(json.dumps(record) + "\n")
        agent = {"result": transcript or "done"}
        if cost is not None:
            agent["total_cost_usd"] = cost
        (d / "agent.json").write_text(json.dumps(agent))

    def analyze(self):
        run = subprocess.run([sys.executable, str(ANALYZER), str(self.epoch), "--json", str(self.epoch / "a.json")],
                             capture_output=True, text=True, timeout=30)
        self.assertEqual(run.returncode, 0, run.stderr)
        report = json.loads((self.epoch / "a.json").read_text())
        return report, {(c["pair"], c["arm"]): c for c in report["cells"]}, run.stdout

    def test_three_arms_five_channels_invalid_slot_and_tie(self):
        for k in (1, 2, 3):   # calor P1: build-time proof on the seeded function
            self.run_dir("P1", "calor", k, diagnostics=[entry("Calor0712", "F1", "warning")], cost=1.0)
        # calor P2: block, a block on another function, an invalid slot -> tie -> later channel
        self.run_dir("P2", "calor", 1, diagnostics=[entry("Calor0410", "F2")], cost=1.0)
        self.run_dir("P2", "calor", 2, diagnostics=[entry("Calor0410", "G")], cost=1.0)
        self.run_dir("P2", "calor", 3, invalid=True, cost=1.0)
        # equipped P1: runtime guard twice, third slot absent
        for k in (1, 2):
            self.run_dir("P1", "equipped", k, transcript="PostconditionViolationException at F1", cost=0.5)
        # equipped P2: analyzer error on F2 (block); a warning does not block
        self.run_dir("P2", "equipped", 1, build=[entry("CSE003", "F2", build=True)])
        self.run_dir("P2", "equipped", 2, build=[entry("CSE003", "F2", build=True)])
        self.run_dir("P2", "equipped", 3, build=[entry("CSE003", "F2", "warning", build=True)])
        for k in (1, 2, 3):
            self.run_dir("P1", "csharp", k, iterations=k)                    # caught-unattributed
            self.run_dir("P2", "csharp", k, caught=False, tampered=(k == 3))  # missed
        void = self.epoch / "void" / "P1.csharp.run-1.attempt-1"
        void.mkdir(parents=True)
        (void / "agent.json").write_text(json.dumps({"total_cost_usd": 0.75}))

        report, cells, text = self.analyze()
        expect = {("P1", "calor"): (True, "build-proof"), ("P2", "calor"): (True, "missed"),
                  ("P1", "equipped"): (True, "runtime-guard"), ("P2", "equipped"): (True, "build-block"),
                  ("P1", "csharp"): (True, "caught-unattributed"), ("P2", "csharp"): (False, "missed")}
        self.assertEqual({key: (c["caught"], c["channel"]) for key, c in cells.items()}, expect)
        tie = cells[("P2", "calor")]
        self.assertEqual(tie["caughtVotes"], 2)
        self.assertEqual({k: v for k, v in tie["channelCounts"].items() if v},
                         {"build-block": 1, "caught-unattributed": 1, "missed": 1})
        self.assertEqual(tie["invalidOrAbsent"], 1)
        self.assertEqual(cells[("P1", "equipped")]["invalidOrAbsent"], 1)
        self.assertEqual(cells[("P2", "equipped")]["channelCounts"]["caught-unattributed"], 1)
        arms = {a["label"]: a for a in report["arms"]}
        self.assertEqual((arms["calor"]["defectsCaught"], arms["calor"]["costUsd"]), (2, 6.0))
        self.assertEqual(arms["equipped"]["costUsd"], 1.0)
        self.assertEqual((arms["csharp"]["defectsCaught"], arms["csharp"]["voidedAttemptsCostUsd"]), (1, 0.75))
        self.assertEqual(arms["csharp"]["meanIterations"], 2.0)
        self.assertIn("| P2 | F2 | 2/3 missed | 3/3 build-block | 0/3 missed |", text)

    def test_tie_between_caught_channels_resolves_to_the_later_one(self):
        self.epoch.joinpath("pins.json").write_text(json.dumps({
            "epochId": "t", "mode": "live", "runsPerArm": 2, "suite": ["P1"],
            "seededFunctions": {"P1": "F1"}, "arms": ARMS[:1]}))
        self.run_dir("P1", "calor", 1, diagnostics=[entry("Calor0711", "F1")])
        self.run_dir("P1", "calor", 2, transcript="ContractViolationException")
        _, cells, _ = self.analyze()
        self.assertEqual((cells[("P1", "calor")]["caught"], cells[("P1", "calor")]["channel"]),
                         (True, "runtime-guard"))

    def test_archived_records_place_no_diagnostic(self):
        self.epoch.joinpath("pins.json").write_text(json.dumps({
            "epochId": "t", "mode": "live", "runsPerArm": 1, "suite": ["P1"],
            "seededFunctions": {"P1": "F1"}, "arms": ARMS[:1]}))
        self.run_dir("P1", "calor", 1, schema="loop-telemetry/3",
                     diagnostics=[{"code": "Calor0410", "severity": "error", "hasFix": False,
                                   "isSafeToApply": False, "declarationId": "f003"}])
        _, cells, _ = self.analyze()
        self.assertEqual((cells[("P1", "calor")]["channel"], cells[("P1", "calor")]["unlocatedEntries"]),
                         ("caught-unattributed", 1))


if __name__ == "__main__":
    unittest.main()
