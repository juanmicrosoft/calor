#!/usr/bin/env python3
"""Exercise the project report's artifact and exit contracts without restoring the corpus."""

import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

import corpus_report as report


class CorpusReportTests(unittest.TestCase):
    real_count = staticmethod(report.count_o200k)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.output = self.root / "reports"
        subject = self.root / "bench/corpus/MediatR"
        library = subject / "src/MediatR"
        library.mkdir(parents=True)
        self.references = subject.parent / "density-references.json"
        self.references.write_text(json.dumps({"MediatR": {"calor_tokens": 1, "csharp_tokens": 1}}))
        (library / "MediatR.csproj").write_text("<Project><PropertyGroup><Nullable>enable</Nullable>"
                                                "</PropertyGroup></Project>")
        for name in ("Native", "Member", "Whole", "Unverified"):
            (library / f"{name}.cs").write_text(f"class {name} {{}}")
        (subject / "linked.cs").write_text("class Linked {}")
        (subject / ".git").write_text("not copied")
        (subject / "global.json").write_text("historical subject SDK")
        (self.root / "global.json").write_text("{}")
        for binary in ("src/Calor.Compiler/bin/Release/net10.0/calor.dll",
                       "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll"):
            (self.root / binary).parent.mkdir(parents=True)
            (self.root / binary).touch()
        self.messages = []
        self.restore_exit = self.migrate_exit = 0
        self.remove_row = self.wrong_head = self.dirty = self.no_records = False
        self.build_commands = []
        for module, attribute, replacement in (
                (report, "ROOT", self.root),
                (report, "PROJECTS", {"MediatR": report.PROJECTS["MediatR"]}),
                (report, "NATIVE_FLOORS", {"MediatR": 2}),
                (report, "git", self.fake_git),
                (report.subprocess, "check_output", lambda *args, **kwargs: "enable\n"),
                (report, "run_logged", self.fake_run),
                (report, "guards", self.fake_guards),
                (report, "run_inventory", self.fake_inventory),
                (report, "count_o200k", self.fake_count),
                (report, "index_contracts", self.fake_index)):
            patcher = patch.object(module, attribute, replacement)
            patcher.start()
            self.addCleanup(patcher.stop)

    contracts = frozenset()

    @staticmethod
    def fake_inventory(copy, rows):
        return {"files": [{"input": {"logicalPath": row["output"], "layer": row["class"]}}
                          for row in rows if row["class"] in ("native", "partly_preserved")]}

    def fake_guards(self, copy, rows, pin):
        self.assertEqual("fixture-commit", pin)
        self.assertEqual(5, len(rows))
        self.assertFalse(ET.parse(copy / "src/MediatR/MediatR.csproj").findall(".//Compile[@Remove]"))
        return {"records": [], "liftable": 0}

    @staticmethod
    def fake_count(paths):
        return {path: len(path.read_text()) for path in paths}

    def fake_index(self, directory):
        self.indexed = directory
        return set(self.contracts), set()

    def fake_git(self, directory, *args):
        if args[0] == "status":
            return " M dirty.cs" if self.dirty else ""
        if args[-1] == "HEAD" and directory != self.root and self.wrong_head:
            return "wrong"
        return "fixture-commit"

    def fake_run(self, command, copy, log):
        log.write_text("")
        if "restore" in command:
            self.assertFalse((copy / ".git").exists())
            self.assertFalse((copy / "global.json").exists())
            self.assertTrue((copy / "linked.cs").exists())
            self.assertIn("-p:NuGetAudit=false", command)
            return self.restore_exit
        if "build" in command:
            self.build_commands.append(command)
            xml = ET.parse(copy / command[2])
            self.assertEqual("enable", xml.findtext(".//Nullable"))
            self.assertEqual(4, len(xml.findall(".//Compile[@Remove]")))
            self.assertEqual(4, len(xml.findall(".//CalorCompile")))
            self.assertIsNotNone(xml.find("Import"))
            for argument in command:
                if argument.startswith("-p:CalorUnknownEffectReport="):
                    self.write_unknown_effects(Path(argument.split("=", 1)[1]))
            log.write_text("Subject.calr(1,1): Calor error Calor0407: missing row\n" +
                           "\n".join(f"Subject.cs({i},1): error CS0103: missing" for i in range(25)))
            return 1
        self.assertEqual(["--framework", "net6.0"], command[-2:])
        rows = []
        for name, losses, round_trip in (
                ("Native", [], "verified"),
                ("Member", [{"feature": "namespace-topology", "trigger": "fixture"}], "verified"),
                ("Whole", [{"feature": "whole-file-preservation"}], "verified"),
                ("Unverified", [], "failed"),
                ("linked", [], "not-run")):
            written = name != "linked"
            source = copy / (f"src/MediatR/{name}.cs" if written else "linked.cs")
            output = source.with_suffix(".calr") if written else None
            if written:
                output.write_text(f"module {name}\n")
            rows.append({"sourcePath": str(source), "outputPath": str(output) if output else None,
                         "status": 1 if written else 3, "losses": losses,
                         "issues": [{"message": s} for s in self.messages] if not written else [],
                         "conversionPaths": {"outcome": "unverified", "roundTrip": round_trip}
                         if written else None})
        raw = Path(command[command.index("--report") + 1])
        raw.write_text(json.dumps({"command": "migrate", "data": {"summary": {"totalFiles": 5},
                                   "fileResults": rows[:-1] if self.remove_row else rows}}))
        return self.migrate_exit

    def write_unknown_effects(self, directory):
        if self.no_records:
            return
        def record(source, declared, callables, charged, sites, callees):
            return {"schema_version": 1, "source": source, "measured": True,
                    "callables": {"total": callables, "declares_unknown": declared,
                                  "effects_assumed": 1, "body_charged_unknown": declared},
                    "sites": {"total": sites, "charged_unknown": charged},
                    "unknown_callees": [{"callee": c, "sites": n} for c, n in callees]}
        rows = {"Native.calr": record("Native.calr", 1, 4, 3, 10, [("System.Version..ctor", 2),
                                                                   ("r.Next", 1)]),
                "nested/Member.calr": record("nested/Member.calr", 0, 6, 1, 10,
                                             [("System.Version..ctor", 1)]),
                "Whole.calr": {"schema_version": 1, "source": "Whole.calr", "measured": False,
                               "reason": "compile stopped before the effect pass at Calor0100"}}
        for name, row in rows.items():
            path = directory / f"{name}.unknown-effects.json"
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(json.dumps(row))

    def run_report(self):
        with contextlib.redirect_stderr(io.StringIO()) as errors:
            code = report.main(["--output", str(self.output)])
        self.errors = errors.getvalue()
        return code

    def result(self):
        return json.loads((self.output / "MediatR.json").read_text())

    def test_partitions_are_independent_of_outcome_and_build(self):
        self.migrate_exit = 1
        self.assertEqual(0, self.run_report(), self.errors)
        data = self.result()
        self.assertEqual({"total": 5, "native": 2, "partly_preserved": 1,
                          "whole_file_preserved": 1, "unwritten": 1, "verified": 3}, data["files"])
        rows = {Path(row["path"]).stem: row for row in data["per_file"]}
        self.assertEqual("native", rows["Unverified"]["class"])
        self.assertEqual("failed", rows["Unverified"]["round_trip"])
        self.assertEqual(["fixture"], rows["Member"]["trigger"])
        self.assertEqual("unwritten", rows["linked"]["class"])
        self.assertEqual({"unknown_effect_share", "code_density", "nullable_oblivious", "guards", "proof_status"}, set(data["columns"]))
        self.assertEqual({"records": [], "liftable": 0}, data["columns"]["guards"])
        self.assertEqual({}, data["columns"]["nullable_oblivious"]["probe"])
        self.assertEqual("failed", data["columns"]["nullable_oblivious"]["probe_build"])
        self.assertEqual(3, len(self.build_commands))
        self.assertEqual({"unknown_effect_share": {
            "unknown_declared_share": 0.1, "unknown_charged_site_share": 0.2,
            "measured_files": 2,
            "not_measured_files": [{"path": "Whole.calr",
                                    "reason": "compile stopped before the effect pass at Calor0100"}],
            "callables": 10, "unknown_declared_callables": 1, "effects_assumed_callables": 2,
            "unknown_charged_body_callables": 1, "sites": 20, "unknown_charged_sites": 4,
            "distinct_unknown_callees": 2,
            "top_unknown_callees": [{"callee": "System.Version..ctor", "sites": 3},
                                    {"callee": "r.Next", "sites": 1}]}},
                         {"unknown_effect_share": data["columns"]["unknown_effect_share"]})
        archived = self.output / "unknown-effects/MediatR"
        self.assertTrue((archived / "nested/Member.calr.unknown-effects.json").is_file())
        self.assertEqual(3, json.loads((archived / "unknown-callees.json").read_text())[0]["sites"])
        self.assertIn("| MediatR | 1 / 10 (0.1) | 4 / 20 (0.2) | 1 | `System.Version..ctor` (3) |",
                      (self.output / "summary.md").read_text())
        self.assertEqual("not-run", data["tests"]["status"])
        for key in ("build", "build_effects_default"):
            self.assertEqual("failed", data[key]["status"])
            self.assertEqual(20, len(data[key]["errors"]))
            self.assertIn("Calor error Calor0407", data[key]["errors"][0])
        self.assertIn("-p:CalorEnforceEffects=false", self.build_commands[0])
        self.assertNotIn("-p:CalorEnforceEffects=false", self.build_commands[1])
        self.assertFalse(any("CalorUnknownEffectReport" in arg for arg in self.build_commands[0]))
        self.assertEqual(4, len(list((self.output / "migrated").rglob("*.calr"))))
        self.assertIn("#1782 (32a0d1f64)", (self.output / "summary.md").read_text())

    def test_nullable_probe_uses_fresh_copy_and_full_log(self):
        copy = self.root / "bench/corpus/MediatR"
        library = copy / "src/MediatR"
        rows = []
        original = b"\xef\xbb\xbfmodule X N block nullable oblivious\r\nmodule Payload nullable oblivious\r\n"
        for name, kind in (("Native", "native"), ("nested/Member", "partly_preserved"),
                           ("Whole", "whole_file_preserved")):
            path = library / f"{name}.calr"
            path.parent.mkdir(exist_ok=True)
            path.write_bytes(original)
            rows.append({"output": str(path.relative_to(copy)), "class": kind})
        rows.append({"output": None, "class": "unwritten"})
        self.write_unknown_effects(copy / report.UNKNOWN_EFFECTS)

        def probe(command, scratch, log):
            self.assertNotEqual(copy, scratch)
            self.assertFalse((scratch / report.UNKNOWN_EFFECTS).exists())
            self.assertIn(f"-p:CalorUnknownEffectReport={scratch / report.UNKNOWN_EFFECTS}", command)
            self.assertEqual(original.replace(b" nullable oblivious", b"", 1),
                             (scratch / rows[1]["output"]).read_bytes())
            self.assertEqual(original, (scratch / rows[2]["output"]).read_bytes())
            self.write_unknown_effects(scratch / report.UNKNOWN_EFFECTS)
            lines = [f"nested/Member.calr({i},1): Calor error Calor0272: bad" for i in range(22)]
            lines.append(f"{scratch / rows[1]['output']}(24,2): Calor warning Calor0711: warning")
            log.write_text("\n".join(lines + ["Build FAILED."] + lines))
            return 1

        with patch.object(report, "run_logged", probe):
            column = report.nullable_oblivious(copy, rows)
        self.assertEqual({"project_nullable": "enable", "native": {"modules": 1, "oblivious": 1},
                          "partly_preserved": {"modules": 1, "oblivious": 1},
                          "unwritten": 1, "whole_file_preserved": 1, "probe_build": "failed",
                          "probe": {rows[0]["output"]: "compiles clean",
                                    rows[1]["output"]: {"Calor0272": 22, "Calor0711": 1}}}, column)
        self.assertEqual(original, (copy / rows[1]["output"]).read_bytes())
        self.no_records = True
        with patch.object(report, "run_logged", probe), self.assertRaisesRegex(ValueError, "No scratch"):
            report.nullable_oblivious(copy, rows)

    def test_code_density_ratios_per_class_and_contracts(self):
        self.contracts = frozenset({"Unverified.calr"})
        self.assertEqual(0, self.run_report(), self.errors)
        density = self.result()["columns"]["code_density"]
        # Fake tokens are character counts: "module X\n" over "class X {}".
        part = lambda *names: {"files": len(names),
                               "calor_tokens": sum(len(f"module {n}\n") for n in names),
                               "csharp_tokens": sum(len(f"class {n} {{}}") for n in names)}
        for key, names in (("overall", ("Native", "Member", "Whole", "Unverified")),
                           ("native", ("Native", "Unverified")),
                           ("preserved", ("Member", "Whole")), ("partly_preserved", ("Member",)),
                           ("whole_file_preserved", ("Whole",)), ("with_contracts", ("Unverified",))):
            expected = part(*names)
            expected["ratio"] = round(expected["calor_tokens"] / expected["csharp_tokens"], 4)
            self.assertEqual(expected, {k: density[key][k] for k in expected}, key)
        self.assertEqual(0.4, density["native_file_fraction"])
        self.assertEqual("o200k_base (o200k proxy)", density["tokenizer"])
        self.assertEqual("MediatR", self.indexed.name)
        summary = (self.output / "summary.md").read_text()
        self.assertIn("## Code density (#1746, o200k proxy)", summary)
        self.assertIn("| MediatR | 0.4 (2 / 5) | ", summary)
        self.assertIn("(1 files) |\n", summary)

    def test_density_ceiling_uses_exact_totals_and_reports_signed_delta(self):
        self.references.write_text(json.dumps({"MediatR": {"calor_tokens": 750003, "csharp_tokens": 1000000}}))
        for change, expected, delta in ((-1, 0, "-1e-06"), (0, 0, "+0"), (1, 1, "+1e-06")):
            def count(paths):
                return {p: 250000 if p.suffix == ".cs" else
                        187500 + (3 + change if p.name == "Native.calr" else 0) for p in paths}

            with self.subTest(change=change), patch.object(report, "count_o200k", count):
                self.output = self.root / f"delta-{change}"
                self.assertEqual(expected, self.run_report(), self.errors)
                density = self.result()["columns"]["code_density"]
                self.assertEqual(0.75, density["overall"]["ratio"])
                self.assertEqual(change / 1000000, density["delta"])
                self.assertIn(f"| {(750003 + change) / 1000000:.9g} (4 files) | 0.750003 | {delta} |",
                              (self.output / "summary.md").read_text())
                if change > 0:
                    self.assertIn("MediatR: overall proxy density 0.750004 exceeds ceiling 0.750003", self.errors)

    def test_missing_reference_file_stops_before_measurement(self):
        self.references.unlink()
        with patch.object(report, "measure") as measure, contextlib.redirect_stderr(io.StringIO()) as errors:
            with self.assertRaises(SystemExit) as exit_status:
                report.main(["--output", str(self.output)])
            self.assertNotEqual(0, exit_status.exception.code)
            self.assertIn("density-references.json", errors.getvalue())
            measure.assert_not_called()

    def test_missing_or_invalid_density_reference_fails_without_losing_measurement(self):
        for i, references in enumerate(({}, {"MediatR": {"calor_tokens": 1, "csharp_tokens": 0}},
                                        {"MediatR": {"calor_tokens": True, "csharp_tokens": 1}})):
            with self.subTest(references=references):
                self.output = self.root / f"reference-{i}"
                self.references.write_text(json.dumps(references))
                self.assertEqual(1, self.run_report())
                self.assertIn("Invalid density reference for MediatR", self.errors)
                self.assertIn("overall", self.result()["columns"]["code_density"])

    def test_missing_density_or_zero_denominator_fails_the_job(self):
        for i, columns in enumerate(({}, {"code_density": lambda *_: {
                "overall": {"calor_tokens": 1, "csharp_tokens": 0}}})):
            with self.subTest(case=i), patch.object(report, "COLUMNS", columns):
                self.output = self.root / f"missing-{i}"
                self.assertEqual(1, self.run_report())
                self.assertIn("Invalid overall density", self.errors)
                self.assertIn("| MediatR | error | Invalid overall density", (self.output / "summary.md").read_text())

    def test_code_density_without_contracts_reads_not_applicable(self):
        self.assertEqual(0, self.run_report(), self.errors)
        density = self.result()["columns"]["code_density"]
        self.assertEqual({"files": 0, "calor_tokens": 0, "csharp_tokens": 0, "ratio": None},
                         {k: density["with_contracts"][k] for k in ("files", "calor_tokens",
                                                                    "csharp_tokens", "ratio")})
        self.assertIn("| n/a (0 files) |", (self.output / "summary.md").read_text())

    def test_code_density_without_the_counter_fails_the_column_only(self):
        with patch.object(report, "count_o200k", CorpusReportTests.real_count):
            self.assertEqual(1, self.run_report())
        columns = self.result()["columns"]
        self.assertIn("o200k counter not built", columns["code_density"]["error"])
        self.assertNotIn("error", columns["unknown_effect_share"])
        self.assertIn("| MediatR | error | ValueError", (self.output / "summary.md").read_text())

    def test_native_count_below_floor_fails_job_but_keeps_report(self):
        with patch.object(report, "NATIVE_FLOORS", {"MediatR": 3}):
            self.assertEqual(1, self.run_report())
        self.assertEqual(2, self.result()["files"]["native"])
        self.assertIn("MediatR: 2 native files, below the floor of 3", self.errors)
        self.assertIn("Native floors (#1647): MediatR 3.", (self.output / "summary.md").read_text())

    def test_nullable_regression_keeps_report_but_fails_job(self):
        self.messages = ["Generated output: CS8669: Nullable annotation; Calor1002"]
        self.assertEqual(1, self.run_report())
        linked = next(row for row in self.result()["per_file"] if row["class"] == "unwritten")
        self.assertEqual(["CS8669", "Calor1002"], linked["diagnostic_ids"])
        self.assertIn("linked.cs: CS8669", self.errors)

    def test_column_errors_do_not_suppress_other_columns_or_artifacts(self):
        def broken(copy, rows):
            raise RuntimeError("no measurement")

        def later(copy, rows):
            path = next(row["path"] for row in rows if row["class"] == "native")
            return {"module": (copy / path).with_suffix(".calr").read_text().strip()}

        with patch.object(report, "COLUMNS", {"throws": broken, "fails": lambda *_: {"error": "bad"},
                                             "later": later}):
            self.assertEqual(1, self.run_report())
        columns = self.result()["columns"]
        self.assertIn("no measurement", columns["throws"]["error"])
        self.assertEqual("bad", columns["fails"]["error"])
        self.assertEqual("module Native", columns["later"]["module"])
        self.assertTrue((self.output / "summary.md").is_file())

    def test_missing_unknown_effect_records_fail_the_column(self):
        self.no_records = True
        self.assertEqual(1, self.run_report())
        self.assertIn("wrote no unknown-effect records",
                      self.result()["columns"]["unknown_effect_share"]["error"])
        self.assertIn("| MediatR | error |", (self.output / "summary.md").read_text())

    def test_invalid_measurements_fail_closed(self):
        for setting, value, message in (("wrong_head", True, "committed pin"),
                                        ("dirty", True, "committed pin"),
                                        ("restore_exit", 1, "restore failed"),
                                        ("migrate_exit", 2, "crashed"),
                                        ("remove_row", True, "incomplete")):
            with self.subTest(setting=setting), patch.object(self, setting, value):
                self.output = self.root / setting
                self.assertEqual(1, self.run_report())
                self.assertIn(message, self.errors)
                self.assertFalse((self.output / "MediatR.json").exists())


    def test_guard_errors_retain_other_columns_and_suppress_reading(self):
        with patch.object(report, "guards", side_effect=ValueError("unwritten library file")):
            self.assertEqual(1, self.run_report())
        columns = self.result()["columns"]
        self.assertIn("unwritten library file", columns["guards"]["error"])
        self.assertNotIn("error", columns["code_density"])
        self.assertFalse((self.output / "guards.json").exists())


class GuardReadingTests(unittest.TestCase):
    @staticmethod
    def pooled(native, first, second):
        def column(total, liftable):
            return {"liftable": liftable, "records": [
                dict(file_status="native", liftable=i < liftable, liftable_wide=i < liftable,
                     null_guard=False, dominating=True, dispatch="static", shape="if-throw",
                     custom_message=False, exception="E", param_types=["int", "int"]) for i in range(total)]}
        return report.guard_summary([column(first, first), column(second, second), column(native-first-second, 0)])

    def test_registered_order_and_unrounded_boundaries(self):
        for n, a, b, expected in [(99, 0, 0, "not measurable"), (100, 9, 0, "drop"),
                                  (100, 10, 0, "hold"), (100, 25, 0, "hold"), (100, 23, 1, "hold"),
                                  (250, 24, 1, "go"), (251, 24, 1, "hold")]:
            with self.subTest(n=n, a=a, b=b):
                summary = self.pooled(n, a, b)
                self.assertEqual(expected, summary["reading"])
                self.assertEqual(n, summary["dominating"][0]["sites"])
        self.assertIsNone(self.pooled(0, 0, 0)["null_share"])


if __name__ == "__main__":
    unittest.main()
