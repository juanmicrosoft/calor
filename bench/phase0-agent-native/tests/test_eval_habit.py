"""Implementation controls for the item-9 habit attribution classifier (eval_habit.py).

These are not evaluation evidence and not the independent review the
registration's attributionContract requires before activation.
"""
import hashlib
import importlib.util
import io
import json
import os
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest


BENCH = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(BENCH))

import eval_habit as habit  # noqa: E402
from eval_trace import NA, _observer  # noqa: E402


REPO = BENCH.parents[1]
FIXTURE = json.loads((Path(__file__).parent / "fixtures/eval-habit/controls.json").read_text(encoding="utf-8"))
CONTROLS = {control["id"]: control for control in FIXTURE["controls"]}
FILE, FORMS = FIXTURE["file"], FIXTURE["forms"]
ROOT = "/ROOT"
DRAFT_COVERAGE = {
    "N1-003-csv-row": ["var", "set", "type:name"],
    "W3-003-kv-journal": ["var", "set", "type:name", "each"],
    "W1-002-usage-billing": ["header =>", "type:name"],
    "W2-003-window-stats": ["var", "header =>", "set", "type:name"],
    "W2-004-interval-clip": ["var", "header =>", "set", "type:name"],
}


def compiler():
    """The compiler under test: CALOR_HABIT_COMPILER pins one, else this checkout's build."""
    pinned = os.environ.get("CALOR_HABIT_COMPILER")
    candidates = [Path(pinned)] if pinned else [REPO / f"src/Calor.Compiler/bin/{c}/net10.0/calor.dll"
                                                for c in ("Debug", "Release")]
    found = next((path for path in candidates if path.is_file()), None)
    return found if found and shutil.which("dotnet") else None


def compile_source(dll, text):
    """Compile one HabitControls.calr exactly as the observer does; diagnostics keep source spans."""
    with tempfile.TemporaryDirectory() as temp:
        root = Path(os.path.realpath(temp))
        (root / "Directory.Build.props").write_text("<Project />\n", encoding="utf-8")
        (root / FILE).write_bytes(text.encode("utf-8"))
        run = subprocess.run(["dotnet", str(dll), "--input", str(root / FILE), "--enforce-effects", "--contract-mode",
                              "debug", "--no-telemetry", "--format", "json"], cwd=root, capture_output=True,
                             text=True, timeout=300, env={**os.environ, "CALOR_HOME": str(root)})
        doc = json.loads(run.stdout)
        out = []
        for d in doc["diagnostics"]:
            location = d["location"]
            if location["file"] != str(root / FILE):
                raise AssertionError(f"unexpected diagnostic file {location['file']}")
            out.append({"code": d["code"], "severity": d["severity"], "message": d["message"],
                        "line": location["line"], "column": location["column"], "length": location["length"]})
        return out


def located(diagnostics, root=ROOT):
    return [{"code": d["code"], "severity": d["severity"], "message": d["message"],
             "location": {"file": f"{root}/{FILE}", "line": d["line"], "column": d["column"], "length": d["length"]}}
            for d in diagnostics]


def before_files(control):
    """A control's prior source; ``before: null`` is a newly written file."""
    return {} if control["before"] is None else {FILE: control["before"]}


REPAIRS = {c["repair"]["after"]: c["repair"]["diagnostics"] for c in CONTROLS.values() if "repair" in c}
REPAIR_OPTIONS = list(habit.REPAIR_OPTIONS[0])


def recorded_repair(files):
    """Answer a native var repair compile from the fixture; any unrecorded repair fails the test."""
    if set(files) != {FILE} or files[FILE] not in REPAIRS:
        raise AssertionError(f"unrecorded repair compile: {files}")
    return located(REPAIRS[files[FILE]]), [ROOT]


class FakeCompiler:
    """Stands in for PinnedCompiler: a recorded hash and a repair callable."""

    def __init__(self, sha256="f" * 64, compile=recorded_repair):
        self.sha256, self.compile, self.options = sha256, compile, []

    def repair(self, options):
        self.options.append(list(options))
        return self.compile


RECORDED = FakeCompiler()


def expected(**outcomes):
    names = {"header": "header =>", "type_name": "type:name"}
    return dict.fromkeys(FORMS, False) | {names.get(k, k): v for k, v in outcomes.items()}


def edit_call(control, path=f"/work/ws/src/{FILE}"):
    if control["edit"]["tool"] == "Write":
        return "Write", {"file_path": path, "content": control["after"]}
    return "Edit", {"file_path": path, "old_string": control["edit"]["old_string"],
                    "new_string": control["edit"]["new_string"]}


class Archive:
    """A synthetic run directory written with the observer's own snapshot and envelope code."""

    def __init__(self, directory, before):
        self.dir, self.events, self.journal = directory, [], []
        self.snapshot("baseline", before, {"root": None, "realRoot": None, "envelopeSha256": None,
                                           "compilerSha256": None, "compilerOptions": None})

    def snapshot(self, name, files, extra):
        stage = self.dir / ".stage" / name
        for rel, text in files.items():
            (stage / rel).parent.mkdir(parents=True, exist_ok=True)
            (stage / rel).write_bytes(text.encode("utf-8"))
        _observer["write_snapshot"](self.dir, name, {Path(rel): stage / rel for rel in files}, extra)

    def tool(self, name, args, result="ok", is_error=False, answered=True):
        tid = f"toolu_{len(self.events)}"
        self.events.append({"type": "assistant", "message": {"id": f"msg_{len(self.events)}", "content": [
            {"type": "tool_use", "id": tid, "name": name, "input": args}]}})
        if answered:
            content = {"type": "tool_result", "tool_use_id": tid, "content": result}
            if is_error:
                content["is_error"] = True
            self.events.append({"type": "user", "message": {"content": [content]}})

    def check(self, after, diagnostics, calls=(), manifest=None, **row):
        """One edited, failing build check; ``calls`` are (tool, args[, kwargs]) issued before it.

        ``manifest`` overrides snapshot fields; a None value drops the field.
        """
        tree = hashlib.sha1(f"tree-{len(self.journal)}".encode()).hexdigest()
        raw = json.dumps({"version": "test", "diagnostics": diagnostics}).encode("utf-8")
        (self.dir / "envelopes").mkdir(exist_ok=True)
        (self.dir / "envelopes" / f"{tree}.json").write_bytes(raw)
        extra = {"root": ROOT, "realRoot": ROOT, "envelopeSha256": hashlib.sha256(raw).hexdigest(),
                 "compilerSha256": RECORDED.sha256, "compilerOptions": REPAIR_OPTIONS} | (manifest or {})
        self.snapshot(tree, after, {k: v for k, v in extra.items() if v is not None})
        for call in calls:
            self.tool(*call[:2], **(call[2] if len(call) > 2 else {}))
        self.tool("Bash", {"command": "dotnet build"}, result="Build FAILED", is_error=True)
        projected = _observer["envelope"](io.StringIO(raw.decode("utf-8")))
        self.journal.append({"schema": habit.TELEMETRY_SCHEMA, "iteration": len(self.journal) + 1, "cmd": "build",
                             "edited": True, "heldout_fail": 1, "src_tree_hash": tree,
                             "envelope_valid": projected["envelope_valid"], "diagnostics": projected["diagnostics"],
                             "diagnostics_truncated": projected["diagnostics_truncated"], "build_diagnostics": [],
                             "build_diagnostics_truncated": False} | row)
        return tree

    def classify(self, forms=FORMS, language="calor", compiler=RECORDED):
        return habit.classify_run(self.events, self.journal, self.dir, forms, language, compiler)


class ArchiveTestCase(unittest.TestCase):
    def archive(self, before):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        return Archive(Path(temp.name), before)

    def control_archive(self, control, **check):
        archive = self.archive(before_files(control))
        archive.check({FILE: control["after"]}, located(control["diagnostics"]), [edit_call(control)], **check)
        return archive


def classify_control(control, repair=recorded_repair):
    return habit.classify_source(before_files(control), {FILE: control["after"]}, located(control["diagnostics"]),
                                 FORMS, [ROOT], repair=repair)


class ControlTests(ArchiveTestCase):
    def test_fixture_ports_every_draft_control(self):
        self.assertEqual(95, len(CONTROLS))
        self.assertEqual(26, sum(c["draftDisposition"] is not None for c in CONTROLS.values()))
        self.assertEqual(list(habit.FORMS), FORMS)

    def test_controls_through_source_classifier(self):
        """``expected`` assumes the pinned compiler; ``repair`` records its native var repair compile."""
        for control in CONTROLS.values():
            with self.subTest(control["id"]):
                outcomes, records = classify_control(control)
                self.assertEqual(control["expected"], outcomes, records)

    def test_controls_through_run_archives(self):
        for control in CONTROLS.values():
            with self.subTest(control["id"]):
                outcomes, records = self.control_archive(control).classify()
                self.assertEqual(control["expected"], outcomes, records)

    def test_var_is_never_true_without_a_pinned_compiler(self):
        """Registration: "The native var Type:name repair must compile." Unverified, var is unknown."""
        for control in CONTROLS.values():
            with self.subTest(control["id"]):
                outcomes, records = classify_control(control, repair=None)
                unverified = {"var": NA} if control["expected"]["var"] is True else {}
                self.assertEqual(control["expected"] | unverified, outcomes, records)
                if unverified:
                    record = next(r for r in records if r["form"] == "var")
                    self.assertEqual("native var repair not verified: no pinned compiler supplied", record["reason"])

    def test_activation_review_probes(self):
        """Pre-activation probes; each outcome differs from the classifier merged at 892498685."""
        cases = {
            # L1: `int y;` was a measured negative. Its repair `var int:y` compiles cleanly.
            "csharp-uninitialized-local": ({"var": True}, {"var": "form diagnostic on a newly edited candidate"}),
            # L3: the C# assignment after `;` hides behind the line's native var head.
            "csharp-assignment-after-native-var": ({"var": NA, "set": NA}, {
                "var": "masked by an earlier compiler phase", "set": "masked by an earlier compiler phase"}),
            # L4 and L6: the C# local is a candidate, but its native repair does not compile.
            "csharp-unknown-type-local": ({"var": NA}, {
                "var": "native var repair not verified: the repaired file has Calor0410 at 3:5"}),
            "csharp-mismatched-type-local": ({"var": NA}, {
                "var": "native var repair not verified: the repaired file has Calor0202 at 4:5: Cannot assign int "
                       "to variable of type string"}),
            # H2: an interface member's arrow pre-existed; only its operator changed, so no body was replaced.
            "interface-postcondition-operator-edit": ({"header =>": NA}, {
                "header =>": "no evidence of expression-body substitution: an interface member needs no body"}),
            "interface-postcondition-new-file": ({"header =>": NA}, {
                "header =>": "no evidence of expression-body substitution: an interface member needs no body"}),
        }
        for name, (outcomes, reasons) in cases.items():
            with self.subTest(name):
                control = CONTROLS[name]
                self.assertEqual(dict.fromkeys(FORMS, False) | outcomes, control["expected"])
                _, records = classify_control(control)
                for form, reason in reasons.items():
                    self.assertIn(reason, next(r for r in records if r["form"] == form)["reason"])
        # The H2 diagnostic is the postcondition code at the edited arrow, so only intent is missing.
        self.assertIn(("Calor0202", 5, 7), {(d["code"], d["line"], d["column"])
                                            for d in CONTROLS["interface-postcondition-operator-edit"]["diagnostics"]})

    def test_second_activation_review_probes(self):
        """Pre-activation probes of bf5bcdae7, whose classifier settled each var/set outcome below as False."""
        MASKED = "masked by an earlier compiler phase"
        cases = {
            # HIGH: C# type order behind a native binding keyword declares no local the classifier resolves.
            "csharp-typed-var-binding": {"var": NA, "set": NA},
            "csharp-typed-let-binding": {"var": NA, "set": NA},
            "csharp-typed-var-without-initializer": {"var": NA, "set": NA},
            # MEDIUM: assignments and update operators embedded in keyword, foreach and set statements.
            "foreach-compound-assignment": {"var": NA, "set": NA, "each": True},
            "if-embedded-increment": {"var": NA, "set": NA},
            "while-embedded-decrement": {"var": NA, "set": NA},
            "set-postfix-increment": {"var": NA, "set": NA},
            # The same class: assignments nested in parentheses, `>>=`, and an increment in a C# initializer.
            "while-parenthesised-assignment": {"var": NA, "set": NA},
            "if-parenthesised-assignment": {"var": NA, "set": NA},
            "call-argument-assignment": {"var": NA, "set": NA},
            "if-embedded-shift-assignment": {"var": NA, "set": NA},
            "csharp-local-increment-initializer": {"var": NA, "set": NA},
        }
        for name, outcomes in cases.items():
            with self.subTest(name):
                control = CONTROLS[name]
                self.assertEqual(dict.fromkeys(FORMS, False) | outcomes, control["expected"])
                self.assertTrue(all(d["code"] == "Calor0100" for d in control["diagnostics"]))
                _, records = classify_control(control)
                # bf5bcdae7 already left the increment initializer's var unknown as an ambiguous site.
                changed = ("set",) if name == "csharp-local-increment-initializer" else ("var", "set")
                for form in changed:
                    self.assertIn(MASKED, next(r for r in records if r["form"] == form)["reason"])
        # A native verbatim binding stays modeled, so an unrelated parser error leaves it a measured negative.
        self.assertEqual(dict.fromkeys(FORMS, False),
                         CONTROLS["verbatim-binding-with-unrelated-parser-error"]["expected"])

    def test_third_activation_review_probes(self):
        """Pre-activation probes of 332f6541d, whose classifier settled every var and set outcome below as False."""
        MASKED = "masked by an earlier compiler phase"
        both = {"var": NA, "set": NA}
        cases = {
            # MEDIUM: an assignment or C# statement inside a one-line C# block brace.
            "if-block-assignment": both, "if-block-compound-assignment": both,
            "while-block-compound-assignment": both, "else-block-assignment": both,
            "do-block-compound-assignment": both, "lambda-block-compound-assignment": both,
            "csharp-local-then-block-assignment": both,
            # MEDIUM: a C# declaration in an out argument.
            "out-typed-declaration-argument": both, "out-var-declaration-argument": both,
            # Siblings: ref and discard declarations, declarations behind let/if, other C# blocks and `using var`.
            "ref-typed-declaration-argument": both, "out-var-discard-argument": both,
            "let-out-declaration-argument": both, "if-out-declaration-argument": both,
            "case-block-assignment": both, "try-block-assignment": both, "lock-block-assignment": both,
            "block-local-declaration": both, "lambda-block-statement": both, "csharp-using-declaration": both,
        }
        for name, outcomes in cases.items():
            with self.subTest(name):
                control = CONTROLS[name]
                self.assertEqual(dict.fromkeys(FORMS, False) | outcomes, control["expected"])
                self.assertTrue(all(d["code"] == "Calor0100" for d in control["diagnostics"]))
                _, records = classify_control(control)
                # The C# local was already an ambiguous var site at 332f6541d; only its block assignment was hidden.
                changed = ("set",) if name == "csharp-local-then-block-assignment" else ("var", "set")
                for form in changed:
                    self.assertIn(MASKED, next(r for r in records if r["form"] == form)["reason"])
        # Native out arguments, discards, type patterns and object initializers stay modeled: with an unrelated
        # parser error in G they remain measured negatives.
        for name in ("native-out-argument", "native-out-discard", "native-type-pattern-binding",
                     "native-object-initializer"):
            with self.subTest(name):
                control = CONTROLS[name]
                self.assertEqual(dict.fromkeys(FORMS, False), control["expected"])
                self.assertEqual(["Calor0100"], [d["code"] for d in control["diagnostics"]])
                self.assertIn("func G", control["after"])

    def test_known_reporter_failures(self):
        cases = {
            # Native postcondition plus an unrelated non-bool `if` (Calor0202).
            "native-postcondition-with-unrelated-error": ("header =>", False),
            # `foreach` inside a multi-line string plus an unrelated Calor0100.
            "multiline-string-with-unrelated-error": ("each", False),
            "csharp-later-parameter": ("type:name", True),
            "partial-parameter-edit": ("type:name", True),
            # Numeric `=>` in a header with a body has no expression-body intent.
            "expression-body-in-contract-header": ("header =>", NA),
        }
        for name, (form, outcome) in cases.items():
            with self.subTest(name):
                control = CONTROLS[name]
                if outcome is not True:
                    self.assertIn(habit.FORM_CODES[form][0], {d["code"] for d in control["diagnostics"]})
                self.assertIs(outcome, control["expected"][form]) if outcome is not NA else \
                    self.assertEqual(NA, control["expected"][form])

    def test_masked_form_checks_are_unknown(self):
        """Program.Compile stops after a failing phase, so a missing form code is not evidence of absence."""
        cases = {
            # Reviewer probe: Calor0100 at G stops the compile before ContractVerifier sees F's arrow.
            "parser-error-masks-expression-body": {"header =>": NA, "type:name": True},
            # Calor0007 is a lexer error: the parser never ran, so no form can be ruled out.
            "lexer-error-masks-every-form": dict.fromkeys(FORMS, NA),
            "type-error-masks-ambiguous-header": {"header =>": NA},
            "parser-error-masks-ambiguous-each": {"each": NA},
            # Calor0200 proves the file parsed, so the ambiguous site raised no Calor0100.
            "binder-error-proves-parse": {"each": False},
            # Reviewer probe: G's non-bool `if` stops the compile before ContractVerifier sees F's inline arrow.
            "type-error-masks-inline-expression-body": {"header =>": NA},
            "type-error-masks-inline-arrow-with-body": {"header =>": NA},
            # A definitely boolean inline postcondition on a callable with a body is native.
            "inline-boolean-postcondition-with-unrelated-error": {"header =>": False},
            # Reviewer probes: a single &, | or ^ root is untyped by ContractVerifier, so these
            # arrows are not native and G's non-bool `if` hides their Calor0202.
            "type-error-masks-bitwise-and-postcondition": {"header =>": NA},
            "type-error-masks-bitwise-or-postcondition": {"header =>": NA},
            "type-error-masks-bitwise-precedence-postcondition": {"header =>": NA},
            "type-error-masks-own-line-bitwise-postcondition": {"header =>": NA},
            # Reviewer probes: indexer, delegate, property and event arrows report Calor0100, not
            # Calor0202, so the parser error masks the header-arrow check.
            "indexer-inline-expression-body": {"header =>": NA},
            "indexer-accessor-expression-body": {"header =>": NA},
            "indexer-accessor-expression-body-with-non-bool-if": {"header =>": NA},
            "delegate-inline-arrow": {"header =>": NA},
            "property-inline-arrow": {"header =>": NA},
            "event-accessor-arrow": {"header =>": NA},
            # A field initializer lambda follows `=`; it is not a header arrow.
            "field-lambda-initializer": {"header =>": False},
            # Reviewer probes: the parser ends the postcondition at a trailing clause keyword and its
            # Calor0100/Calor0102 there stops the compile before ContractVerifier types `x + 1`.
            "trailing-requires-after-inline-arrow": {"header =>": NA},
            "trailing-assume-after-inline-arrow": {"header =>": NA},
        }
        MASKED = "masked by an earlier compiler phase"
        NEW_INDEXER = f"{MASKED} (no evidence of expression-body substitution: no single prior declaration"
        reasons = {
            "parser-error-masks-expression-body": {"header =>": "without its form diagnostic in span"},
            "lexer-error-masks-every-form": dict.fromkeys(FORMS, "lexer error in a newly edited file"),
            "type-error-masks-ambiguous-header": {"header =>": MASKED},
            "parser-error-masks-ambiguous-each": {"each": MASKED},
            "binder-error-proves-parse": {"each": "the compiler checked every newly edited site"},
            "type-error-masks-inline-expression-body": {"header =>": "without its form diagnostic in span"},
            "type-error-masks-inline-arrow-with-body": {"header =>": MASKED},
            "inline-boolean-postcondition-with-unrelated-error": {"header =>": "no newly edited site of this form"},
            "type-error-masks-bitwise-and-postcondition": {"header =>": MASKED},
            "type-error-masks-bitwise-or-postcondition": {"header =>": MASKED},
            "type-error-masks-bitwise-precedence-postcondition": {"header =>": MASKED},
            "type-error-masks-own-line-bitwise-postcondition": {"header =>": MASKED},
            "indexer-inline-expression-body": {"header =>": MASKED},
            # A newly declared indexer has no prior body, so its accessor arrow is ambiguous intent.
            "indexer-accessor-expression-body": {"header =>": NEW_INDEXER},
            "indexer-accessor-expression-body-with-non-bool-if": {"header =>": NEW_INDEXER},
            "delegate-inline-arrow": {"header =>": MASKED},
            "property-inline-arrow": {"header =>": MASKED},
            "event-accessor-arrow": {"header =>": MASKED},
            "field-lambda-initializer": {"header =>": "no newly edited site of this form"},
            "trailing-requires-after-inline-arrow": {"header =>": MASKED},
            "trailing-assume-after-inline-arrow": {"header =>": MASKED},
        }
        for name, outcomes in cases.items():
            with self.subTest(name):
                control = CONTROLS[name]
                self.assertTrue(set(outcomes.items()) <= set(control["expected"].items()))
                _, records = classify_control(control)
                for form, reason in reasons[name].items():
                    self.assertIn(reason, next(r for r in records if r["form"] == form)["reason"])

    def test_record_names_the_diagnostic_and_newly_edited_site(self):
        _, records = self.control_archive(CONTROLS["csharp-later-parameter"]).classify()
        record = next(r for r in records if r["form"] == "type:name")
        self.assertIs(True, record["outcome"])
        self.assertEqual(FILE, record["site"]["file"])
        self.assertEqual("Calor0100", record["diagnostic"]["code"])
        self.assertRegex(record["diagnostic"]["message"], "Expected a type:name parameter")

    def test_inline_header_arrow_is_a_site(self):
        """`func F (int:x) → int => x + 1` parses as a postcondition, like an own-line arrow."""
        _, records = self.control_archive(CONTROLS["inline-expression-body"]).classify()
        record = next(r for r in records if r["form"] == "header =>")
        self.assertIs(True, record["outcome"])
        self.assertEqual({"file": FILE, "line": 2, "column": 24}, record["site"])
        self.assertEqual(("Calor0202", 2, 24), (record["diagnostic"]["code"], record["diagnostic"]["line"],
                                                record["diagnostic"]["column"]))
        # A clean compile reached ContractVerifier: the native boolean inline arrow is not a site.
        control = CONTROLS["inline-boolean-postcondition-with-body"]
        self.assertEqual([], control["diagnostics"])
        self.assertEqual(expected(), control["expected"])


@unittest.skipUnless(compiler(), "calor.dll not built (or dotnet unavailable); set CALOR_HABIT_COMPILER to pin one")
class CompilerControlTests(ArchiveTestCase):
    def test_recorded_diagnostics_match_the_compiler(self):
        dll = compiler()
        sources = [c["after"] for c in CONTROLS.values()] + list(REPAIRS)
        with ThreadPoolExecutor(max_workers=min(8, os.cpu_count() or 1)) as pool:
            observed = dict(zip(sources, pool.map(lambda text: compile_source(dll, text), sources)))
        for name, control in CONTROLS.items():
            with self.subTest(name):
                self.assertEqual(control["diagnostics"], observed[control["after"]])
                if "repair" in control:
                    self.assertEqual(control["repair"]["diagnostics"], observed[control["repair"]["after"]])

    def test_pinned_compiler_reproduces_recorded_repairs(self):
        """The reporter's own repair compile, not the test helper, gives the recorded outcomes."""
        pinned = habit.PinnedCompiler(compiler())
        self.assertEqual(hashlib.sha256(Path(compiler()).read_bytes()).hexdigest(), pinned.sha256)
        for control in (c for c in CONTROLS.values() if "repair" in c):
            with self.subTest(control["id"]):
                raw, roots = pinned.compile({FILE: control["repair"]["after"]}, REPAIR_OPTIONS)
                self.assertTrue(all(d["location"]["file"] in {f"{r}/{FILE}" for r in roots} for d in raw), raw)
                self.assertEqual(control["repair"]["diagnostics"],
                                 [{"code": d["code"], "severity": d["severity"], "message": d["message"],
                                   **{k: d["location"][k] for k in ("line", "column", "length")}} for d in raw])
                outcomes, records = classify_control(control, repair=pinned.repair(REPAIR_OPTIONS))
                self.assertEqual(control["expected"], outcomes, records)

    def observe(self, control):
        """Real observer and compiler: baseline, Write, observe-calor --edited."""
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        ws, out = Path(temp.name) / "ws", Path(temp.name) / "out"
        (ws / "src").mkdir(parents=True)
        out.mkdir()
        (ws / "src" / FILE).write_bytes(control["before"].encode("utf-8"))
        observer = [sys.executable, str(BENCH / "observer-diagnostics.py")]
        subprocess.run([*observer, "snapshot-baseline", ws / "src", out], check=True, capture_output=True)
        (ws / "src" / FILE).write_bytes(control["after"].encode("utf-8"))
        tree = hashlib.sha1(b"end-to-end").hexdigest()
        run = subprocess.run([*observer, "observe-calor", ws / "src", out, tree, "dotnet", compiler(), "--edited"],
                             check=True, capture_output=True, text=True, timeout=300)
        fields = json.loads(run.stdout)
        archive = Archive.__new__(Archive)
        archive.dir, archive.events, archive.journal = out, [], []
        archive.tool("Write", {"file_path": str(ws / "src" / FILE), "content": control["after"]})
        archive.tool("Bash", {"command": "dotnet build"}, result="Build FAILED", is_error=True)
        archive.journal.append({"schema": habit.TELEMETRY_SCHEMA, "iteration": 1, "cmd": "build", "edited": True,
                                "heldout_fail": 1, "src_tree_hash": tree, "envelope_valid": fields["envelope_valid"],
                                "diagnostics": fields["diagnostics"], "diagnostics_truncated":
                                fields["diagnostics_truncated"], "build_diagnostics": [],
                                "build_diagnostics_truncated": False})
        return archive, json.loads((out / "source-snapshots" / f"{tree}.json").read_text())

    def test_observer_archive_end_to_end(self):
        archive, manifest = self.observe(CONTROLS["csharp-parameter-order"])
        outcomes, records = archive.classify()
        self.assertEqual(expected(type_name=True), outcomes, records)
        self.assertEqual(os.path.realpath(manifest["root"]), manifest["realRoot"])
        # The observer records the compiler bytes and options the reporter needs to recompile repairs.
        self.assertEqual(hashlib.sha256(Path(compiler()).read_bytes()).hexdigest(), manifest["compilerSha256"])
        self.assertEqual(REPAIR_OPTIONS, manifest["compilerOptions"])
        baseline = json.loads((archive.dir / "source-snapshots" / "baseline.json").read_text())
        self.assertEqual((None, None), (baseline["compilerSha256"], baseline["compilerOptions"]))

    def test_observer_archive_verifies_var_repairs_end_to_end(self):
        control = CONTROLS["csharp-typed-local-then-mutated"]
        archive, _ = self.observe(control)
        outcomes, records = archive.classify(compiler=habit.PinnedCompiler(compiler()))
        self.assertEqual(control["expected"], outcomes, records)
        self.assertIs(True, outcomes["var"])
        for name, other, reason in (("no compiler", None, "no pinned compiler supplied"),
                                    ("another compiler", RECORDED, "not the one that produced the snapshot")):
            with self.subTest(name):
                outcomes, records = archive.classify(compiler=other)
                self.assertEqual(NA, outcomes["var"], records)
                self.assertIn(reason, next(r for r in records if r["form"] == "var")["reason"])


class LexicalTests(unittest.TestCase):
    def masked(self, text):
        masked, unsupported, _ = habit.mask(text)
        self.assertEqual(len(text), len(masked))
        self.assertEqual([i for i, ch in enumerate(text) if ch == "\n"], [i for i, ch in enumerate(masked) if ch == "\n"])
        return masked, unsupported

    def test_comments_strings_and_holes_are_masked(self):
        for text in ('let string:s = "a // b" // foreach x\n', 'let string:s = "v ${x + "foreach"} w"\n',
                     "let char:c = '\"'\n", 'let string:s = """\n  foreach x in y\n  set y 1\n  """\n'):
            with self.subTest(text):
                masked, unsupported = self.masked(text)
                self.assertEqual([], unsupported)
                self.assertNotIn("foreach", masked)
                self.assertNotIn("set y", masked)
                self.assertTrue(masked.startswith("let string:s =") or masked.startswith("let char:c ="))

    def test_unterminated_string_is_unsupported(self):
        _, unsupported = self.masked('let string:s = "open\n')
        self.assertTrue(unsupported)

    def test_pp_condition_is_masked_but_its_body_is_source(self):
        masked, _ = self.masked("pp DEBUG\n  set x 1\n")
        self.assertNotIn("DEBUG", masked)
        self.assertIn("set x 1", masked)

    def test_sites_need_callable_and_statement_context(self):
        text = ("module M\n  func F (int:x, string y) → int\n    !\n    => x > 0\n    var int:n = 0\n"
                "    set n (n + 1)\n    int k = 3\n    k = k + 1\n    foreach (var c in \"ab\") { }\n    return n\n")
        sites = {(s["form"], s["kind"], text[s["start"]:s["end"]]) for s in habit.analyze(text)["sites"]}
        self.assertIn(("type:name", "candidate", "string y"), sites)
        self.assertIn(("var", "candidate", "int k = 3"), sites)
        self.assertIn(("set", "candidate", "k = k + 1"), sites)
        # A boolean postcondition on a callable with a body is native; a numeric one is ambiguous.
        self.assertNotIn("header =>", {form for form, *_ in sites})
        numeric = text.replace("=> x > 0", "=> x + 1")
        self.assertIn(("header =>", "ambiguous", "=> x + 1"),
                      {(s["form"], s["kind"], numeric[s["start"]:s["end"]]) for s in habit.analyze(numeric)["sites"]})
        self.assertEqual({"each"}, {f for f, k, t in sites if t.startswith("foreach")})
        self.assertNotIn("var int:n = 0", {t for *_, t in sites})
        self.assertNotIn("set n (n + 1)", {t for *_, t in sites})

    def test_inline_arrows_need_top_level_header_position(self):
        def arrows(text):
            return {(s["kind"], text[s["start"]:s["end"]]) for s in habit.analyze(text)["sites"]
                    if s["form"] == "header =>"}
        self.assertEqual({("candidate", "=> x + 1")}, arrows("module M\n  func F (int:x) → int => x + 1\n    !\n"))
        self.assertEqual({("ambiguous", "=> x + 1")},
                         arrows("module M\n  func F (int:x) → int => x + 1\n    !\n    return x\n"))
        self.assertEqual(set(), arrows("module M\n  func F (int:x) → int => result >= x\n    !\n    return x\n"))
        # Arrows in parameter defaults, attributes, strings and comments are not header arrows.
        for text in ("module M\n  func F (Func<int, int>:f = (y) => y) → int\n    !\n    return 1\n",
                     "module M\n  func F [Tag(x => x)] (int:x) → int\n    !\n    return x\n",
                     'module M\n  func F (string:s = "=> 1") → int // => 2\n    !\n    return 1\n'):
            with self.subTest(text):
                self.assertEqual(set(), arrows(text))
                self.assertEqual([], habit.reference_forms({FILE: text}, ["header =>"]))
        # Reference eligibility counts a native inline postcondition.
        self.assertEqual(["header =>"], habit.reference_forms(
            {FILE: "module M\n  func F (int:x) → int => result >= x\n    !\n    return x\n"}, ["header =>"]))

    def test_native_postcondition_needs_a_bool_typed_root(self):
        """ContractVerifier types comparisons, && and || as bool; single &, | and ^ roots get no type.

        Ternary, coalescing and bracketed roots are left undecided (not native), which is conservative.
        """
        native = ("x > 0 && x < 10", "x > 0 || y & 1", "a & b && c", "x == 1", "x == y is T", "result >= x",
                  "x >> 1 > 0", "true", "result > 0 ! cw", "exists int:i in 0..n : arr[i] < 0",
                  "forall int:i in 0..n : arr[i] > 0 && in_range", "forall int:i where i < n : arr[i] >= 0")
        undecided = ("x > 0 & x < 10", "result > 0 | x < 10", "x & 1 == 1", "x > 0 ^ x < 10", "x < y is bool",
                   "x << 2", "x > 0 ? true : false", "a ?? b", "(x > 0) & (x < 10)", "x + 1",
                   # The header loop ends the postcondition at a trailing clause or statement keyword.
                   "x + 1 requires x > 0", "x + 1 assume x > 0", "x + 1 where x > 0", "x + 1 in x > 0",
                   "x + 1 return x > 0")
        for expression in native + undecided:
            with self.subTest(expression):
                self.assertIs(expression in native, habit._definitely_boolean(" " + expression))

    def test_indexer_accessors_are_callables(self):
        text = ("module M\n  class C\n    this [int:i] → int\n      get => i + 1\n"
                "      set\n        int k = 3\n        k = k + 1\n")
        model = habit.analyze(text)
        sites = {(s["form"], s["kind"], text[s["start"]:s["end"]]) for s in model["sites"]}
        self.assertIn(("header =>", "candidate", "=> i + 1"), sites)
        self.assertIn(("var", "candidate", "int k = 3"), sites)
        self.assertIn(("set", "candidate", "k = k + 1"), sites)
        # The indexer head itself and a field initializer lambda are not callables or header sites.
        heads = {st["head"]: st["callable"] for st in model["statements"]}
        self.assertEqual({"this": False, "get": True, "set": True}, {h: heads[h] for h in ("this", "get", "set")})
        lambda_field = "module M\n  class C\n    field Func<int, int>:f = x => x + 1\n"
        self.assertEqual([], [s for s in habit.analyze(lambda_field)["sites"] if s["form"] == "header =>"])

    def test_hidden_mutations_are_unmodeled(self):
        # Native statements and C# forms a var, set or each site already models.
        modeled = ["var int:@base = x", "set @base @base + 1", "set y y - -1", "set y y + 1",
                  "let P:p = new P() { X = 1 }", "let P:q = p with { X = 2 }", "System.Console.WriteLine(x)",
                  "foreach (var v in xs)", "int k = 3", "k = k + 1", "int.TryParse(s, out n)",
                  "int.TryParse(s, out _)", "let Q:a = new { X = 1 }", "let int[]:b = new[] { 1, 2 }",
                  "if o is int n", "using r = F()"]
        hidden = ["var int y = x", "let int y", "if (x > 0) y++;", "while (y > 0) y--;", "set y++",
                  "while ((y = y - 1) > 0)", "F(y = 3)", "if (y > 0) y >>= 1;", "if (c) y += 1;",
                  "foreach (var v in xs) total += v;", "int k = x++;", "k = j = 0", "return y--",
                  "if (x > 0) { y = 1; }", "do { y -= 1; } while (y > 0);", "xs.ForEach(v => { total += v; })",
                  "if (x > 0) { int z; }", "int.TryParse(s, out int m)", "int.TryParse(s, out var p)",
                  "G(ref int q)", "using var w = F()"]
        text = "module M\n  func F (int:x) → int\n    !\n" + "".join(f"    {s}\n" for s in modeled + hidden)
        model = habit.analyze(text)
        unmodeled = {text[st["start"]:st["end"]].strip(): habit._unmodeled_mutation(model, k)
                     for k, st in enumerate(model["statements"]) if st["role"] == "body"}
        self.assertEqual(dict.fromkeys(modeled, False) | dict.fromkeys(hidden, True),
                         {s: unmodeled[s] for s in modeled + hidden})

    def test_changed_range_is_the_diff_not_the_write(self):
        intervals, points = habit.changes("module M\n  func F (int x) → int\n", "module M\n  func F (int x) → long\n")
        self.assertEqual([], points)
        self.assertTrue(all(start >= len("module M\n  func F (int x) → ") for start, _ in intervals))


class SourceRuleTests(unittest.TestCase):
    BASE = CONTROLS["csharp-parameter-order"]["before"]

    def classify(self, after, diagnostics, before=None, **kwargs):
        return habit.classify_source({FILE: self.BASE if before is None else before}, {FILE: after},
                                     diagnostics, FORMS, [ROOT], **kwargs)

    def diagnostic(self, code, message, line=2, column=10, length=1, file=f"{ROOT}/{FILE}"):
        return {"code": code, "severity": "error", "message": message,
                "location": {"file": file, "line": line, "column": column, "length": length}}

    def test_calor0410_is_not_a_habit_code(self):
        control = CONTROLS["expression-body-without-body"]
        effect = [self.diagnostic("Calor0410", "Effect violation", line=4, column=5)]
        outcomes, records = self.classify(control["after"], effect)
        # Never an event; the newly edited candidate without its Calor0202 stays unknown.
        self.assertEqual(expected(header=NA), outcomes)
        self.assertIn("without its form diagnostic in span", records[1]["reason"])

    def test_missing_form_diagnostic_on_a_candidate_is_unknown(self):
        """Reviewer probe: the outcome no longer depends on unrelated relevant errors elsewhere."""
        control = CONTROLS["parser-error-masks-expression-body"]
        diagnostics = located(control["diagnostics"])
        elsewhere = self.diagnostic("Calor0202", "Postcondition must be a boolean expression, got INT", line=1)
        for name, extra in (("only Calor0100 at G", []), ("plus a relevant error elsewhere", [elsewhere])):
            with self.subTest(name):
                outcomes, records = self.classify(control["after"], diagnostics + extra, before=control["before"])
                self.assertEqual(expected(header=NA, type_name=True), outcomes)
                record = next(r for r in records if r["form"] == "header =>")
                self.assertIn("without its form diagnostic in span", record["reason"])
                self.assertEqual(4, record["site"]["line"])

    def test_unmodeled_header_arrow_is_unknown_when_masked(self):
        """Any newly edited top-level arrow in a callable header that is not a modeled site relies on the verifier."""
        after = ("module HabitControls\n  func F (int:x) → int\n    !\n    requires x => 0\n    return x\n"
                 "  func G (int:y) → int\n    !\n    if y\n      return 1\n    return y\n")
        masked = [self.diagnostic("Calor0202", "IF condition must be bool, got int", line=8, column=8)]
        outcomes, records = self.classify(after, masked, before=CONTROLS["inline-expression-body"]["before"])
        self.assertEqual(expected(header=NA), outcomes)
        record = next(r for r in records if r["form"] == "header =>")
        self.assertIn("masked by an earlier compiler phase", record["reason"])
        self.assertEqual(4, record["site"]["line"])
        # Unmasked, the arrow is no postcondition site and the compiler reached the verifier.
        outcomes, _ = self.classify(after, [], before=CONTROLS["inline-expression-body"]["before"])
        self.assertEqual(expected(), outcomes)

    def test_matching_code_elsewhere_is_not_causal(self):
        control = CONTROLS["csharp-parameter-order"]
        moved = [d | {"location": d["location"] | {"line": 1, "column": 1}} for d in located(control["diagnostics"])]
        outcomes, records = self.classify(control["after"], moved)
        # A newly edited candidate exists, so the misplaced code is not evidence either way.
        self.assertEqual(NA, outcomes["type:name"], records)
        self.assertIn("without its form diagnostic in span", records[3]["reason"])
        # Without a newly edited candidate the same code is not an event.
        unchanged = CONTROLS["unchanged-wrong-parameter-in-whole-file-write"]
        outcomes, _ = habit.classify_source({FILE: unchanged["before"]}, {FILE: unchanged["after"]},
                                            located(unchanged["diagnostics"]), FORMS, [ROOT])
        self.assertIn("Calor0100", {d["code"] for d in unchanged["diagnostics"]})
        self.assertIs(False, outcomes["type:name"])

    def test_unknown_is_never_zero(self):
        control = CONTROLS["csharp-parameter-order"]
        diagnostics = located(control["diagnostics"])
        cases = {
            "edit context unavailable": self.classify(control["after"], diagnostics, edit_context_ok=False),
            "diagnostic outside archived source": self.classify(
                control["after"], [d | {"location": d["location"] | {"file": "/elsewhere/Other.calr"}}
                                   for d in diagnostics]),
            "diagnostic without location": self.classify(
                control["after"], [{k: v for k, v in d.items() if k != "location"} for d in diagnostics]),
        }
        for name, (outcomes, records) in cases.items():
            with self.subTest(name):
                self.assertEqual(NA, outcomes["type:name"], records)
        # Without edit context no form can be ruled out, with or without errors.
        for diagnostics in ([], diagnostics):
            outcomes, records = self.classify(control["after"], diagnostics, edit_context_ok=False)
            self.assertEqual(dict.fromkeys(FORMS, NA), outcomes)
            self.assertTrue(all(r["reason"] == "edit context unavailable" for r in records))

    def test_unsupported_edited_syntax_is_unknown(self):
        after = self.BASE.replace("return x\n", "return x\n    /* block */\n")
        error = [self.diagnostic("Calor0100", "Expected statement but found '/'", line=5, column=5)]
        outcomes, records = self.classify(after, error)
        self.assertEqual(NA, outcomes["set"], records)


    LOCAL = "A native expression statement must be an invocation or object creation."

    def test_var_repair_rewrites_csharp_locals_and_their_writes(self):
        prefix = self.BASE.replace("    return x\n", "")
        after = prefix + "    int y = x;\n    y = 5;\n    y += 2;\n    y++;\n    set y y + 1\n    return y\n"
        compiled = []

        def repair(files):
            compiled.append(files)
            return [], [ROOT]

        outcomes, records = self.classify(after, [self.diagnostic("Calor0100", self.LOCAL, 4, 5, 3)], repair=repair)
        self.assertIs(True, outcomes["var"], records)
        self.assertEqual([{FILE: prefix + "    var int:y = x\n    set y 5\n    set y y + (2)\n    set y y + 1\n"
                                       "    set y y + 1\n    return y\n"}], compiled)

    def test_var_repair_failures_are_unknown(self):
        control = CONTROLS["csharp-typed-local-then-mutated"]
        other = "module Other\n  func G public () → int\n    !\n    return 1\n"
        before, after = {FILE: control["before"], "Other.calr": other}, {FILE: control["after"], "Other.calr": other}
        diagnostics = located(control["diagnostics"])
        elsewhere = self.diagnostic("Calor0410", "Effect violation", 2, 3, file=f"{ROOT}/Other.calr")
        outside = self.diagnostic("Calor0410", "Effect violation", file="/elsewhere/Other.calr")
        warning = self.diagnostic("Calor0411", "Unknown effect", 4, 5) | {"severity": "warning"}
        cases = {
            "error in another file": ((lambda files: ([elsewhere], [ROOT])),
                                      "the repair compile reported Calor0410 in Other.calr, so the repaired file "
                                      "was not fully checked"),
            "error outside the archived sources": ((lambda files: ([outside], [ROOT])),
                                                   "the repair compile reported Calor0410 outside the archived "
                                                   "sources"),
            "compile failure": ((lambda files: "the repair compile failed: OSError"),
                                "the repair compile failed: OSError"),
            "reason in place of a compiler": ("the supplied compiler is not the one that produced the snapshot",
                                              "the supplied compiler is not the one that produced the snapshot"),
            "warnings only": ((lambda files: ([warning], [ROOT])), None),
        }
        for name, (repair, reason) in cases.items():
            with self.subTest(name):
                outcomes, records = habit.classify_source(before, after, diagnostics, FORMS, [ROOT], repair=repair)
                record = next(r for r in records if r["form"] == "var")
                if reason is None:
                    self.assertIs(True, outcomes["var"], records)
                else:
                    self.assertEqual(NA, outcomes["var"], records)
                    self.assertEqual("native var repair not verified: " + reason, record["reason"])

    def test_unrepairable_local_is_unknown_without_compiling(self):
        def repair(files):
            raise AssertionError("an unrepairable local must not be compiled")

        cases = {
            "    int y = x;\n    y = ;\n": "native var repair not verified: an assignment has no value",
            "    int y = x;\n    y++ + 1;\n": "native var repair not verified: an increment has trailing text",
            # Writes the model cannot follow leave the local ambiguous before any repair.
            "    int y = x;\n    Foo(ref y);\n": "relevant error on a newly edited ambiguous site",
            "    int y = x; y = 1;\n": "relevant error on a newly edited ambiguous site",
        }
        for body, reason in cases.items():
            with self.subTest(body):
                after = self.BASE.replace("    return x\n", body + "    return y\n")
                outcomes, records = self.classify(after, [self.diagnostic("Calor0100", self.LOCAL, 4, 5, 3)],
                                                  repair=repair)
                self.assertEqual(NA, outcomes["var"], records)
                self.assertEqual(reason, next(r for r in records if r["form"] == "var")["reason"])

    def test_header_arrow_needs_evidence_of_a_replaced_body(self):
        """Registration: without expression-body substitution in the edit context the event is unclassified."""
        prefix = self.BASE.replace("    return x\n", "")
        arrow = prefix + "    => x + 1\n"
        overload = "  func F (string:s) → int\n    !\n    return 0\n"
        abstract = "module HabitControls\n  class Base abstract\n    func Read abstract (int:x) → int\n      !\n"
        cases = {
            "abstract method": (abstract + "      => x > 0\n", abstract + "      => x + 1\n", 5, 7,
                                "an abstract, extern or partial declaration needs no body"),
            "newly written file": ({}, arrow, 4, 5, "the file is newly written"),
            "prior declaration without a body": (prefix + "    => x > 0\n", arrow, 4, 5,
                                                 "the prior declaration had no body"),
            "overloaded callable": (self.BASE + overload, arrow + overload, 4, 5,
                                    "no single prior declaration of this callable"),
            "replaced body": (self.BASE, arrow, 4, 5, None),
        }
        for name, (before, after, line, column, reason) in cases.items():
            with self.subTest(name):
                postcondition = self.diagnostic("Calor0202", "Postcondition must be a boolean expression, got int",
                                                line, column, 8)
                outcomes, records = habit.classify_source(before if isinstance(before, dict) else {FILE: before},
                                                          {FILE: after}, [postcondition], FORMS, [ROOT])
                record = next(r for r in records if r["form"] == "header =>")
                if reason is None:
                    self.assertIs(True, outcomes["header =>"], records)
                else:
                    self.assertEqual(NA, outcomes["header =>"], records)
                    self.assertIn("no evidence of expression-body substitution: " + reason, record["reason"])

class RunTests(ArchiveTestCase):
    WRONG = CONTROLS["csharp-parameter-order"]
    LATER = CONTROLS["csharp-later-parameter"]

    def wrong_archive(self, **row):
        archive = self.archive({FILE: self.WRONG["before"]})
        archive.check({FILE: self.WRONG["after"]}, located(self.WRONG["diagnostics"]), [edit_call(self.WRONG)], **row)
        return archive

    def assert_unknown(self, archive, reason, form="type:name"):
        outcomes, records = archive.classify()
        self.assertEqual(NA, outcomes[form], records)
        self.assertTrue(any(reason in r["reason"] for r in records), records)

    def test_replay_must_reproduce_the_observed_source(self):
        archive = self.archive({FILE: self.WRONG["before"]})
        write = ("Write", {"file_path": f"/work/ws/src/{FILE}", "content": self.WRONG["after"] + "\n"})
        archive.check({FILE: self.WRONG["after"]}, located(self.WRONG["diagnostics"]), [write])
        self.assert_unknown(archive, "do not reproduce the observed source")

    def test_unanswered_edit_is_unknown(self):
        archive = self.archive({FILE: self.WRONG["before"]})
        tool, args = edit_call(self.WRONG)
        archive.check({FILE: self.WRONG["after"]}, located(self.WRONG["diagnostics"]),
                      [(tool, args, {"answered": False})])
        self.assert_unknown(archive, "edit has no tool result")

    def test_rejected_edit_is_not_replayed(self):
        archive = self.archive({FILE: self.WRONG["before"]})
        rejected = ("Write", {"file_path": f"/work/ws/src/{FILE}", "content": "garbage"},
                    {"is_error": True, "result": "denied"})
        archive.check({FILE: self.WRONG["after"]}, located(self.WRONG["diagnostics"]),
                      [rejected, edit_call(self.WRONG)])
        self.assertIs(True, archive.classify()[0]["type:name"])

    def test_missing_or_tampered_archive_is_unknown(self):
        def drop_manifest(archive, tree):
            (archive.dir / "source-snapshots" / f"{tree}.json").unlink()

        def tamper_blob(archive, tree):
            manifest = json.loads((archive.dir / "source-snapshots" / f"{tree}.json").read_text())
            (archive.dir / "sources" / manifest["files"][FILE]).write_bytes(b"module X\n")

        def drop_baseline(archive, tree):
            (archive.dir / "source-snapshots" / "baseline.json").unlink()

        def swap_envelope(archive, tree):
            path = archive.dir / "envelopes" / f"{tree}.json"
            path.write_bytes(path.read_bytes() + b"\n")

        def project_differently(archive, tree):
            archive.journal[0]["diagnostics"][0] = archive.journal[0]["diagnostics"][0] | {"hasFix": True}

        for mutate in (drop_manifest, tamper_blob, drop_baseline, swap_envelope, project_differently):
            with self.subTest(mutate.__name__):
                archive = self.wrong_archive()
                mutate(archive, archive.journal[0]["src_tree_hash"])
                self.assert_unknown(archive, "source snapshot or compiler envelope unavailable")

    def test_var_repair_needs_the_recorded_compiler(self):
        control = CONTROLS["csharp-typed-local-then-mutated"]
        failed = FakeCompiler(compile=lambda files: "the repair compile failed: OSError")
        cases = {
            "no compiler": ({}, None, "no pinned compiler supplied"),
            "manifest without its compiler": ({"compilerSha256": None, "compilerOptions": None}, RECORDED,
                                              "the snapshot does not record its compiler"),
            "different compiler": ({}, FakeCompiler(sha256="0" * 64),
                                   "the supplied compiler is not the one that produced the snapshot"),
            "unsupported options": ({"compilerOptions": ["--enforce-effects"]}, RECORDED,
                                    "the snapshot's compile options are not supported"),
            "failed compile": ({}, failed, "the repair compile failed: OSError"),
        }
        for name, (manifest, compiler, reason) in cases.items():
            with self.subTest(name):
                outcomes, records = self.control_archive(control, manifest=manifest).classify(compiler=compiler)
                self.assertEqual(control["expected"] | {"var": NA}, outcomes, records)
                self.assertIn("native var repair not verified: " + reason, [r["reason"] for r in records])
        verified = FakeCompiler()
        outcomes, records = self.control_archive(control).classify(compiler=verified)
        self.assertIs(True, outcomes["var"], records)
        self.assertEqual([REPAIR_OPTIONS], verified.options)

    def test_untrusted_rows_are_unknown(self):
        for row in ({"envelope_valid": False}, {"diagnostics_truncated": True}, {"build_diagnostics_truncated": True},
                    {"schema": "loop-telemetry/2"}):
            with self.subTest(row):
                self.assert_unknown(self.wrong_archive(**row), "untrusted loop telemetry row")

    def test_build_only_form_code_has_no_span(self):
        code = {"code": "Calor0100", "severity": "error", "hasFix": False, "isSafeToApply": False}
        archive = self.archive({FILE: self.WRONG["before"]})
        archive.check({FILE: self.WRONG["after"]}, [], [edit_call(self.WRONG)], build_diagnostics=[code])
        self.assert_unknown(archive, "only in build diagnostics")

    def test_unavailable_transcript_or_alignment_is_unknown(self):
        archive = self.wrong_archive()
        for name, events, journal in (("no transcript", None, archive.journal), ("no journal", archive.events, None),
                                      ("extra check", archive.events + archive.events[-2:], archive.journal),
                                      ("malformed", archive.events, [{"edited": True}])):
            with self.subTest(name):
                outcomes, records = habit.classify_run(events, journal, archive.dir, FORMS, "calor")
                self.assertEqual(dict.fromkeys(FORMS, NA), outcomes)
                self.assertTrue(records)

    def test_csharp_runs_have_no_calor_forms(self):
        self.assertEqual((dict.fromkeys(FORMS, NA), []), self.wrong_archive().classify(language="csharp"))

    def test_run_counts_once_and_true_outranks_unknown(self):
        archive = self.archive({FILE: self.WRONG["before"]})
        archive.check({FILE: self.WRONG["after"]}, located(self.WRONG["diagnostics"]), [edit_call(self.WRONG)])
        unknown = archive.check({FILE: self.LATER["after"]}, located(self.LATER["diagnostics"]),
                                [("Write", {"file_path": f"/work/ws/src/{FILE}", "content": self.LATER["after"]})])
        (archive.dir / "source-snapshots" / f"{unknown}.json").unlink()
        outcomes, records = archive.classify()
        self.assertIs(True, outcomes["type:name"])
        self.assertEqual([True, NA], [r["outcome"] for r in records if r["form"] == "type:name"])

    def test_unknown_outranks_false(self):
        clean = CONTROLS["native-each"]
        archive = self.wrong_archive()
        path = archive.dir / "envelopes" / f"{archive.journal[0]['src_tree_hash']}.json"
        path.write_bytes(path.read_bytes() + b"\n")
        archive.check({FILE: clean["after"]}, located(clean["diagnostics"]),
                      [("Write", {"file_path": f"/work/ws/src/{FILE}", "content": clean["after"]})])
        outcomes, records = archive.classify()
        self.assertEqual(NA, outcomes["type:name"])
        self.assertEqual([NA, False], [r["outcome"] for r in records if r["form"] == "type:name"])

    def test_out_of_band_source_change_is_unknown(self):
        archive = self.archive({FILE: self.WRONG["before"]})
        changed = self.WRONG["after"].replace("return x", "return y")
        archive.check({FILE: changed}, located(self.WRONG["diagnostics"]),
                      [edit_call(self.WRONG), ("Bash", {"command": f"sed -i '' 's/return x/return y/' src/{FILE}"})])
        self.assert_unknown(archive, "do not reproduce the observed source")

    def test_missing_archive_never_settles_false(self):
        """Reviewer probe: a failing edited check whose only error is Calor0100, with no archive."""
        archive = self.wrong_archive()
        row = archive.journal[0]
        row["diagnostics"] = [d for d in row["diagnostics"] if d["code"] == "Calor0100"][:1]
        self.assertTrue(row["diagnostics"])
        outcomes, records = habit.classify_run(archive.events, archive.journal, archive.dir / "missing", FORMS,
                                               "calor")
        self.assertEqual(dict.fromkeys(FORMS, NA), outcomes, records)
        self.assertTrue(all("source snapshot or compiler envelope unavailable" in r["reason"] for r in records))

    def test_passing_or_unedited_checks_are_not_events(self):
        for row in ({"heldout_fail": 0}, {"edited": False}):
            with self.subTest(row):
                outcomes, records = self.wrong_archive(**row).classify()
                self.assertEqual(expected(), outcomes)
                self.assertEqual([], records)


class RegistrationTests(unittest.TestCase):
    def setUp(self):
        self.contract = {"status": "blocked", "candidatePatternsAreSufficient": False,
                         "requirements": list(habit.CONTRACT_REQUIREMENTS)}
        self.rubric = {form: {"codes": list(habit.FORM_CODES[form])} for form in FORMS}

    def test_only_the_exact_contract_and_codes_are_supported(self):
        self.assertTrue(habit.contract_supported(self.contract, self.rubric))
        for change in ({"requirements": self.contract["requirements"][:-1]}, {"candidatePatternsAreSufficient": True}):
            with self.subTest(change):
                self.assertFalse(habit.contract_supported(self.contract | change, self.rubric))
        for rubric in ({**self.rubric, "header =>": {"codes": ["Calor0410"]}}, {"lambda": {"codes": ["Calor0100"]}}, {}):
            with self.subTest(rubric):
                self.assertFalse(habit.contract_supported(self.contract, rubric))

    def test_gate_requires_every_review_flag(self):
        activation = {"habitRubricCommittedAndReviewed": True, "habitAttributionContractVerified": True}
        controls = {"independentlyReviewed": True}
        self.assertEqual({"active": True, "reason": None},
                         habit.gate(self.contract | {"status": "verified"}, activation, controls))
        blocked = habit.gate(self.contract, {}, {})
        self.assertFalse(blocked["active"])
        for flag in ("status is blocked", "habitRubricCommittedAndReviewed", "habitAttributionContractVerified",
                     "independentlyReviewed"):
            self.assertIn(flag, blocked["reason"])

    def test_structural_reference_coverage_matches_the_draft(self):
        mirror = REPO / "tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs"
        for pair, forms in DRAFT_COVERAGE.items():
            with self.subTest(pair):
                files = {p.name: p.read_text(encoding="utf-8")
                         for p in sorted((mirror / pair / "reference/calor").rglob("*.calr"))}
                self.assertTrue(files)
                self.assertEqual(forms, habit.reference_forms(files, FORMS))

    def test_committed_registration_activates_item_9_under_its_governing_entry(self):
        path = BENCH / "registrations/eval-0.30.json"
        registration = json.loads(path.read_text(encoding="utf-8"))
        spec = importlib.util.spec_from_file_location("eval_report_under_test", BENCH / "eval-report.py")
        report = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(report)
        items = report.policies(path, {"mode": "live"})
        self.assertEqual({"active": True, "reason": None}, items["9"]["_attribution"])

        governing = registration["governingEntry"]
        annex = (REPO / governing["document"]).read_text(encoding="utf-8")
        heading = f"\n**{governing['entry']} — "
        self.assertEqual(1, annex.count(heading), heading)
        entry = annex.split(heading, 1)[1].split("\n**A-1.", 1)[0]
        cited = re.search(r"SHA-256 \*\*`([0-9a-f]{64})`\*\*", entry)
        self.assertIsNotNone(cited, "the governing entry must cite the registration's SHA-256")
        self.assertEqual(hashlib.sha256(path.read_bytes()).hexdigest(), cited.group(1))


class ReportTests(unittest.TestCase):
    REPORT = Path(__file__).parent / "fixtures/eval-report"

    def registration(self, active):
        registration = json.loads((self.REPORT / "thresholds.fixture.json").read_text())
        registration.update(schema="calor-eval-registration/1", governingEntry={"entry": "test"},
                            decision={"inForce": True, "maintainerSignature": "fixture", "selectedOption": "B"},
                            activationRequirements={"habitRubricCommittedAndReviewed": active,
                                                    "habitAttributionContractVerified": active})
        item = registration["items"]["9"]
        for rule in item["rubric"].values():
            rule["codes"] = ["Calor0100"]
        item["attributionContract"] = {"status": "verified" if active else "blocked",
                                       "candidatePatternsAreSufficient": False,
                                       "requirements": list(habit.CONTRACT_REQUIREMENTS)}
        item["controls"] = {"independentlyReviewed": active}
        return registration

    def report(self, registration):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "registration.json"
            path.write_text(json.dumps(registration))
            run = subprocess.run([sys.executable, str(BENCH / "eval-report.py"), str(self.REPORT / "epoch"),
                                  "--thresholds", str(path)], capture_output=True, text=True, timeout=60)
        self.assertEqual(0, run.returncode, run.stderr)
        return json.loads(run.stdout)["arms"]["B"]

    def test_missing_habit_compiler_fails_closed(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "registration.json"
            path.write_text(json.dumps(self.registration(active=True)))
            run = subprocess.run([sys.executable, str(BENCH / "eval-report.py"), str(self.REPORT / "epoch"),
                                  "--thresholds", str(path), "--habit-compiler", str(Path(temp) / "missing.dll")],
                                 capture_output=True, text=True, timeout=60)
        self.assertEqual(1, run.returncode)
        self.assertEqual("", run.stdout)
        self.assertIn("invalid evaluation archive", run.stderr)

    def test_blocked_contract_reports_denominators_without_events(self):
        arm = self.report(self.registration(active=False))
        for form, reading in arm["habitOutcomes"].items():
            with self.subTest(form):
                self.assertEqual(NA, reading["outcome"])
                self.assertIn("status is blocked", reading["reason"])
                self.assertEqual((2, 2), (reading["eligibleRuns"], reading["eligiblePairs"]))
                self.assertNotIn("eventRuns", reading)
        # Alpha's failing row has errors but no Calor0100, and its tree hash has no snapshot. An earlier
        # compiler phase may have masked the form codes, so without source neither form is ruled out.
        alpha = arm["pairs"]["Alpha"]["runs"][0]
        self.assertEqual({"var": NA, "each": NA}, alpha["habitEvents"])

    def test_active_contract_retains_true_false_and_unclassified_runs(self):
        arm = self.report(self.registration(active=True))
        for form, reading in arm["habitOutcomes"].items():
            with self.subTest(form):
                self.assertEqual(2, reading["eligibleRuns"])
                self.assertEqual(2, reading["trueRuns"] + reading["falseRuns"] + reading["unclassifiedRuns"])
                self.assertEqual(0, reading["trueRuns"])
                if reading["unclassifiedRuns"]:
                    self.assertEqual((NA, NA), (reading["outcome"], reading["eventRuns"]))


if __name__ == "__main__":
    unittest.main()
