"""#1802 part 2: the unknown-effect share of archived final-src/ trees.

The synthetic-tree cases stand in for the build with recorded output and need no .NET.
The end-to-end case builds a synthetic final-src/ with this checkout's Release Calor.Tasks
and is skipped when that assembly has not been built.
"""
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

BENCH = Path(__file__).resolve().parents[1]
REPO = BENCH.parents[1]
sys.path.insert(0, str(BENCH))
import eval_unknown  # noqa: E402

# Mirrors UnknownEffectRecorderTests: System.Version's constructors have no effect contract.
PROBE = """module Probe
  func Make public () → int
    ! unknown
    let System.Version:first = new System.Version()
    let System.Version:second = new System.Version()
    return 0
  func Pure public (int:value) → int
    !
    return System.Math.Abs(value)
"""


def record(source, callables, declares, sites, charged, callees=(), assumed=0):
    return {"schema_version": 1, "source": source, "measured": True,
            "callables": {"total": callables, "declares_unknown": declares, "effects_assumed": assumed,
                          "body_charged_unknown": declares},
            "sites": {"total": sites, "charged_unknown": charged},
            "unknown_callees": [{"callee": c, "sites": n} for c, n in callees], "callable_list": []}


def fake_build(records):
    def build(project, report_dir):
        assert (project.parent / "Src.csproj").is_file()
        assert "__REPO_ROOT__" not in project.read_text()
        report_dir.mkdir(parents=True)
        for path in project.parent.rglob("*.calr"):
            rows = records[path.name]
            (report_dir / (path.name + eval_unknown.SUFFIX)).write_text(json.dumps(rows))
        return 1  # The build status is ignored; only records count.
    return build


class SyntheticTreeTests(unittest.TestCase):
    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.scratch)

    def tree(self, name, *files):
        root = self.scratch / name / "final-src"
        root.mkdir(parents=True)
        for file in files:
            (root / file).write_text("module X\n")
        return root

    def test_shares_counts_callees_and_not_measurable_runs(self):
        build = fake_build({
            "A.calr": record("A.calr", 4, 1, 10, 3, [("System.Version..ctor", 2), ("Lib.Do", 1)], assumed=1),
            "B.calr": record("B.calr", 2, 0, 5, 1, [("Lib.Do", 1)]),
            "C.calr": {"schema_version": 1, "source": "C.calr", "measured": False,
                       "reason": "compile stopped before the effect pass at Calor0006"},
        })
        runs = [
            (1, eval_unknown.measure_run(self.tree("r1", "A.calr", "B.calr"), REPO, build)),
            (2, eval_unknown.measure_run(self.tree("r2", "B.calr"), REPO, build)),
            (3, eval_unknown.measure_run(self.tree("r3", "C.calr"), REPO, build)),
            (4, eval_unknown.measure_run(self.scratch / "missing" / "final-src", REPO, build)),
            (5, eval_unknown.measure_run(self.tree("r5", "Only.cs"), REPO, build)),
        ]
        summary = eval_unknown.summarize(runs)
        self.assertEqual((5, 2, 3), (summary["runs"], summary["measuredRuns"], summary["files"]))
        self.assertEqual({"numerator": 1, "denominator": 8, "share": 1 / 8}, summary["unknownDeclaredShare"])
        self.assertEqual({"numerator": 5, "denominator": 20, "share": 1 / 4}, summary["unknownChargedSiteShare"])
        self.assertEqual(1, summary["effectsAssumedCallables"])
        self.assertEqual([{"callee": "Lib.Do", "sites": 3}, {"callee": "System.Version..ctor", "sites": 2}],
                         summary["topUnknownCallees"])
        self.assertEqual([{"run": 3, "reason": "compile stopped before the effect pass at Calor0006"},
                          {"run": 4, "reason": "no final-src/ archived"},
                          {"run": 5, "reason": "final-src/ holds no .calr file"}], summary["notMeasurable"])
        table = "\n".join(eval_unknown.markdown({"B": {"summary": summary, "pairs": {"P": summary}}}))
        self.assertIn("| B | all pairs | 2 of 5 | 1 / 8 (12.5%) | 5 / 20 (25.0%) | 1 | `Lib.Do` (3) |", table)
        self.assertIn("| B | 1 | no final-src/ archived |", table)
        self.assertIn("no agent-written `.calor-effects.json`", table)

    def test_no_measured_run_is_not_measurable_not_zero(self):
        summary = eval_unknown.summarize([(1, "no final-src/ archived")])
        self.assertEqual("not measurable", summary["unknownDeclaredShare"])
        self.assertEqual("not measurable", summary["unknownChargedSiteShare"])
        table = "\n".join(eval_unknown.markdown({"A": {"summary": summary, "pairs": {}}}))
        self.assertIn("| A | all pairs | 0 of 1 | not measurable | not measurable | not measurable | not measurable |",
                      table)


TASKS = REPO / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll"


@unittest.skipUnless(TASKS.is_file() and shutil.which("dotnet"), "Release Calor.Tasks is not built")
class RecorderBuildTests(unittest.TestCase):
    def test_synthetic_final_src_through_the_compiler_recorder(self):
        with tempfile.TemporaryDirectory() as scratch:
            final = Path(scratch) / "final-src"
            final.mkdir()
            (final / "Probe.calr").write_text(PROBE, encoding="utf-8")
            records = eval_unknown.measure_run(final, REPO)
        self.assertIsInstance(records, list, records)
        summary = eval_unknown.summarize([(1, records)])
        self.assertEqual({"numerator": 1, "denominator": 2, "share": 0.5}, summary["unknownDeclaredShare"])
        self.assertEqual(2, summary["unknownChargedSiteShare"]["numerator"])
        self.assertEqual([{"callee": "System.Version..ctor", "sites": 2}], summary["topUnknownCallees"])
        listed = {c["name"]: c["declares_unknown"] for c in records[0]["callable_list"]}
        self.assertEqual({"Make": True, "Pure": False}, listed)


if __name__ == "__main__":
    unittest.main()
