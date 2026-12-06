#!/usr/bin/env python3
"""Bounded original type-001..004 controls; no agent or fixture rewriting."""

import importlib.util
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from threading import Lock
from unittest.mock import Mock, patch

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {
    "TryDouble": "01_option_some_return", "GetNothing": "02_option_none_return",
    "SafeDivide": "03_result_ok_return", "AlwaysFail": "04_result_err_return",
}
COUNTS = {"TryDouble": 137, "GetNothing": 8, "SafeDivide": 399, "AlwaysFail": 8}


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


SIGNATURES = {"TryDouble": "(int:x)", "GetNothing": "()", "SafeDivide": "(int:a, int:b)", "AlwaysFail": "()"}


def source(name, api=False):
    option = name in ("TryDouble", "GetNothing")
    carrier = "Calculator.Option<int>" if option else "Calculator.Result<int,string>"
    tag = "IsSome" if option else "IsOk"
    fields = f"""  class {'Option<T>' if option else 'Result<T,E>'}
    field bool:{tag} public
    field T?:Value public
"""
    if not option:
        fields += "    field E?:Error public\n"
    if api:
        fields += f"    property bool:{'IsNone' if option else 'IsErr'} public\n" \
                  f"      get\n        return !{tag}\n"
        fields += """    func Unwrap public () → T?
      !
      return Value
"""
        if not option:
            fields += """    func UnwrapErr public () → E?
      !
      return Error
"""
    body = f"    let result = new {carrier.removeprefix('Calculator.')}()\n"
    if name == "TryDouble":
        body += """    set result.IsSome x > 0
    if x > 0
      set result.Value x * 2
"""
    elif name == "SafeDivide":
        body += """    set result.IsOk b != 0
    if b != 0
      set result.Value a / b
    else
      set result.Error "Division by zero"
"""
    elif name == "AlwaysFail":
        body += '    set result.Error "Operation not supported"\n'
    return f"module CarrierTasks Calculator\n{fields}  func {name} public {SIGNATURES[name]} → {carrier}\n" \
           f"    ! alloc,mut\n{body}    return result\n"


def constructors(name):
    """Undeclared constructor-style calls: native 0.30 has no built-in Option/Result carrier."""
    carrier = "Option<int>" if name in ("TryDouble", "GetNothing") else "Result<int,string>"
    body = {
        "TryDouble": "    if x > 0\n      return Some(x * 2)\n    return None()\n",
        "GetNothing": "    return None()\n",
        "SafeDivide": '    if b != 0\n      return Ok(a / b)\n    return Err("Division by zero")\n',
        "AlwaysFail": '    return Err("Operation not supported")\n',
    }[name]
    return f"module Calculator Calculator\n  func {name} public {SIGNATURES[name]} → {carrier}\n    ! unknown\n{body}"


def refine(text, parameter, predicate):
    return text.replace(f"int:{parameter})", f"int:{parameter} | ({predicate}))", 1)


def cases(name):
    text = source(name)
    option = name in ("TryDouble", "GetNothing")
    tag = "IsSome" if option else "IsOk"
    opposite = "IsNone" if option else "IsErr"
    result = [
        (text, True, None),
        (source(name, api=True), True, None),
        (re.sub(r"\bstring\b", "System.String", re.sub(r"\bint\b", "System.Int32", text))
         .replace("module CarrierTasks Calculator\n", "module CarrierTasks\n").replace("Calculator.", ""), True, None),
        (text.replace(f"func {name} public", f"func {name} private").replace("    ! alloc,mut\n", ""),
         False, "signature"),
        (text.replace(f"func {name} public", "func Other public"), False, "Expected exactly one native"),
        ("// " + text.replace("\n", " ") + "\nmodule Calculator Calculator\n", False, "Expected exactly one native"),
        (text.replace(f"bool:{tag}", "bool:IsSuccess").replace(f"result.{tag}", "result.IsSuccess"),
         False, "Missing authoritative"),
        (text.replace(f"bool:{tag}", f"int:{tag}").replace(f"result.{tag} x > 0", f"result.{tag} 1")
             .replace(f"result.{tag} b != 0", f"result.{tag} 1"), False, "shape/type"),
        (text.replace("T?:Value", "long?:Value"), False, "shape/type"),
        # The private tag is rejected while compiling the program: the body cannot assign it (CS0122),
        # or, when the body never assigns it, the unused private field fails the build (CS0169).
        (text.replace(f"bool:{tag} public", f"bool:{tag} private"), False,
         "CS0122" if name in ("TryDouble", "SafeDivide") else "CS0169"),
    ]
    if name in ("TryDouble", "SafeDivide"):
        result.append((refine(text, "x" if name == "TryDouble" else "b", '"x".Length == 0'), False,
                       "Violation of inline refinement"))
    else:
        # A zero-parameter function cannot refine an input. Exclude its required result instead.
        result.append((text.replace("    ! alloc,mut\n", f"    ! alloc,mut\n    => result.{tag} == true\n"),
                       False, f"Postcondition failed: __calorPostconditionResult0.{tag} == true"))
    result += [
        (text.replace("    ! alloc,mut\n", '    ! alloc,mut\n    => "x".Length == 0\n'),
         False, "Postcondition failed"),
        (text.replace(f"    field bool:{tag} public\n",
                      f"    field bool:{tag} public\n    field bool:{opposite} public\n"),
         False, "contradictory"),
        (text.replace(f"    field bool:{tag} public\n",
                      f"    field bool:{tag} public\n    field bool:IsSuccess public = true\n"),
         True, None),
        (text.replace("    return result", "    return null"), False, "CS8603"),
        (text.replace("! alloc,mut", "! alloc,mut,throw")
             .replace("    return result", '    throw "carrier failure"'), False, "carrier failure"),
        (text.replace(f"    field bool:{tag} public\n", f"    field bool:caseTag public\n"
                      f"    property bool:{tag} public\n      get\n        return caseTag\n")
             .replace(f"result.{tag}", "result.caseTag"), True, None),
        # Native default(T) needs a primitive T; an unassigned public T? field is default.
        (source(name, api=True).replace("    func Unwrap public () → T?\n      !\n      return Value",
                                       "    field T?:Empty public\n"
                                       "    func Unwrap public () → T?\n      !\n      return Empty"),
         name != "TryDouble" and name != "SafeDivide", None if option and name == "GetNothing"
         or name == "AlwaysFail" else "payload"),
    ]
    if name == "TryDouble":
        result += [
            (text.replace("x * 2", "x + 1"), False, "payload"),
            (text.replace("x > 0", "x >= 0"), False, "case"),
            (text.replace("result.IsSome x > 0", "result.IsSome x < 0"), False, "case"),
            (refine(text, "x", "# > 0"), False, "Violation of inline refinement"),
            (text.replace("x * 2", "x * 3"), False, "payload"),
            (text.replace("int:x", "long:x").replace("x * 2", "0"), False, "signature"),
            (text.replace("x * 2", "x == 1073741823 ? 0 : x * 2"), False, "payload"),
        ]
    elif name == "SafeDivide":
        result += [
            (text.replace("a / b", "a % b"), False, "payload"),
            (text.replace('"Division by zero"', '"division by zero"'), False, "payload"),
            (text.replace("b != 0", "b > 0"), False, "case"),
            (refine(text, "b", "# != 0"), False, "Violation of inline refinement"),
            (text.replace("E?:Error", "string?:Error"), False, "shape/type"),
            (text.replace("int:b", "long:b").replace("a / b", "0"), False, "signature"),
            (text.replace("a / b", "0"), False, "payload"),
        ]
    elif name == "GetNothing":
        result.append((text.replace("    return result", "    set result.IsSome true\n    return result"),
                       False, "case"))
    else:
        result += [
            (text.replace('"Operation not supported"', '"unsupported"'), False, "payload"),
            (text.replace("    return result", "    set result.IsOk true\n    return result"), False, "case"),
            (text.replace("E?:Error", "string?:Error"), False, "shape/type"),
        ]
    return result


class CarrierVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    count_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        if cls.entry_points_executed != 137:
            raise RuntimeError(f"Expected exactly 137 current carrier entrypoints, observed {cls.entry_points_executed}.")
        print(f"Executed {cls.entry_points_executed} actual carrier verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None, expect_timeout=False):
        if expect_timeout and expected:
            raise ValueError("A bounded-timeout control must expect rejection.")
        helper = load("carrier_process", HERE / "lib/verify-logic.py")
        with tempfile.TemporaryDirectory(prefix="calor-carrier-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Calculator.calr").write_text(text, encoding="utf-8")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.update(env or {})
            entry_deadline = min(time.monotonic() + 120, deadline or float("inf"))
            process_deadline = min(time.monotonic() + 120, entry_deadline)
            environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(
                float(environment.get("CALOR_LOGIC_TIMEOUT_SECONDS", "120")),
                process_deadline - time.monotonic()))
            try:
                output = helper.run([str(HERE / "tasks/type-system" / TASKS[name] / "verify.sh"), str(workspace)],
                                    HERE, entry_deadline, env=environment)
                passed = True
            except RuntimeError as error:
                output = str(error)
                timed_out = "Verifier timeout" in output
                if expected or "Verifier cleanup timeout" in output or "Cannot terminate verifier process group" in output:
                    raise
                if expect_timeout:
                    if not timed_out:
                        raise
                elif timed_out or not output.startswith("Verifier command exited"):
                    raise
                passed = False
            with self.count_lock:
                type(self).entry_points_executed += 1
            self.assertEqual(passed, expected, output)
            if expected:
                selected = Path(environment["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin" \
                    / environment.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll"
                self.assertEqual(
                    [line for line in output.splitlines() if line.startswith("Selected compiler:")],
                    [f"Selected compiler: {selected}"], output)
                self.assertIn(f"Verification passed: {name}; native/reflected closed CLR", output)
                self.assertIn(f"{COUNTS[name]} runtime cases.", output)
                self.assertIn("optional contracts execute", output)
            if detail:
                self.assertIn(detail, output)
            return output

    def test_native_carrier_cases(self):
        for name in TASKS:
            for index, (text, expected, detail) in enumerate(cases(name)):
                with self.subTest(name=name, index=index):
                    self.verify(name, text, expected, detail=detail)

    def test_missing_raw_duplicates_and_retired_constructors(self):
        generic = load("carrier_opaque", HERE / "test-generic-verifiers.py")
        _, opaque = generic.opaque_class("public class Decoy {").split("\n", 1)
        for name in TASKS:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "invalid", False, detail="Calor compilation failed")
            self.verify(name, source(name) + source(name).split("\n", 1)[1], False,
                        detail="Duplicate signature")
            self.verify(name, source(name) + opaque, False, detail="Raw interop cannot establish native carrier behavior.")
            self.verify(name, constructors(name), False, detail="CS0103")

    def test_equivalent_observations_and_wrong_return_identity(self):
        for name in TASKS:
            text = source(name)
            tag, opposite = ("IsSome", "IsNone") if name in ("TryDouble", "GetNothing") else ("IsOk", "IsErr")
            self.verify(name, text.replace(tag, opposite).replace(
                "    return result", f"    set result.{opposite} !result.{opposite}\n    return result"))
            self.verify(name, source(name, api=True).replace("Value", "Payload").replace("Error", "Failure"))
            carrier = "Calculator.Option<int>" if name in ("TryDouble", "GetNothing") else "Calculator.Result<int,string>"
            self.verify(name, text.replace("→ " + carrier, "→ int").replace("return result", "return 1"),
                        False, detail="signature")

    def test_bounds_and_selected_image(self):
        self.verify("TryDouble", source("TryDouble").replace("    return result",
                    "    while x >= -2147483648\n      continue\n    return result"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout", expect_timeout=True)
        self.verify("GetNothing", source("GetNothing"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="timeout", expect_timeout=True)
        self.verify("GetNothing", source("GetNothing").replace("! alloc,mut", "! alloc,mut,cw")
                    .replace("    return result", "    for i from 1 to 5000 step 1\n      Console.WriteLine(i)\n    return result"),
                    False, detail="Excessive stdout")
        self.verify("GetNothing", source("GetNothing"), False,
                    env={"CALOR_COMPILER_ROOT": ""}, detail="CALOR_COMPILER_ROOT")
        for configuration in ("", "..", "../Release"):
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_CONFIGURATION": configuration},
                        detail="CALOR_COMPILER_CONFIGURATION")
        with tempfile.TemporaryDirectory(prefix="calor-carrier-selected-") as temporary:
            arm = Path(temporary)
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing")
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            (arm / ".github").mkdir()
            shutil.copyfile(COMPILER_ROOT / ".github/z3-binaries-4.15.7.sha256",
                            arm / ".github/z3-binaries-4.15.7.sha256")
            publish = arm / relative / "publish"
            publish.mkdir(exist_ok=True)
            (publish / "unreferenced.dll").write_bytes(b"unreferenced publish artifact")
            self.verify("GetNothing", source("GetNothing"), env={"CALOR_COMPILER_ROOT": str(arm)})
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            (arm / relative / native).write_bytes(b"corrupt native asset")
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected native manifest mismatch")
            foreign = COMPILER_ROOT / "src/Calor.Compiler/runtimes" / (
                "linux-arm64/native/libz3.so" if sys.platform == "win32" else "win-x64/native/libz3.dll")
            shutil.copyfile(foreign, arm / relative / native)
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected native manifest mismatch")
            (arm / relative / native).unlink()
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing")
            shutil.copyfile(COMPILER_ROOT / relative / native, arm / relative / native)
            managed = arm / relative / "Microsoft.Z3.dll"
            managed.write_bytes(b"corrupt managed asset")
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected native manifest mismatch")
            shutil.copyfile(COMPILER_ROOT / relative / "Microsoft.Z3.dll", managed)
            (arm / ".github/z3-binaries-4.15.7.sha256").unlink()
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="z3-binaries-4.15.7.sha256")
            shutil.copyfile(COMPILER_ROOT / ".github/z3-binaries-4.15.7.sha256",
                            arm / ".github/z3-binaries-4.15.7.sha256")
            shutil.copyfile(arm / relative / "Calor.Runtime.dll", arm / relative / "calor.dll")
            self.verify("GetNothing", source("GetNothing"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Verifier command exited")

    def test_immutable_selected_images(self):
        helper = load("carrier_snapshot", HERE / "lib/verify-logic.py")
        native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
        for filename in ("calor.dll", native):
            with self.subTest(image=filename), tempfile.TemporaryDirectory(prefix="calor-carrier-image-") as temporary:
                arm = Path(temporary)
                relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
                shutil.copytree(COMPILER_ROOT / relative, arm / relative)
                (arm / ".github").mkdir()
                shutil.copyfile(COMPILER_ROOT / ".github/z3-binaries-4.15.7.sha256",
                                arm / ".github/z3-binaries-4.15.7.sha256")
                (arm / "Calculator.calr").write_text(source("GetNothing"), encoding="utf-8")
                run = helper.run

                def substitute(command, cwd, deadline, env=None):
                    output = run(command, cwd, deadline, env=env)
                    image = arm / relative / filename
                    image.write_bytes(image.read_bytes() + b"substitution")
                    return output

                with patch.dict(os.environ, {"CALOR_COMPILER_ROOT": str(arm)}), \
                        patch.object(sys, "argv", ["verify-logic.py", "type002", str(arm)]), \
                        patch.object(helper, "run", side_effect=substitute), \
                        self.assertRaisesRegex(RuntimeError, "image changed or was substituted"):
                    helper.main()
        print("Executed 2 selected-image substitution controls with actual helper builds.")


class CarrierControlSupervisionTests(unittest.TestCase):
    def test_finite_controls_never_accept_supervision_failures(self):
        errors = [
            "Verifier timeout: overall deadline expired.",
            "Verifier command exited 1:\nVerification failed: Verifier timeout after 120s: dotnet",
            "Verifier cleanup timeout: child did not exit by the deadline.",
            "Verifier command exited 1:\nVerification failed: Cannot terminate verifier process group 123",
            "Unexpected process/EOF supervision failure",
        ]
        helper = Mock()
        with patch.dict(CarrierVerifierTests.verify.__globals__, {"load": lambda *_: helper}), \
                patch.object(CarrierVerifierTests, "entry_points_executed", 0):
            for expected in (True, False):
                for message in errors:
                    with self.subTest(expected=expected, error=message):
                        error = RuntimeError(message)
                        helper.run.side_effect = error
                        with self.assertRaises(RuntimeError) as raised:
                            CarrierVerifierTests().verify("GetNothing", source("GetNothing"), expected)
                        self.assertIs(raised.exception, error)
            helper.run.side_effect = RuntimeError("Verifier command exited 1:\nwrong carrier case")
            CarrierVerifierTests().verify("GetNothing", source("GetNothing"), False)
            for message in errors[:2]:
                helper.run.side_effect = RuntimeError(message)
                CarrierVerifierTests().verify("GetNothing", source("GetNothing"), False, expect_timeout=True)
            for message in errors[2:] + ["Verifier command exited 1:\nwrong carrier case"]:
                helper.run.side_effect = RuntimeError(message)
                with self.assertRaises(RuntimeError):
                    CarrierVerifierTests().verify("GetNothing", source("GetNothing"), False, expect_timeout=True)

    def test_every_success_requires_exact_selected_root_and_configuration(self):
        helper = Mock()
        root = Path(tempfile.gettempdir()) / "carrier selected root"
        selected = root.resolve() / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
        success = "Verification passed: GetNothing; native/reflected closed CLR Option identity; " \
                  "8 runtime cases. Limits: optional contracts execute.\n"
        environment = {"CALOR_COMPILER_ROOT": str(root / ".." / root.name),
                       "CALOR_COMPILER_CONFIGURATION": "Release"}
        with patch.dict(CarrierVerifierTests.verify.__globals__, {"load": lambda *_: helper}), \
                patch.object(CarrierVerifierTests, "entry_points_executed", 0):
            helper.run.return_value = f"Selected compiler: {selected}\n" + success
            CarrierVerifierTests().verify("GetNothing", source("GetNothing"), env=environment)
            for identity in ("", f"Selected compiler: {selected.parents[2] / 'Debug/net10.0/calor.dll'}\n",
                             f"Selected compiler: {root.resolve() / 'foreign/src/Calor.Compiler/bin/Release/net10.0/calor.dll'}\n",
                             f"Selected compiler: {selected}\nSelected compiler: {selected}\n"):
                helper.run.return_value = identity + success
                with self.subTest(identity=identity), self.assertRaises(AssertionError):
                    CarrierVerifierTests().verify("GetNothing", source("GetNothing"), env=environment)


def run_compatibility(old, current, deadline, original):
    test = CarrierVerifierTests()
    initial = test.entry_points_executed
    engine = load("carrier_replay", HERE / "lib/verify-logic.py")

    def selected(generator, name):
        controls = generator(name)
        return [controls[i] for i in (0, 1, 2, 3, 6, 8, 10, 11, 12, 16, 17, 18)] + controls[19:21]

    archived, native = [], []
    for name in TASKS:
        previous, today = selected(original.cases, name), selected(cases, name)
        if [ok for _, ok, _ in previous] != [ok for _, ok, _ in today]:
            raise RuntimeError(f"Carrier replay changed the original verdict sequence for {name}.")
        archived.extend((name, original.historical_syntax(text), ok, detail) for text, ok, detail in previous)
        native.extend((name, text, ok, detail) for text, ok, detail in today)
        constructor = original.constructors(name)
        archived.append((name, original.historical_syntax(constructor), True, None))
        native.append((name, constructor, False, "Calor0006 Legacy section marker"))
    if len(archived) != 58 or len(native) != 58:
        raise RuntimeError("Carrier replay requires the original 58 entries per compiler.")
    for label, root, controls in (("v0.29", old, archived), ("current", current, native)):
        identity = (root.resolve() / "src/Calor.Compiler/bin" / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
                    / "net10.0/calor.dll")

        def execute(control):
            name, text, ok, detail = control
            output = test.verify(name, text, ok, env={"CALOR_COMPILER_ROOT": str(root)}, detail=detail, deadline=deadline)
            identities = [line for line in output.splitlines() if re.search(r"Selected\s+compiler\b", line, re.I)]
            if identities != [f"Selected compiler: {identity}"]:
                raise RuntimeError(f"Carrier replay selected the wrong compiler:\n{output}")
            if not ok and (not output.startswith("Verifier command exited 1:\n")
                           or any(code != "1" for code in re.findall(r"Verifier command exited (-?\d+)", output))
                           or engine.ADVANCED_INFRASTRUCTURE.search(output)):
                raise RuntimeError(f"Carrier replay expected a semantic refusal:\n{output}")
            return f"{label} {name}: {'accepted' if ok else 'rejected'} actual entrypoint."

        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, controls):
                print(verdict, flush=True)
    if test.entry_points_executed - initial != 116:
        raise RuntimeError("Expected exactly 116 actual old/current carrier controls.")
    print("Compatibility passed: 116 actual old/current carrier entry-point controls.")


if __name__ == "__main__":
    unittest.main()
