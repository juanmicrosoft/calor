#!/usr/bin/env python3
"""Real cf-001..cf-004 entry-point controls; no agents or active corpus fixtures."""

from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import re
import runpy
import shutil
import sys
import tempfile
from threading import Lock
import time
import unittest


HERE = Path(__file__).resolve().parent
ENGINE = runpy.run_path(str(HERE / "lib/verify-logic.py"))
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
TASK_NAMES = {
    "PrintNumbers": "01_for_loop", "Countdown": "02_while_loop",
    "DoWhileDemo": "03_do_while_loop", "Classify": "04_if_elseif_else",
}
SIGNATURES = {
    name: f"func {name} " + ("(int:x) → int" if name == "Classify" else "() → void")
    for name in TASK_NAMES
}
# `for ... from ... to ... step` is the counted loop: inclusive bounds, evaluated once.
BODIES = {
    "PrintNumbers": "for index from 1 to 5 step 1\n  Console.WriteLine(index)",
    "Countdown": "var int:counter = 5\nwhile counter > 0\n  Console.WriteLine(counter)\n  set counter counter - 1",
    "DoWhileDemo": "var int:counter = 0\ndo\n  Console.WriteLine(counter)\n  set counter counter + 1\nwhile counter < 3",
    "Classify": "if x < 0\n  return -1\nelse if x == 0\n  return 0\nelse\n  return 1",
}
CLASSIFY_EXPRESSION = "return x < 0 ? -1 : (x == 0 ? 0 : 1)"
EXPECTED_STDOUT = {
    "PrintNumbers": range(1, 6), "Countdown": range(5, 0, -1), "DoWhileDemo": range(3),
}
COUPLING_CASES = {
    name: [
        ("dormant", "if false\n" + "\n".join("  " + line for line in BODIES[name].splitlines())
         + "\n" + (CLASSIFY_EXPRESSION if name == "Classify"
                    else "\n".join(f"Console.WriteLine({value})" for value in EXPECTED_STDOUT[name])))
    ] for name in TASK_NAMES
}
for name in EXPECTED_STDOUT:
    COUPLING_CASES[name].append((
        "executed nonprinting",
        BODIES[name].replace("Console.WriteLine(index)", "let int:discard = index")
        .replace("Console.WriteLine(counter)", "let int:discard = counter")
        + "\n" + "\n".join(f"Console.WriteLine({value})" for value in EXPECTED_STDOUT[name]),
    ))
COUPLING_CASES["Classify"].append((
    "executed unused",
    "if x < 0\n  let int:unused = 0\nelse if x == 0\n  let int:unused = 0\nelse\n  let int:unused = 0\n"
    + CLASSIFY_EXPRESSION,
))
ASSIGNING_CLASSIFY = (
    "var int:classification = 0\n"
    "if x < 0\n  set classification -1\nelse if x == 0\n  set classification 0\n"
    "else\n  set classification 1\nreturn classification"
)
# Calor accepts this constant division, and generated-C# validation rejects it (CS0020).
GENERATED_CSHARP_FAILURE = "let int:failure = 1 / 0"


def source(name, *, body=None, signature=None, effect=None, nested=False):
    """effect=None keeps the task row (`! cw`, or pure `!` for Classify); False omits the row."""
    if effect is None:
        effect = "" if name == "Classify" else "cw"
    module = "Calculator" if name == "Classify" else "Effects"
    lines = [] if effect is False else ["!" + (f" {effect}" if effect else "")]
    statements = (BODIES[name] if body is None else body).splitlines()
    if nested:
        statements = ["if true"] + ["  " + line for line in statements]
        if name == "Classify":
            statements += ["return 99"]
    lines += statements
    return f"module {module}\n  " + (signature or SIGNATURES[name]) + "\n" + "".join(
        "    " + line + "\n" for line in lines
    )


def run_control(command, env, expected, *, has_input, deadline=None, detail=None, prerequisite=False):
    image = (Path(env["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin"
             / env.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll")
    identity = f"Selected compiler: {image}"
    end = time.monotonic() + 135 if deadline is None else min(deadline, time.monotonic() + 120)
    if deadline is not None:
        remaining = end - time.monotonic()
        if remaining <= 0:
            raise RuntimeError("Control-flow replay exceeded its overall deadline.")
        env["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(min(float(env.get("CALOR_LOGIC_TIMEOUT_SECONDS", "120")), remaining))
    try:
        output = ENGINE["run"](command, HERE, end, env=env)
    except RuntimeError as error:
        output = str(error)
        if (expected or not output.startswith("Verifier command exited 1:\n")
                or not prerequisite and (ENGINE["ADVANCED_INFRASTRUCTURE"].search(output)
                    or any(code != "1" for code in re.findall(r"Verifier command exited (-?\d+)", output)))
                or prerequisite and not detail):
            raise
    else:
        if not expected:
            raise AssertionError(f"Expected a refusal, but the verifier succeeded:\n{output}")
        ENGINE["check_advanced_success"](output, identity)
    if not prerequisite:
        identities = [line for line in output.splitlines() if re.search(r"Selected\s+compiler\b", line, re.I)]
        if identities != ([identity] if has_input else []):
            raise AssertionError(f"Unexpected selected compiler identity:\n{output}")
    if detail and detail not in output:
        raise AssertionError(f"Expected {detail!r} in verifier output:\n{output}")
    return output


class ControlFlowVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    count_lock = Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real control-flow verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, deadline=None, prerequisite=False):
        with tempfile.TemporaryDirectory(prefix="calor-control-flow-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                filename = "Calculator.calr" if name == "Classify" else "Effects.calr"
                (workspace / filename).write_text(text, encoding="utf-8")
            configuration = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            configuration.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            configuration.update(env or {})
            output = run_control(
                [str(HERE / "tasks/control-flow" / TASK_NAMES[name] / "verify.sh"), str(workspace)],
                configuration, expected, has_input=text is not None, deadline=deadline,
                detail=detail, prerequisite=prerequisite)
            if expected:
                self.assertIn(f"Verification passed: {name}; native control flow", output)
                self.assertIn("11 runtime cases." if name == "Classify" else "exact stdout.", output)
            with self.count_lock:
                type(self).entry_points_executed += 1
            return output

    def test_native_implementations_formatting_and_nesting(self):
        for name in TASK_NAMES:
            for nested in (False, True):
                with self.subTest(name=name, nested=nested):
                    self.verify(name, source(name, nested=nested))
                    text = source(name, nested=nested).replace("counter", "remaining")
                    text = text.replace("Console.WriteLine(remaining)", "System.Console.WriteLine(remaining)")
                    # Doubled indentation is noncanonical (a Calor0009 warning) but keeps the same blocks.
                    self.verify(name, "// harmless formatting and names\n" + text.replace("  ", "    "))
        self.verify("Classify", source("Classify", signature="func Classify public (int:x) → int"))
        self.verify("Classify", source("Classify", body="if x > 0\n  return 1\nelse if x < 0\n  return -1\nelse\n  return 0"))
        self.verify("PrintNumbers", source("PrintNumbers", effect="cw,cr"))
        self.verify("Classify", source("Classify", body=ASSIGNING_CLASSIFY))

    def test_construct_witnesses_must_produce_behavior(self):
        for name, cases in COUPLING_CASES.items():
            for label, body in cases:
                with self.subTest(name=name, label=label):
                    self.verify(name, source(name, body=body), False, detail="Control-flow coupling failed")

    def test_missing_private_comment_only_and_stub_functions(self):
        for name in TASK_NAMES:
            with self.subTest(name=name):
                self.verify(name, source(name).replace(f"func {name} ", "func Unrelated "), False,
                            detail="Expected exactly one")
                self.verify(name, "// " + " ".join(source(name).splitlines()) + "\nmodule Empty\n", False,
                            detail="Expected exactly one")
                # Private bodies infer their effects and reject an own row.
                self.verify(name, source(name, effect=False, signature=SIGNATURES[name].replace(
                    f"func {name} ", f"func {name} private ")), False, detail="Wrong public signature")
                self.verify(name, source(name, body="return 1" if name == "Classify" else ""), False,
                            detail="Required native control flow")

    def test_wrong_scalar_signatures(self):
        for name in TASK_NAMES:
            with self.subTest(name=name):
                if name == "Classify":
                    for signature in ("func Classify (long:x) → int",
                                      "func Classify (int:y) → int",
                                      "func Classify (int:x) → long"):
                        self.verify(name, source(name, signature=signature).replace(" x ", " y ")
                                    if ":y" in signature else source(name, signature=signature), False,
                                    detail="Wrong public signature")
                else:
                    self.verify(name, source(name, signature=f"func {name} (int:unused) → void"), False,
                                detail="Wrong public signature")
                    self.verify(name, source(name, signature=f"func {name} () → int",
                                             body=BODIES[name] + "\nreturn 0"), False,
                                detail="Wrong public signature")

    def test_constructs_and_effects_must_belong_to_requested_function(self):
        for name in TASK_NAMES:
            with self.subTest(name=name):
                wrong = CLASSIFY_EXPRESSION if name == "Classify" else ""
                unrelated = source(name).splitlines()[1:]
                unrelated[0] = unrelated[0].replace(f"func {name} ", "func Unrelated ")
                # A pure `!` row declares no console write for the requested function.
                self.verify(name, source(name, body=wrong, effect="") + "\n".join(unrelated) + "\n",
                            False, detail="Required native control flow")
                self.verify(name, source(name, body="// " + " ".join(BODIES[name].splitlines())
                                         + "\n" + wrong), False, detail="Required native control flow")
                if name != "Classify":
                    # The compiler's effect check (Calor0410) rejects these console writes before the verifier.
                    undeclared = f"Calor0410 Function '{name}' uses effect 'cw' but does not declare it"
                    self.verify(name, source(name, effect="") + "\n".join(unrelated) + "\n", False,
                                detail=undeclared)
                    self.verify(name, source(name, effect="cr"), False, detail=undeclared)
        self.verify("PrintNumbers", source("PrintNumbers", body=BODIES["Countdown"]), False,
                    detail="Required native control flow")
        self.verify("Countdown", source("Countdown", body=BODIES["DoWhileDemo"]), False,
                    detail="Required native control flow")
        self.verify("DoWhileDemo", source("DoWhileDemo", body=BODIES["Countdown"]), False,
                    detail="Required native control flow")
        self.verify("Classify", source("Classify", body="if x < 0\n  return -1\nelse\n  return x == 0 ? 0 : 1"),
                    False, detail="Required native control flow")
        self.verify("Classify", source("Classify", body="if x < 0\n  return -1\nelse if x == 0\n  return 0\nreturn 1"),
                    False, detail="Required native control flow")

    def test_exact_stdout_order_extra_missing_and_off_by_one(self):
        variants = {
            "PrintNumbers": [
                BODIES["PrintNumbers"].replace("from 1 to 5", "from 0 to 5"),
                BODIES["PrintNumbers"].replace("from 1 to 5", "from 1 to 4"),
                BODIES["PrintNumbers"].replace("from 1 to 5 step 1", "from 5 to 1 step -1"),
                BODIES["PrintNumbers"].replace("Console.WriteLine(index)", "Console.WriteLine(1)"),
            ],
            "Countdown": [
                BODIES["Countdown"].replace(" = 5\n", " = 4\n"),
                BODIES["Countdown"].replace("counter > 0", "counter >= 0"),
                BODIES["Countdown"].replace("Console.WriteLine(counter)", "Console.WriteLine(6 - counter)"),
            ],
            "DoWhileDemo": [
                BODIES["DoWhileDemo"].replace(" = 0\n", " = 1\n"),
                BODIES["DoWhileDemo"].replace("counter < 3", "counter <= 3"),
                BODIES["DoWhileDemo"].replace("while counter < 3", "while false"),
            ],
        }
        for name, bodies in variants.items():
            bodies += [BODIES[name] + '\nConsole.WriteLine("extra")',
                       BODIES[name].replace("Console.WriteLine", "// Console.WriteLine")]
            for body in bodies:
                with self.subTest(name=name, body=body):
                    self.verify(name, source(name, body=body), False, detail="Wrong stdout")

    def test_signed_classification_boundaries(self):
        for value in (-2147483648, -2147483647, -100, -2, -1, 0, 1, 2, 100, 2147483646, 2147483647):
            with self.subTest(value=value):
                body = f"if x == {value}\n  return 42\n" + BODIES["Classify"]
                self.verify("Classify", source("Classify", body=body), False, detail="expected")

    def test_input_generated_compilation_runtime_and_timeouts(self):
        for name in TASK_NAMES:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, "invalid source", False, detail="Calor compilation failed")
        self.verify("PrintNumbers", source("PrintNumbers", body=BODIES["PrintNumbers"] + "\nreturn 1"), False,
                    detail="Calor0205")
        self.verify("PrintNumbers", source("PrintNumbers", body=BODIES["PrintNumbers"]
                                          + "\n" + GENERATED_CSHARP_FAILURE),
                    False, detail="Generated C# failed compilation")
        self.verify("DoWhileDemo", source("DoWhileDemo", effect="cw,throw",
                                        body=BODIES["DoWhileDemo"] + '\nthrow "deliberate runtime failure"'),
                    False, detail="deliberate runtime failure")
        for name in TASK_NAMES:
            loop = BODIES[name] + "\nwhile true\n  continue" if name != "Classify" else (
                "while true\n  continue\n" + BODIES[name])
            self.verify(name, source(name, body=loop), False,
                        env={"CALOR_LOGIC_TIMEOUT_SECONDS": "8"}, detail="Verifier timeout", prerequisite=True)
        self.verify("PrintNumbers", source("PrintNumbers",
                                          body="for index from 1 to 5 step 1\n  while true\n    Console.WriteLine(index)"),
                    False, detail="Excessive stdout")
        self.verify("Classify", source("Classify"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="Verifier timeout", prerequisite=True)

    def test_selected_root_configuration_and_no_fallback(self):
        with tempfile.TemporaryDirectory(prefix="calor-cf-selected-arm-") as temporary:
            arm = Path(temporary)
            relative = Path("src/Calor.Compiler/bin") / os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0"
            self.verify("PrintNumbers", source("PrintNumbers"), False,
                        env={"CALOR_COMPILER_ROOT": str(arm)}, detail="Selected compiler dependency missing", prerequisite=True)
            shutil.copytree(COMPILER_ROOT / relative, arm / relative)
            self.verify("DoWhileDemo", source("DoWhileDemo"), env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail=str(arm.resolve() / relative / "calor.dll"))
            self.verify("Classify", source("Classify"), False, env={
                "CALOR_COMPILER_ROOT": str(arm), "CALOR_COMPILER_CONFIGURATION": "MissingConfiguration",
            }, detail="Selected compiler dependency missing", prerequisite=True)
            (arm / relative / "calor.dll").write_bytes(b"not a compiler")
            self.verify("Countdown", source("Countdown"), False, env={"CALOR_COMPILER_ROOT": str(arm)},
                        detail="MSB3246", prerequisite=True)


def compatibility_cases():
    """Native counterparts of the archived v0.29 controls, in execution order.

    Each entry is (task, text, expected, detail, coupling label).
    """
    cases = []
    for name in TASK_NAMES:
        classify = name == "Classify"
        private = SIGNATURES[name].replace(f"func {name} ", f"func {name} private ")
        cases += [
            (name, source(name), True, None, None),
            (name, source(name, nested=True), True, None, None),
            # Private bodies infer their effects, so the native control omits the own row.
            (name, source(name, effect=False, signature=private), False, "Wrong public signature", None),
            (name, source(name, body="return 1" if classify else ""), False, "Required native control flow", None),
            (name, source(name, body=BODIES[name].replace("return -1", "return 1") if classify
                          else BODIES[name] + '\nConsole.WriteLine("extra")'), False,
             "expected" if classify else "Wrong stdout", None),
        ]
        if classify:
            cases.append((name, source(name, body="if x == -2147483648\n  return 0\n" + BODIES[name]),
                          False, "expected", None))
        else:
            # The archived control had no row to declare; a pure row is its native counterpart.
            cases.append((name, source(name, effect=""), False,
                          f"Calor0410 Function '{name}' uses effect 'cw' but does not declare it", None))
    for name, coupling in COUPLING_CASES.items():
        cases += [(name, source(name, body=body), False, "Control-flow coupling failed", label)
                  for label, body in coupling]
    cases.append(("Classify", source("Classify", body=ASSIGNING_CLASSIFY), True, None, None))
    return cases


def run_arm(test, arm, root, cases, deadline):
    def execute(case):
        name, text, expected, detail, label = case
        test.verify(name, text, expected, env={"CALOR_COMPILER_ROOT": str(root)}, detail=detail,
                    deadline=deadline)
        verdict = f"{arm} {name}: {'accepted' if expected else 'rejected'}"
        return verdict + (f"\nCoupling control: {label} {name} rejected." if label else "")

    # Two controls at a time keep all 67 inside the shared 600-second deadline; output stays in order.
    with ThreadPoolExecutor(max_workers=2) as workers:
        for offset in range(0, len(cases), 2):
            for verdict in workers.map(execute, cases[offset:offset + 2]):
                print(verdict)


def run_compatibility(old, current, deadline, old_cases):
    test = ControlFlowVerifierTests()
    before = ControlFlowVerifierTests.entry_points_executed
    current_cases = compatibility_cases()
    test.assertEqual([(name, ok, label) for name, _, ok, _, label in old_cases],
                     [(name, ok, label) for name, _, ok, _, label in current_cases])
    run_arm(test, "v0.29", old, old_cases, deadline)
    run_arm(test, "current", current, current_cases, deadline)
    archived = next(text for name, text, ok, _, _ in old_cases if name == "Classify" and ok)
    output = test.verify("Classify", archived, False, env={"CALOR_COMPILER_ROOT": str(current)},
                         detail="Calor compilation failed", deadline=deadline)
    test.assertIn("Calor0006 Legacy section marker", output)
    count = ControlFlowVerifierTests.entry_points_executed - before
    if count != 67:
        raise RuntimeError(f"Expected 67 actual old/current control-flow controls, executed {count}.")
    print(f"Compatibility passed: {count} actual old/current control-flow entry-point controls.")


if __name__ == "__main__":
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    if sys.argv[1:] in ([], ["-v"]) and ControlFlowVerifierTests.entry_points_executed != 120:
        raise SystemExit("Expected exactly 120 current control-flow entrypoints.")
