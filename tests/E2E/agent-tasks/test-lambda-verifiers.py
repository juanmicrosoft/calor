#!/usr/bin/env python3
"""Original lam-001..004 disposable selected-native admission controls."""

import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(HERE.parents[2]))).resolve()
TASKS = {
    "lam001": ("01_inline_arrow_lambda", "ApplyDouble"),
    "lam002": ("02_block_lambda", "ApplyComplex"),
    "lam003": ("03_delegate_definition", "MathOperation"),
    "lam004": ("04_event_subscription", "EventPublisher"),
}
EXECUTED = {"accepted": 0, "rejected": 0}


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


SHARED = load("lambda_failure_controls", HERE / "test-carrier-pattern-verifiers.py")
PROCESS = SHARED.PROCESS
REJECTIONS = {
    "missing": ("Input missing:",),
    "invalid-source": ("Calor compilation failed:",),
    "wrong-name": ("Expected exactly one native",),
    "raw-interop": ("Raw interop cannot establish native lambda/delegate/event admission.",),
    "private-function": ("Wrong native public lambda function signature",),
    "wrong-function-type": ("Wrong native public lambda function signature",),
    "wrong-function-parameter": ("Wrong native public lambda function signature",),
    "wrong-output": ("Wrong native lambda output",),
    "no-lambda": ("Required native bound/called supplying lambda missing",),
    "unused-lambda": ("Required native bound/called supplying lambda missing",),
    "wrong-argument": ("Required native bound/called supplying lambda missing",),
    "capture-not-argument": ("Required native bound/called supplying lambda missing",),
    "wrong-lambda-type": ("Calor compilation failed:", "Ambiguous native/bound/emitted lambda symbol"),
    "single-block-statement": ("Required native bound/called supplying lambda missing",),
    "expression-not-block": ("Required native bound/called supplying lambda missing",),
    "false-precondition": ("Violation of inline refinement for parameter 'x'",),
    "false-postcondition": ("Postcondition failed",),
    "delegate-class-decoy": ("Expected exactly one native MathOperation delegate.",),
    "wrong-delegate-type": ("Wrong native MathOperation delegate signature.",),
    "wrong-delegate-parameter": ("Wrong native MathOperation delegate signature.",),
    "wrong-delegate-arity": ("Wrong native MathOperation delegate signature.",),
    "private-class": ("Expected exactly one native public EventPublisher class.",),
    "private-event": ("Wrong native public EventPublisher event/Subscribe signature.",),
    "private-subscribe": ("Wrong native public EventPublisher event/Subscribe signature.",),
    "wrong-event-type": ("Wrong native/mapped CLR EventHandler event/Subscribe signature:",),
    "wrong-handler-type": ("Wrong native/mapped CLR EventHandler event/Subscribe signature:",),
    "ignored-handler": ("Wrong actual event subscriber state/order/duplicates/replacement",),
    "duplicate-subscription": ("Wrong actual event subscriber state/order/duplicates/replacement",),
    "replacement-not-add": ("Wrong actual event subscriber state/order/duplicates/replacement",),
    "immediate-callback": ("Event Subscribe immediately invoked a handler.",),
}


def source(profile):
    fixture = "basic-calor-project" if profile in ("lam001", "lam002") else "oop-project"
    filename = "Calculator.calr" if profile in ("lam001", "lam002") else "Domain.calr"
    base = (HERE / "fixtures" / fixture / filename).read_text(encoding="utf-8").rstrip() + "\n"
    if profile in ("lam001", "lam002"):
        text = f"  func {TASKS[profile][1]} (int:x) → int\n    !\n"
        text += "    let Func<int,int>:double = (int:n) =>"
        if profile == "lam001":
            text += " n * 2\n"
        else:
            text += "\n      if n > 0\n        return n * 2\n      return 0\n"
        return base + text + "    return double(x)\n"
    if profile == "lam003":
        return base + "  delegate MathOperation (int:a, int:b) → int\n    ! unknown\n"
    return (base + "  class EventPublisher\n    event EventHandler:OnDataReceived\n"
            "    func Subscribe (EventHandler:handler ! unknown) → void\n"
            "      ! mut\n"
            "      set OnDataReceived OnDataReceived + handler\n")


def event_construction_source(kind, marker):
    text = source("lam004")
    probe = ("  func ConstructionProbe () → int\n    ! fs:w\n"
             f"    System.IO.File.AppendAllText({json.dumps(str(marker))}, \"constructed\\n\")\n"
             "    return 1\n")
    if kind == "property":
        text = text.replace("    event", "    property int:Probe = ConstructionProbe()\n      get\n      set\n    event")
    elif kind == "base":
        text = text.replace("  class EventPublisher\n", "  class EventPublisher\n    extends ConstructionBase\n")
        text += "  class ConstructionBase\n    ctor ()\n      ! fs:w\n      let int:probe = ConstructionProbe()\n"
    else:
        raise ValueError(kind)
    return text + probe


def event_custom_accessors_source():
    return source("lam004").replace(
        "    event EventHandler:OnDataReceived\n",
        "    field EventHandler?:handlers private\n    event EventHandler:OnDataReceived\n"
        "      add\n        set handlers handlers + value\n      remove\n        set handlers handlers - value\n"
    ).replace("set OnDataReceived OnDataReceived + handler", "set handlers handlers + handler")


def controls(profile):
    text = source(profile)
    name = TASKS[profile][1]
    yield "original-fixture", text, True
    aliases = (text.replace("→ void", "→ System.Int32") + "      return 0\n"
               if profile == "lam004" else re.sub(r"\bint\b", "System.Int32", text))
    yield "scalar-aliases", aliases, True
    if profile in ("lam001", "lam002"):
        doubled = "x * 2" if profile == "lam001" else "x > 0 ? x * 2 : 0"
        block = "      if n > 0\n        return n * 2\n      return 0"
        yield "qualified-func", text.replace("Func<int,int>", "System.Func<int,int>"), True
        yield "bound-answer", text.replace("    return double(x)", "    let int:answer = double(x)") + "    return answer\n", True
        yield "captured-factor", text.replace("    let Func", "    let int:factor = 2\n    let Func").replace("n * 2", "n * factor"), True
        yield "static-lambda", text.replace("(int:n) =>", "static (int:n) =>"), True
        yield "optional-contracts", text.replace("(int:x) → int\n    !\n", "(int:x | (true)) → int\n    !\n    => true\n"), True
        yield "exact-postcondition", text.replace("(int:x) → int\n    !\n", f"(int:x) → int\n    !\n    => result == ({doubled})\n"), True
        yield "implicit-lambda-parameter", text.replace("(int:n) =>", "(n) =>"), True
        if profile == "lam002":
            yield "conditional-block-binding", text.replace(
                block, "      let int:answer = n > 0 ? n * 2 : 0\n      return answer"), True
        yield "private-function", text.replace(f"func {name} (int:x) → int\n    !\n", f"func {name} private (int:x) → int\n"), False
        yield "wrong-function-type", text.replace("(int:x)", "(long:x)").replace("double(x)", "double((int)x)"), False
        yield "wrong-function-parameter", text.replace("(int:x)", "(int:y)").replace("double(x)", "double(y)"), False
        yield "wrong-output", text.replace("n * 2", "n * 1"), False
        prefix = text[:text.index(f"  func {name}")]
        yield "no-lambda", prefix + f"  func {name} (int:x) → int\n    !\n    return {doubled}\n", False
        yield "unused-lambda", text.replace("return double(x)", f"return {doubled}"), False
        yield "wrong-argument", text.replace("double(x)", "double(0)").replace("    return double", "    let int:ignored = double") + f"    return {doubled}\n", False
        yield "capture-not-argument", text.replace("n * 2", "x * 2").replace("n > 0", "x > 0"), False
        yield "wrong-lambda-type", text.replace("Func<int,int>", "Func<long,int>").replace("(int:n)", "(long:n)").replace(
            " n * 2", " (int)(n * 2)"), False
        yield "false-precondition", text.replace("(int:x) → int\n    !\n", "(int:x | (false)) → int\n    !\n"), False
        yield "false-postcondition", text.replace("(int:x) → int\n    !\n", "(int:x) → int\n    !\n    => false\n"), False
        if profile == "lam002":
            yield "single-block-statement", text.replace(block, "      return n > 0 ? n * 2 : 0"), False
            yield "expression-not-block", text.replace("(int:n) =>\n" + block, "(int:n) => n > 0 ? n * 2 : 0"), False
    elif profile == "lam003":
        yield "wrong-delegate-type", text.replace("(int:a", "(long:a"), False
        yield "wrong-delegate-parameter", text.replace("(int:a", "(int:x"), False
        yield "wrong-delegate-arity", text.replace("(int:a, int:b)", "(int:a)"), False
        yield "delegate-class-decoy", text[:text.index("  delegate")] + "  class MathOperation\n", False
    else:
        subscription = "      set OnDataReceived OnDataReceived + handler\n"
        yield "qualified-eventhandler", text.replace("EventHandler", "System.EventHandler"), True
        yield "nullable-eventhandler", text.replace("EventHandler:", "EventHandler?:"), True
        yield "different-parameter-name", text.replace("handler", "listener"), True
        yield "extra-return-value", text.replace("→ void", "→ int") + "      return 0\n", True
        yield "private-class", text.replace("class EventPublisher", "class EventPublisher internal"), False
        yield "private-event", text.replace("OnDataReceived\n", "OnDataReceived private\n", 1), False
        yield "private-subscribe", text.replace("func Subscribe (", "func Subscribe private (").replace("      ! mut\n", ""), False
        yield "wrong-event-type", text.replace("EventHandler", "EventHandler<EventArgs>"), False
        yield "wrong-handler-type", text.replace("(EventHandler:handler", "(EventHandler<EventArgs>:handler").replace(subscription, ""), False
        yield "ignored-handler", text.replace(subscription, ""), False
        yield "duplicate-subscription", text + subscription, False
        yield "replacement-not-add", text.replace(subscription, "      set OnDataReceived handler\n"), False
        yield "immediate-callback", text.replace("      ! mut\n", "      ! unknown\n") + "      handler.Invoke(this, EventArgs.Empty)\n", False
    yield "missing", None, False
    yield "invalid-source", "invalid", False
    yield "wrong-name", text.replace(name, "WrongTarget"), False
    yield "raw-interop", text + SHARED.converted_decoy(), False


def expected_lines(profile, text, root, configuration):
    identity = f"Selected compiler: {Path(root).resolve() / 'src/Calor.Compiler/bin' / configuration / 'net10.0/calor.dll'}"
    if profile in ("lam001", "lam002"):
        count = 13 if profile == "lam001" else 14
        captures = count * 3 if "factor" in text else 0
        verdict = (f"Verification passed: {TASKS[profile][1]}; {count} independent representable signed/boundary cases; "
                   f"{count * (count + 1)} successful complete-case argument/output interventions; "
                   f"{captures} capture interventions; native/CLR mapping.")
    elif profile == "lam003":
        verdict = "Verification passed: MathOperation; 432 independent CLR delegate binding/invocation cases; native/CLR mapping."
    else:
        verdict = ("Verification passed: EventPublisher; 16 actual event state/invocation cases; "
                   "32 successful complete-case handler/neutralization interventions; native/CLR mapping.")
    return [identity, verdict]


def execute(profile, text, expected, root=ROOT, deadline=None, environment=None, category=None, *, rejections=REJECTIONS):
    with tempfile.TemporaryDirectory(prefix="calor-lambda-control-") as temporary:
        workspace = Path(temporary)
        fixture = "basic-calor-project" if profile in ("lam001", "lam002") else "oop-project"
        shutil.copytree(HERE / "fixtures" / fixture, workspace, dirs_exist_ok=True)
        filename = "Calculator.calr" if profile in ("lam001", "lam002") else "Domain.calr"
        if text is None:
            (workspace / filename).unlink()
        else:
            (workspace / filename).write_text(text, encoding="utf-8")
        env = dict(os.environ, CALOR_COMPILER_ROOT=str(root))
        env.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
        env.update(environment or {})
        deadline = min(time.monotonic() + 120, deadline or float("inf"))
        env["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(120, deadline - time.monotonic()))
        try:
            output = PROCESS.run(
                ["bash", str(HERE / "tasks/lambdas-delegates" / TASKS[profile][0] / "verify.sh"), str(workspace)],
                HERE, deadline, env)
        except RuntimeError as error:
            if expected:
                raise
            output = SHARED.control_failure(error)
            if re.search(r"\bfatal\b|\babnormal\b|\bsolver\b|process (?:error|failure|died)|success-shaped", output, re.IGNORECASE):
                raise
            if category not in rejections or not any(marker in output for marker in rejections[category]):
                raise RuntimeError(f"Unknown/unmodeled {profile}/{category} rejection:\n{output}") from error
            EXECUTED["rejected"] += 1
            return output
        if not expected:
            raise AssertionError(f"{profile}/{category}: unexpected acceptance:\n{output}")
        SHARED.assert_selected_compiler(output, env)
        if output.splitlines() != expected_lines(profile, text, root, env.get("CALOR_COMPILER_CONFIGURATION", "Debug")):
            raise AssertionError(f"{profile}/{category}: incomplete/contaminated native identity/case evidence:\n{output}")
        EXECUTED["accepted"] += 1
        return output


def representatives(make_source, generate, combined):
    rows = [(p, "original-fixture", make_source(p), True) for p in TASKS]
    captured, implicit, event = combined
    rows += [("lam001", "combined-capture-alias-result-contracts", captured, True),
             ("lam002", "combined-static-implicit", implicit, True),
             ("lam002", "conditional-block-binding", next(t for k, t, ok in generate("lam002")
                                                          if k == "conditional-block-binding" and ok), True),
             ("lam004", "combined-nullable-qualified-renamed-return", event, True)]
    positives = {"original-fixture", "scalar-aliases", "qualified-func", "bound-answer", "captured-factor",
                 "optional-contracts", "exact-postcondition", "static-lambda", "implicit-lambda-parameter",
                 "conditional-block-binding", "qualified-eventhandler", "nullable-eventhandler",
                 "different-parameter-name", "extra-return-value"}
    seen, seen_positive = set(), set()
    for profile in TASKS:
        for key, text, ok in generate(profile):
            if ok:
                seen_positive.add(key)
            elif key not in seen:
                rows.append((profile, key, text, False))
                seen.add(key)
    if seen_positive != positives or seen != set(REJECTIONS) or len(rows) != 38:
        raise AssertionError("Incomplete lambda/delegate/event replay categories.")
    return rows


def run_compatibility(old, current, deadline, archived, archived_final, archived_rejections):
    captured = source("lam001").replace("(int:x)", "(System.Int32:x | (true))").replace("→ int", "→ System.Int32")
    captured = captured.replace("    let Func<int,int>", "    => true\n    => result == x * 2\n"
                                "    let System.Int32:factor = 2\n    let System.Func<System.Int32,System.Int32>")
    captured = captured.replace("(int:n)", "(System.Int32:n)").replace("n * 2", "n * factor")
    captured = captured.replace("    return double(x)", "    let System.Int32:answer = double(x)\n    return answer")
    implicit = source("lam002").replace("(int:n) =>", "static (n) =>")
    event = source("lam004").replace("EventHandler:", "System.EventHandler?:").replace("handler", "listener")
    event = event.replace("→ void", "→ System.Int32") + "      return 0\n"
    native = representatives(source, controls, (captured, implicit, event))
    if [(p, k, ok) for p, k, _, ok in archived] != [(p, k, ok) for p, k, _, ok in native]:
        raise AssertionError("Lambda replay selector, order or verdict changed.")
    before = dict(EXECUTED)
    for label, root, entries, reasons in (("v0.29", old, archived, archived_rejections),
                                           ("current", current, native, REJECTIONS)):
        for profile, key, text, ok in entries:
            execute(profile, text, ok, root, deadline, category=key, rejections=reasons)
            print(f"{label} {profile} {key}: {'passed' if ok else 'rejected'}", flush=True)
    execute("lam003", archived_final, False, current, deadline, category="retired",
            rejections={"retired": ("Calor0006 Legacy section marker",)})
    if EXECUTED != {"accepted": before["accepted"] + 16, "rejected": before["rejected"] + 61}:
        raise AssertionError("Incomplete actual old/current lambda matrix.")
    print("Compatibility passed: 77 actual old/current lambda/delegate/event entrypoints (16 accepted, 61 rejected).")


class LambdaVerifierTests(unittest.TestCase):
    def test_selected_qualified_scalar_arithmetic(self):
        text = source("lam001")
        start = text.index("  func ApplyDouble")
        text = text[:start] + re.sub(r"\bint\b", "System.Int32", text[start:])
        with tempfile.TemporaryDirectory(prefix="calor-qualified-lambda-") as directory:
            work = Path(directory)
            (work / "Calculator.calr").write_text(text, encoding="utf-8")
            env = dict(os.environ, CALOR_COMPILER_ROOT=str(ROOT))
            env.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            output = PROCESS.run(["bash", str(HERE / "tasks/lambdas-delegates" / TASKS["lam001"][0] / "verify.sh"),
                                  str(work)], HERE, time.monotonic() + 120, env)
            SHARED.assert_selected_compiler(output, env)
            self.assertEqual(output.splitlines(), expected_lines("lam001", text, ROOT,
                             env.get("CALOR_COMPILER_CONFIGURATION", "Debug")))

    def test_event_construction_scope(self):
        before = dict(EXECUTED)
        accounted = {"accepted": 0, "refused": 0}
        with tempfile.TemporaryDirectory(prefix="calor-event-construction-scope-") as temporary:
            workspace = Path(temporary)
            marker = workspace / "owned-construction.txt"
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            command = ["bash", str(HERE / "tasks/lambdas-delegates/04_event_subscription/verify.sh"), str(workspace)]
            positives = [
                source("lam004"),
                event_custom_accessors_source(),
                source("lam004").replace("    event", "    property int:Probe\n      get\n      set\n    event"),
                source("lam004").replace("  class EventPublisher\n", "  class EventPublisher\n    extends System.Object\n"),
            ]
            for text in positives:
                (workspace / "Domain.calr").write_text(text, encoding="utf-8")
                output = PROCESS.run(command, HERE, time.monotonic() + 120, environment)
                SHARED.assert_selected_compiler(output, environment)
                self.assertEqual(output.splitlines(), expected_lines(
                    "lam004", text, ROOT, environment.get("CALOR_COMPILER_CONFIGURATION", "Debug")))
                accounted["accepted"] += 1
            for kind, diagnostic in (
                ("property", "Bounded unsupported event construction scope: property initializer."),
                ("base", "Bounded unsupported event construction scope: non-object base constructor."),
            ):
                (workspace / "Domain.calr").write_text(event_construction_source(kind, marker), encoding="utf-8")
                with self.assertRaises(RuntimeError) as refusal:
                    PROCESS.run(command, HERE, time.monotonic() + 120, environment)
                output = SHARED.control_failure(refusal.exception)
                self.assertIn("Verification failed: System.InvalidOperationException: " + diagnostic, output)
                self.assertFalse(marker.exists(), "Unsupported construction executed owned IO before refusal.")
                accounted["refused"] += 1
        self.assertEqual(accounted, {"accepted": 4, "refused": 2})
        self.assertEqual(EXECUTED, before)
        print("Event construction scope: 4 actual positives, 2 prerequisite refusals with no owned IO; separate counters.")

    def test_custom_event_uses_accessor_storage_and_supplied_handler(self):
        source_text = event_custom_accessors_source()
        statement = "set handlers handlers + handler\n"
        self.assertEqual(source_text.count(statement), 1)
        alternate_field = source_text.replace("    event EventHandler:OnDataReceived",
                                              "    field EventHandler?:other private\n    event EventHandler:OnDataReceived")
        for label, candidate in (
            ("wrong-storage", alternate_field.replace(statement, "set other other + handler\n")),
            ("wrong-handler", source_text.replace(statement, "set handlers handlers + handlers\n")),
        ):
            with self.subTest(label=label):
                execute("lam004", candidate, False, category=label,
                        rejections={label: REJECTIONS["ignored-handler"]})

    def test_preserved_profiles(self):
        preserved = load("lambda_preserved_effects", HERE / "test-effects-verifiers.py")
        preserved.EffectsVerifierTests().test_preserved_profiles()
        arithmetic = load("lambda_preserved_arithmetic", HERE / "test-type-arithmetic-verifiers.py")
        arithmetic.TypeArithmeticVerifierTests().verify("ComputeWithTemp", arithmetic.source("ComputeWithTemp"))
        SHARED.execute("pm004", SHARED.source("pm004"), True)
        print("Preserved 34 existing profiles, 1 native prerequisite, and 2 arithmetic/carrier entrypoints; separate counters.")

    def test_current_controls(self):
        before = dict(EXECUTED)
        entries = [(profile, category, text, expected) for profile in TASKS
                   for category, text, expected in controls(profile)]
        for profile, category, text, expected in entries:
            with self.subTest(profile=profile, category=category):
                execute(profile, text, expected, category=category)
        self.assertEqual(EXECUTED, {"accepted": before["accepted"] + sum(entry[3] for entry in entries),
                                    "rejected": before["rejected"] + sum(not entry[3] for entry in entries)})
        print(f"Current actual lambda controls: {EXECUTED}.")

    def test_synthetic_failure_and_identity_accounting(self):
        before = dict(EXECUTED)
        for message in ("UNKNOWN", "solver unknown", "OSError: OS error", "EOFError: inherited pipe",
                        "Verifier cleanup timeout", "Verifier timeout after 120s: dotnet", "launch failure",
                        "Build FAILED", "System.DllNotFoundException: native", "success-shaped failure"):
            with self.subTest(message=message):
                with patch.object(PROCESS, "run", side_effect=RuntimeError(
                    "Verifier command exited 1:\nVerification failed: " + message)):
                    with self.assertRaises(RuntimeError):
                        execute("lam001", source("lam001"), False, category="wrong-output")
        for nested in ("Verifier command exited 2:", "Verifier command exited -9:", "Verifier command exited 0:",
                       "Verification command exited 1:", "Verifier command exited 1: suffix"):
            with patch.object(PROCESS, "run", side_effect=RuntimeError(
                "Verifier command exited 1:\nVerification failed: " + nested + "\nWrong native lambda output")):
                with self.assertRaises(RuntimeError):
                    execute("lam001", source("lam001"), False, category="wrong-output")
        good = expected_lines("lam001", source("lam001"), ROOT, os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug"))
        for identity in (" " + good[0], good[0].lower(), good[0] + " suffix",
                         good[0].replace("net10.0", "net9.0"), good[0].replace("calor.dll", "alternate.dll"),
                         good[0] + "\n" + good[0], good[0] + "\nUNKNOWN"):
            with patch.object(PROCESS, "run", return_value=identity + "\n" + good[1] + "\n"):
                with self.assertRaises(AssertionError):
                    execute("lam001", source("lam001"), True)
        self.assertEqual(EXECUTED, before)

    def test_actual_prerequisites_and_timeout(self):
        with tempfile.TemporaryDirectory(prefix="calor-lambda-prerequisite-") as temporary:
            arm = Path(temporary).resolve()
            (arm / "Calculator.calr").write_text(source("lam001"), encoding="utf-8")
            command = ["bash", str(HERE / "tasks/lambdas-delegates/01_inline_arrow_lambda/verify.sh"), str(arm)]

            def reject(changes, refusal=None, timeout=False):
                environment = dict(os.environ, CALOR_COMPILER_ROOT=str(ROOT))
                environment.update(changes)
                SHARED.reject_prerequisite(command, environment, refusal, explicit_timeout=timeout)

            reject({"CALOR_COMPILER_ROOT": ""},
                   "Verification failed: CALOR_COMPILER_ROOT must name a compiler checkout, not an empty path.")
            reject({"CALOR_COMPILER_CONFIGURATION": "../Release"},
                   "Verification failed: CALOR_COMPILER_CONFIGURATION must be a nonempty directory name within the selected compiler root.")
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            reject({"CALOR_COMPILER_ROOT": str(arm)},
                   f"Verification failed: Selected compiler dependency missing: {arm / relative / 'calor.dll'}; build the selected root first.")
            shutil.copytree(ROOT / relative, arm / relative)
            (arm / ".github").mkdir()
            shutil.copyfile(ROOT / ".github/z3-binaries-4.15.7.sha256", arm / ".github/z3-binaries-4.15.7.sha256")
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            for filename in (native, "Microsoft.Z3.dll"):
                image = arm / relative / filename
                original = image.read_bytes()
                image.write_bytes(b"corrupt native prerequisite")
                reject({"CALOR_COMPILER_ROOT": str(arm)},
                       f"Verification failed: Selected native manifest mismatch: {image}")
                image.write_bytes(original)
            reject({"CALOR_LOGIC_TIMEOUT_SECONDS": "0.25"}, timeout=True)
        print("Executed 5 actual selected/native prerequisite refusals and 1 explicit timeout, separate from finite controls.")


if __name__ == "__main__":
    unittest.main(verbosity=2)
