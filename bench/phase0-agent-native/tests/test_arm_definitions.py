"""Arm definitions outside pair.json (#1815 part 1)."""
import importlib.util
import json
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

BENCH = Path(__file__).resolve().parents[1]
FIXTURE = BENCH / "tests/fixtures/arm-definitions"
PAIR = BENCH / "pairs/W5B-001-shipping-quote"
RUN_PAIR = BENCH / "run-pair.sh"

spec = importlib.util.spec_from_file_location("arm_definitions", BENCH / "arm-definitions.py")
arms = importlib.util.module_from_spec(spec)
spec.loader.exec_module(arms)

W5_PAIRS = sorted(p.name for p in (BENCH / "pairs").glob("W5*") if p.is_dir())


class ArmDefinitionTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def definition(self, key="trial", **fields):
        base = self.root / key
        base.mkdir(parents=True)
        doc = {"key": key, "label": key, "language": "csharp", "fixtures": "pair", **fields}
        (base / "arm.json").write_text(json.dumps(doc))
        return base

    def test_key_resolves_from_committed_test_definition(self):
        resolved = arms.resolve(PAIR, "csharp-alt", FIXTURE, "0.30", "csharp")
        self.assertEqual(resolved["label"], "csharp-alt")
        self.assertEqual(resolved["language"], "csharp")
        self.assertEqual(Path(resolved["starter"]), (PAIR / "csharp").resolve())
        self.assertEqual(resolved["referenceRel"], "reference/csharp")
        self.assertEqual(Path(resolved["project"]).name, "Src.csproj")
        self.assertEqual([Path(p).name for p in resolved["sideFiles"]], ["BannedSymbols.txt"])
        self.assertEqual(resolved["catchChannels"]["build-block"], ["RS0030"])
        self.assertEqual(resolved["catchChannels"]["build-proof"], [])
        self.assertEqual(resolved["overlay"]["seededFunction"], "QuoteWithSurcharge")
        self.assertTrue(resolved["outsidePair"])

    def test_test_project_differs_from_the_inline_project(self):
        inline = RUN_PAIR.read_text().split("<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>")[0]
        project = (FIXTURE / "csharp-alt/Src.csproj").read_text()
        self.assertIn("PackageReference", project)
        self.assertNotIn(project, inline)

    def test_overlays_cover_the_nine_pairs_with_the_described_function(self):
        self.assertEqual(len(W5_PAIRS), 9)
        for pair in W5_PAIRS:
            overlay = arms.resolve(BENCH / "pairs" / pair, "csharp-alt", FIXTURE, "0.30")["overlay"]
            description = json.loads((BENCH / "pairs" / pair / "defect.json").read_text())["description"]
            self.assertTrue(description.startswith(overlay["seededFunction"] + " "), pair)

    def test_unknown_key_is_refused(self):
        with self.assertRaisesRegex(ValueError, "no arm definition"):
            arms.resolve(PAIR, "csharp-missing", FIXTURE, "0.30")

    def test_run_pair_refuses_an_unknown_key_before_any_build(self):
        run = subprocess.run(["bash", str(RUN_PAIR), "--pair", str(PAIR), "--arm", "csharp",
                              "--arm-config", "csharp-missing", "--arm-definitions", str(FIXTURE),
                              "--null-agent", "--out", str(self.root / "out")],
                             capture_output=True, text=True, timeout=60)
        self.assertEqual(run.returncode, 3, run.stderr)
        self.assertIn("no arm definition", run.stderr)
        self.assertFalse((self.root / "out").exists())

    def test_outside_pair_definitions_need_the_source_selection_option(self):
        with self.assertRaisesRegex(ValueError, "only under --syntax 0.30"):
            arms.resolve(PAIR, "csharp-alt", FIXTURE, None)
        base = self.definition("per-pair-arm", fixtures="per-pair")
        (base / "pairs" / PAIR.name / "starter").mkdir(parents=True)
        with self.assertRaisesRegex(ValueError, "only under --syntax 0.30"):
            arms.resolve(PAIR, "per-pair-arm", self.root, None)
        resolved = arms.resolve(PAIR, "per-pair-arm", self.root, "0.30")
        self.assertEqual(Path(resolved["starter"]), (base / "pairs" / PAIR.name / "starter").resolve())
        self.assertIsNone(resolved["reference"])

    def test_pair_fixture_definition_without_project_needs_no_option(self):
        self.definition("plain", catchChannels={"runtime-guard": ["X"]})
        resolved = arms.resolve(PAIR, "plain", self.root, None)
        self.assertFalse(resolved["outsidePair"])
        self.assertIsNone(resolved["overlay"])

    def test_calor_binding_is_recorded_and_language_checked(self):
        self.definition("arm-a", language="calor", armRepoRoot="/x", calorDll="/x/calor.dll")
        resolved = arms.resolve(PAIR, "arm-a", self.root, None, "calor")
        self.assertEqual(resolved["binding"], {"armRepoRoot": "/x", "calorDll": "/x/calor.dll"})
        with self.assertRaisesRegex(ValueError, "does not match"):
            arms.resolve(PAIR, "arm-a", self.root, None, "csharp")

    def test_initialized_workspace_binding_reaches_run_pair(self):
        self.definition("init", language="calor", initializedWorkspace=True, syntax="0.30")
        resolved = arms.resolve(PAIR, "init", self.root, "0.30", "calor")
        self.assertEqual(resolved["binding"], {"initializedWorkspace": True, "syntax": "0.30"})
        spec = importlib.util.spec_from_file_location("run_arms_epoch", BENCH / "run-arms-epoch.py")
        epoch = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(epoch)
        arm = {"key": "init", "label": "calor+initialized", "language": "calor", "definition": {},
               "binding": resolved["binding"]}
        # run-pair.sh's initialized mode admits only its ordinary calor arm, with no label override.
        self.assertEqual(epoch.run_pair_args(arm, PAIR, None),
                         ["--pair", str(PAIR), "--arm", "calor", "--arm-config", "calor", "--syntax", "0.30",
                          "--initialized-workspace"])
        self.assertNotIn("--initialized-workspace", epoch.run_pair_args(arm, PAIR, None, canary=True))

    def test_invalid_definitions_are_refused(self):
        cases = {
            "calor": ({}, "reserved"),
            "badkey": ({"key": "other"}, "does not equal"),
            "unknown": ({"extra": 1}, "unknown keys"),
            "calorproj": ({"language": "calor", "project": "p"}, "csharp definitions only"),
            "escape": ({"project": "../x"}, "leaves the definition"),
            "channel": ({"catchChannels": {"elsewhere": []}}, "catchChannels"),
            "binding": ({"calorDll": "/x"}, "csharp arm has none"),
            "syntax": ({"syntax": "0.29"}, "only 0.30"),
            "initcs": ({"initializedWorkspace": True}, "only on a calor arm"),
        }
        for key, (fields, message) in cases.items():
            with self.subTest(key=key):
                if key != "calor":
                    base = self.root / key
                    base.mkdir()
                    (base / "arm.json").write_text(json.dumps(
                        {"key": key, "label": key, "language": "csharp", "fixtures": "pair", **fields}))
                with self.assertRaisesRegex(ValueError, message):
                    arms.load_definition(key, self.root)

    def test_pair_json_keys_take_precedence(self):
        with self.assertRaisesRegex(ValueError, "takes precedence"):
            arms.resolve(PAIR, "csharp", FIXTURE)

    def test_overlay_states_are_validated(self):
        base = self.definition("states")
        good = [{"seededFunction": "F", "starterState": "build-blocked", "diagnostic": "CS1"},
                {"seededFunction": "F", "starterState": "smoke-fails", "exception": "E"},
                {"seededFunction": "F", "starterState": "unmatched"}]
        bad = [({"seededFunction": "f003", "starterState": "x"}, "starterState"),
               ({"seededFunction": "F", "starterState": "build-blocked"}, "requires diagnostic"),
               ({"seededFunction": "F", "starterState": "unmatched", "exception": "E"}, "own state"),
               ({"seededFunction": "1F", "starterState": "unmatched"}, "function name")]
        overlay = base / "pairs" / PAIR.name / "overlay.json"
        overlay.parent.mkdir(parents=True)
        for doc in good:
            overlay.write_text(json.dumps(doc))
            self.assertEqual(arms.resolve(PAIR, "states", self.root)["overlay"]["starterState"],
                             doc["starterState"])
        for doc, message in bad:
            overlay.write_text(json.dumps(doc))
            with self.assertRaisesRegex(ValueError, message):
                arms.resolve(PAIR, "states", self.root)

    def test_project_hashes_report_missing_side_files(self):
        src = self.root / "src"
        src.mkdir()
        shutil.copyfile(FIXTURE / "csharp-alt/Src.csproj", src / "Src.csproj")
        definition = arms.load_definition("csharp-alt", FIXTURE)
        hashes = arms.project_hashes(src, definition)
        self.assertEqual(hashes["Src.csproj"], definition["projectSha256"])
        self.assertIsNone(hashes["BannedSymbols.txt"])


if __name__ == "__main__":
    unittest.main()
