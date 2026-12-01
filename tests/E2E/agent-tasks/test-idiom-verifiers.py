#!/usr/bin/env python3
"""Real idiom-001..002 controls; source strings and disposable native inputs only."""

import importlib.util
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASKS = {"Clamp": "01_option_return", "IsEven": "02_match_option"}
BASE_SIGNATURES = {
    "Clamp": "func Clamp public (int:min, int:max, int:value) → int",
    "IsEven": "func IsEven public (int:n) → bool",
}
# Preconditions are parameter refinements (#1618): parameter -> predicate.
ENTRY = {"Clamp": {"max": "# >= min"}, "IsEven": {}}
CONTRACTS = {
    "Clamp": "=> result >= min\n=> result <= max",
    "IsEven": "=> result == (n % 2 == 0)",
}
BODIES = {
    "Clamp": "if value < min\n  return min\nif value > max\n  return max\nreturn value",
    "IsEven": "return n % 2 == 0",
}
ALTERNATIVES = {
    "Clamp": "return value > max ? max : (value < min ? min : value)",
    "IsEven": "if n % 2 != 0\n  return false\nreturn true",
}
EQUIVALENT = {
    "Clamp": ({"max": "!(min > #)"}, "=> min <= result && max >= result"),
    "IsEven": ({}, "=> (!result || n % 2 == 0) && (result || n % 2 != 0)"),
}
WEAK = {
    "Clamp": "=> result >= min || result <= max",
    "IsEven": "=> !result || n % 2 == 0",
}
BOUNDARIES = [-2147483648, -2147483647, -1073741824, -46340, -100, -7, -3, -2, -1,
              0, 1, 2, 3, 7, 100, 46340, 1073741823, 2147483646, 2147483647]
COUNTS = {"Clamp": 3610, "IsEven": len(set(BOUNDARIES) | set(range(-256, 257)))}


def load(name, filename):
    specification = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(specification)
    specification.loader.exec_module(module)
    return module


def header(name, entry=None, *, base=None):
    text = base or BASE_SIGNATURES[name]
    for parameter, predicate in (ENTRY[name] if entry is None else entry).items():
        text, count = re.subn(rf":{parameter}(?=[,)])", f":{parameter} | ({predicate})", text)
        if count != 1:
            raise ValueError(f"Cannot refine {parameter} in {text}.")
    return text


def source(name, *, body=None, contracts=None, signature=None, overflow=None, effects="!"):
    # Public boundaries need their own effect row; private bodies infer it and reject one.
    lines = [effects] if effects else []
    lines += (CONTRACTS[name] if contracts is None else contracts).splitlines()
    lines += (BODIES[name] if body is None else body).splitlines()
    module = "module Calculator" + (f" overflow {overflow}" if overflow else "")
    return module + "\n  " + (signature or header(name)) + "\n" + "".join(
        "    " + line + "\n" for line in lines)


def inline_source(name, *, narrowed=False):
    if name == "Clamp":
        entry = {"min": "# < max" if narrowed else "# <= max"}
    else:
        entry = {"n": "# >= 0" if narrowed else "# >= -2147483648"}
    return source(name, signature=header(name, entry))


def cases(name):
    """Shared real entrypoint cases for the native compiler."""
    parameter = "value" if name == "Clamp" else "n"
    optional = ("=> result == min || result == max || result == value" if name == "Clamp"
                else "=> (n % 2 == 0) == result")
    wrong_body = "return min" if name == "Clamp" else "return false"
    wrong_boundary = ("if min == -2147483648\n  return max\n" if name == "Clamp"
                      else "if n == -2147483648\n  return false\n")
    spelled = BASE_SIGNATURES[name].replace("int", "System.Int32").replace("bool", "System.Boolean")
    entry, equivalent = EQUIVALENT[name]
    return [
        (source(name), True, None),
        (source(name, body=ALTERNATIVES[name], contracts=equivalent,
                signature=header(name, entry, base=spelled)), True, None),
        (inline_source(name), True, None),
        (source(name, contracts=CONTRACTS[name] + "\n=> true\n" + optional,
                signature=header(name, {**ENTRY[name], parameter: "true"})), True, None),
        (source(name, signature=header(name, base=BASE_SIGNATURES[name].replace("int:", "System.Int32:", 1))),
         True, None),
        (source(name, contracts="", signature=header(name, {})), False, "writing"),
        (source(name, contracts=WEAK[name]), False, "Missing/weakened writing postconditions"),
        (source(name, contracts="=> false", signature=header(name, {parameter: "false"})),
         False, "Missing/wrong writing preconditions"),
        (inline_source(name, narrowed=True), False, "Missing/wrong writing preconditions"),
        (source(name, signature=header(name, {**ENTRY[name], parameter: "# != 17"})),
         False, "Missing/wrong writing preconditions"),
        (source(name, contracts=CONTRACTS[name] + "\n=> false"),
         False, "Writing postconditions exclude a required output"),
        (source(name, contracts=CONTRACTS[name] + f"\n=> 0 / ({parameter} - {parameter}) == 0"),
         False, "undefined"),
        (source(name, contracts=CONTRACTS[name] + f"\n=> {parameter} + 1 == {parameter} + 1"),
         False, "undefined"),
        (source(name, signature=header(name).replace(" public ", " private "), effects=None),
         False, "Wrong public signature"),
        (source(name, signature=header(name, base=BASE_SIGNATURES[name].replace("int:", "long:", 1)),
                body="return 0" if name == "Clamp" else "return false"),
         False, "Wrong public signature"),
        (source(name).replace(f"func {name} ", "func Other "), False, "Expected exactly one"),
        ("// " + source(name).replace("\n", " ") + "\nmodule Calculator\n", False, "Expected exactly one"),
        (source(name, contracts="", signature=header(name, {})) + source(name).replace(
            "module Calculator\n", "").replace(f"func {name} ", "func Decoy "), False, "writing"),
        (source(name, body=wrong_body), False, "returned -2147483648; expected -2147483647."
         if name == "Clamp" else "Postcondition failed:"),
        (source(name, body=wrong_boundary + BODIES[name]), False, "returned -2147483647; expected -2147483648."
         if name == "Clamp" else "Postcondition failed:"),
    ]


class IdiomVerifierTests(unittest.TestCase):
    entry_points_executed = 0

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real idiom verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None):
        with tempfile.TemporaryDirectory(prefix="calor-idiom-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Calculator.calr").write_text(text, encoding="utf-8")
            configuration = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            configuration.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            configuration.update(env or {})
            timeout = 135
            if deadline is not None:
                timeout = min(120, deadline - time.monotonic())
                if timeout <= 0:
                    raise RuntimeError("Idiom compatibility exceeded its 600-second deadline.")
                configuration["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(timeout)
            result = subprocess.run(
                [str(HERE / "tasks/calor-idioms" / TASKS[name] / "verify.sh"), str(workspace)],
                env=configuration, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
            self.assertEqual(result.returncode, 0 if expected else 1, result.stdout)
            if expected or deadline is not None:
                image = (Path(configuration["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin"
                         / configuration.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll")
                self.assertEqual([line for line in result.stdout.splitlines() if "Selected compiler:" in line],
                                 [f"Selected compiler: {image}"], result.stdout)
            if detail != "timeout":
                self.assertNotRegex(result.stdout, r"\b(?:UNKNOWN|timeout|deadline)\b")
            if expected:
                self.assertIn(f"Verification passed: {name}; idiom predicates and {COUNTS[name]} runtime cases;", result.stdout)
                self.assertIn(f"{3 if name == 'Clamp' else 0} domain rejection cases.", result.stdout)
                self.assertIn("Limits: full signed Int32 prompt domain", result.stdout)
                self.assertIn("not a universal body proof", result.stdout)
            if detail:
                self.assertIn(detail, result.stdout)
            type(self).entry_points_executed += 1
            return result.stdout

    def test_actual_entrypoints(self):
        for name in TASKS:
            for text, expected, detail in cases(name):
                with self.subTest(name=name, detail=detail, expected=expected):
                    self.verify(name, text, expected, detail=detail)

    def test_mandatory_exact_contracts_and_optional_definedness(self):
        required = CONTRACTS["Clamp"].splitlines()
        self.verify("Clamp", source("Clamp", signature=header("Clamp", {})), False,
                    detail="Missing/wrong writing preconditions")
        for index in range(len(required)):
            self.verify("Clamp", source("Clamp", contracts="\n".join(required[:index] + required[index + 1:])),
                        False, detail="Missing/weakened writing postconditions")
        self.verify("Clamp", source("Clamp", contracts="=> result >= min && result <= max",
                                    signature=header("Clamp", {"max": "# > min"})),
                    False, detail="Missing/wrong writing preconditions")
        for post, entry in (("=> result || n % 2 != 0", {}),
                            ("=> result == (n % 2 == 1)", {}),
                            ("=> result == (n % 2 == -1)", {}),
                            (CONTRACTS["IsEven"], {"n": "# >= 0"})):
            self.verify("IsEven", source("IsEven", contracts=post, signature=header("IsEven", entry)),
                        False, detail="Missing/wrong writing preconditions" if entry else "Missing/weakened writing postconditions")
        for name in TASKS:
            parameter = "value" if name == "Clamp" else "n"
            for post, detail in ((f"=> {parameter} % -1 == 0", "undefined/overflowing arithmetic"),
                                 (f"=> (long){parameter} == (long){parameter}", "does not support TypeOperationNode"),
                                 ("=> Identity(1) == 1", "does not support CallExpressionNode")):
                extra = "  func Identity private (int:x) → int\n    return x\n"
                self.verify(name, source(name, contracts=CONTRACTS[name] + "\n" + post) + extra, False, detail=detail)
            self.verify(name, source(name, signature=header(
                name, {**ENTRY[name], parameter: "# % 2 == # % 2"})))
            self.verify(name, source(name, contracts=CONTRACTS[name]
                                     + f"\n=> true || 1 / ({parameter} - {parameter}) == 0"))
            self.verify(name, source(name, contracts=CONTRACTS[name] + "\n=> local == 0",
                        body="let int:local = 0\n" + BODIES[name]), False,
                        detail="Postcondition can only reference parameters and 'result'")
            self.verify(name, source(name, contracts=CONTRACTS[name] + "\n=> # == 0"), False,
                        detail="Self-reference '#' can only be used inside a refinement type predicate")
        self.verify("IsEven", source("IsEven", contracts="=> (n % 2 == 0) ? result : !result"))

    def test_exact_signatures_and_runtime_decoys(self):
        for name in TASKS:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, source(name, body=""), False, detail="Generated C# failed compilation (CS0165)")
            self.verify(name, source(name) + source(name).replace("module Calculator\n", ""), False,
                        detail=f"Calor0206 Duplicate signature '{name}(")
            for overflow in ("checked", "unchecked"):
                self.verify(name, source(name, overflow=overflow))
        for signature in (
            "func Clamp public (int:value, int:min, int:max) → int",
            "func Clamp public (int:min, int:max, int:value, int:extra) → int",
            "func Clamp public (int:min, int:max, int:value) → long",
        ):
            self.verify("Clamp", source("Clamp", signature=header("Clamp", base=signature)), False,
                        detail="Wrong public signature")
        self.verify("IsEven", source("IsEven", signature="func IsEven public (int:n) → int",
                    contracts="=> result == 0", body="return 0"), False, detail="Wrong public signature")
        wrong_bound = "returned -2147483647; expected -2147483648."
        for body, detail in (("return max", wrong_bound), ("return value", "Postcondition failed:"),
                             ("return value < min ? min : max", wrong_bound)):
            self.verify("Clamp", source("Clamp", body=body), False, detail=detail)
        for body in ("return true", "return n % 2 == 1", "return n >= 0",
                     "let bool:unused = n % 2 == 0\nreturn false",
                     "if n == 2147483647\n  return true\n" + BODIES["IsEven"],
                     "if n == -255\n  return true\n" + BODIES["IsEven"]):
            self.verify("IsEven", source("IsEven", body=body), False, detail="Postcondition failed:")

    def test_preserved_selector_collisions(self):
        logic = load("idiom_logic_controls", "test-logic-verifiers.py")
        basic = load("idiom_basic_controls", "test-basic-syntax-verifiers.py")
        logic_test = logic.LogicVerifierTests()
        basic_test = basic.BasicSyntaxVerifierTests()
        for name in ("Clamp", "IsPositive", "Max"):
            logic_test.verify(name, logic.source(name))
            logic_test.verify(name, logic.source(name, contracts=""), False,
                              rejection=logic.native_rejection(name, "post"))
        basic_test.verify("IsPositive", basic.source("IsPositive"))
        basic_test.verify("IsPositive", basic.source("IsPositive", body="return x >= 0"), False,
                          detail="IsPositive(0) returned True; expected False")
        logic_test.verify("Clamp", source("Clamp"), False, detail="Wrong public signature",
                          rejection=logic.native_rejection("Clamp", "signature"))
        self.verify("Clamp", logic.source("Clamp"), False, detail="Wrong public signature")
        print("Executed 7 preserved logic and 2 basic selector-collision controls.")

    def test_preserved_enum_and_flow_guards(self):
        enums = load("idiom_enum_controls", "test-enum-verifiers.py")
        flow = load("idiom_flow_controls", "test-control-flow-verifiers.py")
        enum_test = enums.EnumVerifierTests()
        flow_test = flow.ControlFlowVerifierTests()
        for name in ("Status", "Priority"):
            enum_test.verify(name, enums.source(name))
        enum_test.verify("Priority", enums.source("Priority", body="return true"), False, detail="expected")
        header = "module Effects Effects block\n  func PrintNumbers public () → void\n    ! cw\n"
        flow_test.verify("PrintNumbers", header + "    for index from 1 to 5 step 1\n      System.Console.WriteLine(index)\n")
        flow_test.verify("PrintNumbers", header + "".join(f"    System.Console.WriteLine({n})\n" for n in range(1, 6)),
                         False, detail="Required native control flow")
        print("Executed 3 preserved enum and 2 control-flow guards.")

    def test_selected_arm_native_only_and_timeout_guards(self):
        for name in TASKS:
            self.verify(name, source(name), False, env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="timeout")
        self.verify("IsEven", source("IsEven", body="while true\n  continue\nreturn true"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout")
        for configuration in ("", "..", "../Debug"):
            self.verify("IsEven", source("IsEven"), False, env={"CALOR_COMPILER_CONFIGURATION": configuration},
                        detail="CALOR_COMPILER_CONFIGURATION")
        with tempfile.TemporaryDirectory(prefix="calor-idiom-missing-arm-") as temporary:
            arm = Path(temporary)
            self.verify("Clamp", source("Clamp"), False, env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail="Selected compiler dependency missing")
            configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
            relative = Path("src/Calor.Compiler/bin") / configuration / "net10.0"
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            native = {"darwin": "libz3.dylib", "linux": "libz3.so", "win32": "libz3.dll"}[sys.platform]
            (arm / relative / native).write_bytes(b"not a native Z3 library")
            for name in TASKS:
                output = self.verify(name, source(name), False, env={"CALOR_COMPILER_ROOT": str(arm)})
                self.assertRegex(output, r"System\.(?:DllNotFound|BadImageFormat)Exception:")
            (arm / relative / native).unlink()
            self.verify("IsEven", source("IsEven"), False, env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail="Selected compiler dependency missing")
        result = subprocess.run(
            [sys.executable, str(HERE / "lib/verify-logic.py"), "--check-native"],
            env=dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT)), text=True,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=135)
        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("Selected native Z3 prerequisite passed: SATISFIABLE.", result.stdout)
        print("Executed 1 preserved native-only control.")


def run_compatibility(old, current, deadline, archived):
    test = IdiomVerifierTests()
    before = test.entry_points_executed
    for arm, root in (("v0.29", old), ("current", current)):
        for name in TASKS:
            for native, historical in zip(cases(name), archived[name], strict=True):
                text, expected, detail = native
                old_text, old_expected, old_detail = historical
                test.assertEqual(expected, old_expected)
                if arm == "v0.29":
                    text, detail = old_text, old_detail or detail
                test.verify(name, text, expected, env={"CALOR_COMPILER_ROOT": str(root)}, detail=detail, deadline=deadline)
                print(f"{arm} {name}: {'passed' if expected else 'rejected'}")
    test.verify("IsEven", archived["IsEven"][0][0], False, env={"CALOR_COMPILER_ROOT": str(current)},
                detail="Calor0006 Legacy section marker", deadline=deadline)
    test.assertEqual(test.entry_points_executed - before, 81)
    print("Compatibility passed: 81 actual old/current idiom entry-point controls.")


if __name__ == "__main__":
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    if sys.argv[1:] in ([], ["-v"]) and IdiomVerifierTests.entry_points_executed != 97:
        raise RuntimeError(f"Expected 97 actual current idiom controls, observed {IdiomVerifierTests.entry_points_executed}.")
