#!/usr/bin/env python3
"""Real basic-001..004 entrypoint controls; no provider calls or active fixtures."""

import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import time
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASK_NAMES = {
    "GetZero": "01_simple_function", "Multiply": "02_params_function",
    "IsPositive": "03_return_type", "PrintNumber": "04_effect_declaration",
}
SIGNATURES = {
    "GetZero": "func GetZero public () → int",
    "Multiply": "func Multiply public (int:a, int:b) → int",
    "IsPositive": "func IsPositive public (int:x) → bool",
    "PrintNumber": "func PrintNumber public (int:x) → void",
}
BODIES = {
    "GetZero": "return 0", "Multiply": "return a * b",
    "IsPositive": "return x > 0", "PrintNumber": "System.Console.WriteLine(x)",
}
ALTERNATIVES = {
    "GetZero": "let int:zero = 0\nreturn zero",
    "Multiply": "let int:product = b * a\nreturn product",
    "IsPositive": "if x <= 0\n  return false\nreturn true",
    "PrintNumber": "let int:value = x\nSystem.Console.WriteLine(value)",
}
WRONG = {"GetZero": "return 1", "Multiply": "return a + b",
         "IsPositive": "return x >= 0", "PrintNumber": "System.Console.WriteLine(0)"}
COUNTS = {"GetZero": 1, "Multiply": 205, "IsPositive": 11, "PrintNumber": 11}


def source(name, *, body=None, signature=None, refinement=None, post=None, row=None, overflow=None):
    signature = signature or SIGNATURES[name]
    if refinement is not None:
        parameter = ":a" if name == "Multiply" else ":x"
        if parameter not in signature:
            raise ValueError(f"No parameter for a refinement in {signature}")
        signature = signature.replace(parameter, f"{parameter} | ({refinement})", 1)
    if row is None:
        row = "! cw" if name == "PrintNumber" else "!"
    lines = ([row] if row else []) + ([f"=> {post}"] if post else [])
    lines += (BODIES[name] if body is None else body).splitlines()
    module = "module Calculator" + (f" overflow {overflow}" if overflow else "")
    return module + "\n  " + signature + "\n" + "".join(
        "    " + line + "\n" for line in lines)


def aliased_source(name, body):
    signature = SIGNATURES[name].replace("int:", "System.Int32:").replace("→ int", "→ System.Int32")
    return source(name, body=body, signature=signature, refinement=None if name == "GetZero" else "true", post="true")


class BasicSyntaxVerifierTests(unittest.TestCase):
    entry_points_executed = 0

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real basic-syntax verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None):
        with tempfile.TemporaryDirectory(prefix="calor-basic-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Calculator.calr").write_text(text, encoding="utf-8")
            configuration = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            configuration.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            configuration.update(env or {})
            timeout = 135
            if deadline is not None:
                timeout = min(timeout, deadline - time.monotonic())
                if timeout <= 0:
                    raise RuntimeError("Basic compatibility exceeded its overall deadline.")
                configuration["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(120, timeout))
            result = subprocess.run(
                [str(HERE / "tasks/basic-syntax" / TASK_NAMES[name] / "verify.sh"), str(workspace)],
                env=configuration, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                timeout=timeout)
            type(self).entry_points_executed += 1
            self.assertEqual(result.returncode, 0 if expected else 1, result.stdout)
            if deadline is not None:
                root = Path(configuration["CALOR_COMPILER_ROOT"]).resolve()
                build = configuration.get("CALOR_COMPILER_CONFIGURATION", "Debug")
                image = root / "src/Calor.Compiler/bin" / build / "net10.0/calor.dll"
                self.assertEqual([line for line in result.stdout.splitlines() if line.startswith("Selected compiler:")],
                                 [f"Selected compiler: {image}"], result.stdout)
            if expected:
                self.assertIn(f"Verification passed: {name};", result.stdout)
                self.assertIn(f"{COUNTS[name]} " + ("exact stdout cases." if name == "PrintNumber"
                                                   else "runtime cases."), result.stdout)
            if detail:
                self.assertIn(detail, result.stdout)
            return result.stdout

    def test_alternatives_aliases_and_optional_contracts(self):
        for name in TASK_NAMES:
            for body in (BODIES[name], ALTERNATIVES[name]):
                self.verify(name, source(name, body=body))
                self.verify(name, aliased_source(name, body))
            self.verify(name, source(name, refinement=None if name == "GetZero" else "true || false", post="true")
                        + "  func Unrelated public () → int\n    !\n    => result == 7\n    return 7\n")
        self.verify("Multiply", source("Multiply", signature="func Multiply public (int:a, System.Int32:b) → int"))
        self.verify("Multiply", source("Multiply", post="result == a * b"))
        self.verify("GetZero", source("GetZero", post="result == 0"))
        self.verify("IsPositive", source("IsPositive", post="result == (x > 0)"))
        self.verify("PrintNumber", source("PrintNumber", row="! cw, cr"))

    def test_checked_and_unchecked_representable_products(self):
        for overflow in ("checked", "unchecked"):
            self.verify("Multiply", source("Multiply", overflow=overflow))

    def test_missing_private_comment_only_and_stubs(self):
        for name in TASK_NAMES:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "// " + " ".join((SIGNATURES[name], BODIES[name]))
                        + "\nmodule Calculator\n", False, detail="Expected exactly one")
            self.verify(name, source(name).replace(f"func {name} ", "func Other "), False,
                        detail="Expected exactly one")
            self.verify(name, source(name, signature=SIGNATURES[name].replace(" public ", " private "), row=""), False,
                        detail="Wrong public signature")
            self.verify(name, source(name, body=""), False,
                        detail="Wrong stdout" if name == "PrintNumber" else "(CS0161)")
            self.verify(name, source(name, body=WRONG[name]), False,
                        detail="Wrong stdout" if name == "PrintNumber" else "expected")

    def test_exact_signatures(self):
        for name in TASK_NAMES:
            self.verify(name, source(name, signature=SIGNATURES[name].split("→")[0] + "→ long", body="return 0"),
                        False, detail="Wrong public signature")
            for signature in (SIGNATURES[name].replace(name, name + "<T>", 1),
                              SIGNATURES[name].replace(" public ", " public async ")):
                self.verify(name, source(name, signature=signature), False, detail="Wrong public signature")
        self.verify("GetZero", source("GetZero", signature="func GetZero public (int:x) → int"), False,
                    detail="Wrong public signature")
        self.verify("GetZero", source("GetZero", signature="func GetZero public () → void", body=""), False,
                    detail="Wrong public signature")
        self.verify("Multiply", source("Multiply", signature="func Multiply public (int:b, int:a) → int"), False,
                    detail="Wrong public signature")
        for name in ("Multiply", "IsPositive", "PrintNumber"):
            body = {"Multiply": "return 0", "IsPositive": "return true", "PrintNumber": BODIES[name]}[name]
            self.verify(name, source(name, signature=SIGNATURES[name].replace("int:", "long:", 1), body=body), False,
                        detail="Wrong public signature")
            other = "a" if name == "Multiply" else "x"
            self.verify(name, source(name, signature=SIGNATURES[name].replace(f":{other}", ":other"),
                                     body=BODIES[name].replace(other, "other")),
                        False, detail="Wrong public signature")

    def test_optional_guards_do_not_narrow_prompt_domain(self):
        for name in TASK_NAMES:
            for guard in (() if name == "GetZero" else ("# >= 0", "# != 17", "false")):
                self.verify(name, source(name, refinement=guard, post="true"), False,
                            detail="Basic preconditions exclude prompt inputs")
            self.verify(name, source(name, post="false"), False, detail="Postcondition failed: false")
        self.verify("IsPositive", source("IsPositive", refinement="# >= -2147483648"))
        self.verify("Multiply", source("Multiply", refinement="# <= 0 || # > 0"))
        self.verify("IsPositive", source("IsPositive",
                    signature="func IsPositive public (System.Int32:x | (# >= -2147483648)) → bool"))
        self.verify("IsPositive", source("IsPositive",
                    signature="func IsPositive public (int:x | (# > 0)) → bool"), False,
                    detail="Basic preconditions exclude prompt inputs")

    def test_independent_product_boundary_oracles(self):
        for body in ("return a", "return b", "return 0", "return a - b",
                     "if a == b\n  return 0\nreturn a * b",
                     "if a == -46340\n  return 0\nreturn a * b",
                     "if a == -2147483648\n  return 0\nreturn a * b"):
            self.verify("Multiply", source("Multiply", body=body), False, detail="expected")
        self.verify("IsPositive", source("IsPositive", body="return x != 0"), False, detail="expected")
        self.verify("IsPositive", source("IsPositive",
                    body="if x == 2147483647\n  return false\nreturn x > 0"), False, detail="expected")

    def test_original_effect_and_exact_output(self):
        for row, diagnostic in (("", "Calor0124"), ("!", "Calor0410"), ("! cr", "Calor0410")):
            self.verify("PrintNumber", source("PrintNumber", row=row), False, detail=diagnostic)
        unrelated = "  func Decoy public (int:x) → void\n    ! cw\n    System.Console.WriteLine(x)\n"
        self.verify("PrintNumber", source("PrintNumber", row="!", body="") + unrelated, False,
                    detail="Declared console-write effect")
        for body in ('// System.Console.WriteLine(x)\nSystem.Console.WriteLine("x")',
                     'System.Console.WriteLine(x)\nSystem.Console.WriteLine("extra")',
                     'System.Console.WriteLine("PrintNumber ! cw")',
                     "if x == -2147483648\n  System.Console.WriteLine(0)\nelse\n  System.Console.WriteLine(x)",
                     "System.Console.Write(x)"):
            self.verify("PrintNumber", source("PrintNumber", body=body), False, detail="Wrong stdout")
        self.verify("PrintNumber", source("PrintNumber").replace("PrintNumber", "PrintResult"), False,
                    detail="Expected exactly one")

    def test_selector_collision_preserves_required_logic_proofs(self):
        specification = importlib.util.spec_from_file_location("logic_controls", HERE / "test-logic-verifiers.py")
        logic = importlib.util.module_from_spec(specification)
        specification.loader.exec_module(logic)
        test = logic.LogicVerifierTests()
        for post in (None, "true", "!result || x > 0"):
            text = source("IsPositive", post=post)
            self.verify("IsPositive", text)
            test.verify("IsPositive", text, False, rejection=logic.native_rejection("IsPositive", "post"))
            unrelated = "  func Unrelated public (int:x) → bool\n    !\n    => result == (x > 0)\n    return x > 0\n"
            self.verify("IsPositive", text + unrelated)
            test.verify("IsPositive", text + unrelated, False, rejection=logic.native_rejection("IsPositive", "post"))
        print(f"Executed {logic.LogicVerifierTests.entry_points_executed} additional logic selector-collision controls.")

    def test_compile_runtime_and_deadline_failures(self):
        self.verify("GetZero", "invalid source", False, detail="Calor compilation failed")
        self.verify("GetZero", source("GetZero", row="! throw", body='throw "basic runtime failure"'),
                    False, detail="basic runtime failure")
        self.verify("GetZero", source("GetZero", body="while true\n  continue\nreturn 0"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="timeout")
        self.verify("PrintNumber", source("PrintNumber", body='while true\n  System.Console.WriteLine("many")'), False,
                    detail="Excessive stdout")
        self.verify("GetZero", source("GetZero"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="timeout")
        with tempfile.TemporaryDirectory(prefix="calor-basic-missing-arm-") as arm:
            self.verify("GetZero", source("GetZero"), False,
                        env={"CALOR_COMPILER_ROOT": arm}, detail="Selected compiler dependency missing")


def compatibility_cases(name):
    cases = [
        (source(name), True, None),
        (aliased_source(name, ALTERNATIVES[name]), True, None),
        (source(name, body=WRONG[name]), False, "Wrong stdout" if name == "PrintNumber" else "expected"),
        (source(name, signature=SIGNATURES[name].replace(" public ", " private "), row=""), False, "Wrong public signature"),
        ((source(name, post="false"), False, "Postcondition failed: false") if name == "GetZero" else
         (source(name, refinement="false"), False, "Basic preconditions exclude prompt inputs")),
    ]
    if name == "PrintNumber":
        cases += [(source(name, row="!", body=""), False, "Declared console-write effect"),
                  (source(name, body='System.Console.WriteLine(x)\nSystem.Console.WriteLine("extra")'), False, "Wrong stdout")]
    if name == "Multiply":
        cases += [(source(name, overflow=mode), True, None) for mode in ("checked", "unchecked")]
    return cases


def run_compatibility(old, current, deadline, old_cases):
    test = BasicSyntaxVerifierTests()
    current_cases = {name: compatibility_cases(name) for name in TASK_NAMES}
    for name in TASK_NAMES:
        test.assertEqual([ok for _, ok, _ in old_cases[name]], [ok for _, ok, _ in current_cases[name]])
    for arm, root, historical in (("v0.29", old, True), ("current", current, False)):
        for name in TASK_NAMES:
            for text, expected, detail in (old_cases if historical else current_cases)[name]:
                test.verify(name, text, expected, env={"CALOR_COMPILER_ROOT": str(root)}, detail=detail, deadline=deadline)
                print(f"{arm} {name}: {'passed' if expected else 'rejected'}")
    test.verify("GetZero", old_cases["GetZero"][0][0], False, env={"CALOR_COMPILER_ROOT": str(current)},
                detail="Calor0006 Legacy section marker", deadline=deadline)
    if BasicSyntaxVerifierTests.entry_points_executed != 49:
        raise RuntimeError("Expected exactly 49 actual old/current basic compatibility controls.")
    print("Compatibility passed: 49 actual old/current basic entry-point controls.")


if __name__ == "__main__":
    unittest.main()
