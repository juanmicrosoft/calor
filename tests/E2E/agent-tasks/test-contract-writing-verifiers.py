#!/usr/bin/env python3
"""Real contract-001..005 controls; only strings and disposable native inputs."""

from concurrent.futures import ThreadPoolExecutor
import importlib.util
import os
from pathlib import Path
import re
import sys
import tempfile
import threading
import time
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
COMPILER_ROOT = Path(os.environ.get("CALOR_COMPILER_ROOT", str(ROOT))).resolve()
spec = importlib.util.spec_from_file_location("contract_process", HERE / "lib/verify-logic.py")
ENGINE = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ENGINE)
TASKS = {
    "contract001": ("01_precondition", "SquareRoot", "int:x", "", "return x"),
    "contract002": ("02_postcondition", "Abs", "int:x", "=> result >= 0",
                    "return x < 0 ? 0 - x : x"),
    "contract003": ("03_fix_postcondition", "Abs", "int:x", "=> result >= 0",
                    "return x < 0 ? 0 - x : x"),
    "contract004": ("04_pre_and_post", "SafeDivide", "int:a, int:b", "=> result * b == a", "return a / b"),
    "contract005": ("05_loop_invariant", "SumToN", "int:n", "=> result >= 0",
                    "return (int)((long)n * (n + 1) / 2)"),
}
# Preconditions are parameter refinements (#1618): each entry maps a parameter
# to its conjuncts, which refine() joins into `int:name | (...)`.
ENTRY = {
    "contract001": {"x": ("# >= 0",)},
    "contract002": {},
    "contract003": {},
    "contract004": {"b": ("# != 0", "a % # == 0")},
    "contract005": {"n": ("# >= 0",)},
}
# The parameter that the prompt's precondition, or a narrowing control, refines.
SUBJECT = {"contract001": "x", "contract002": "x", "contract003": "x", "contract004": "b", "contract005": "n"}
ALTERNATIVES = {
    "contract001": "let int:identity = x\nreturn identity",
    "contract002": "if x < 0\n  return 0 - x\nreturn x",
    "contract003": "if x < 0\n  return 0 - x\nreturn x",
    "contract004": "let int:quotient = a / b\nreturn quotient",
    "contract005": "let long:wide = n\nlet long:sum = (wide * wide + wide) / 2\nreturn (int)sum",
}
FACTORED_SUM = "if n % 2 == 0\n  return n / 2 * (n + 1)\nreturn n * ((n + 1) / 2)"
NAIVE_SUM = "return n * (n + 1) / 2"
STRONG_SUM_POST = "=> result >= 0\n=> result >= n"
# Equivalent spellings: (refinement conjuncts on SUBJECT, postconditions).
EQUIVALENT = {
    "contract001": (("# > -1",), "=> result == x"),
    "contract002": ((), "=> !(result < 0)"),
    "contract003": ((), "=> result > -1"),
    "contract004": (("0 != # && 0 == a % #",), "=> a == b * result"),
    "contract005": (("# > -1",), "=> !(result < 0)"),
}
WEAK = {
    "contract001": (("# >= -1",), ""),
    "contract002": ((), "=> result >= -1"),
    "contract003": ((), "=> result >= -1"),
    "contract004": (("# != 0",), "=> result * b == a"),
    "contract005": (("# >= 0",), "=> result >= -1"),
}
INPUTS = [-2147483648, -2147483647, -1073741824, -46340, -100, -7, -3, -2, -1,
          0, 1, 2, 3, 7, 100, 46340, 1073741823, 2147483646, 2147483647]
COUNTS = {
    "contract001": sum(x >= 0 for x in INPUTS),
    "contract002": len(INPUTS) - 1,
    "contract003": len(INPUTS) - 1,
    "contract004": sum(b != 0 and a % b == 0 and -2147483648 <= a // b <= 2147483647
                       for a in INPUTS for b in INPUTS),
    "contract005": 65536,
}
WRONG_RETURN = {
    "contract001": "SquareRoot(0) returned 1; expected 0.",
    "contract002": "Abs(-2147483647) returned 1; expected 2147483647.",
    "contract003": "Abs(-2147483647) returned 1; expected 2147483647.",
    "contract004": "Postcondition failed:",
    "contract005": "Required native Gauss formula missing",
}
SUM_OVERFLOW = {
    "checked": "System.OverflowException:",
    "unchecked": "Gauss contract-disabled baseline: SumToN(46341) returned -1073716337; expected 1073767311.",
}


def refine(parameters, parameter, conjuncts):
    if not conjuncts:
        return parameters
    refined, count = re.subn(rf":{parameter}(?=,|$)", f":{parameter} | ({' && '.join(conjuncts)})", parameters)
    if count != 1:
        raise ValueError(f"Cannot refine {parameter} in {parameters}.")
    return refined


def entry_map(profile, entry):
    """A tuple replaces the SUBJECT conjuncts; a dict replaces whole parameters."""
    if entry is None:
        return ENTRY[profile]
    if isinstance(entry, dict):
        return entry
    return {**ENTRY[profile], SUBJECT[profile]: entry}


def declaration(profile, *, entry=None, visibility="", parameters=None, output="int", name=None):
    _, function, original, _, _ = TASKS[profile]
    refined = parameters or original
    for parameter, conjuncts in entry_map(profile, entry).items():
        refined = refine(refined, parameter, conjuncts)
    return f"func {name or function}{' ' + visibility if visibility else ''} ({refined}) → {output}"


def block(row, contracts, body):
    # Public boundaries need their own effect row; private bodies infer it and reject one.
    lines = ([row] if row else []) + contracts.splitlines() + body.splitlines()
    return "".join("    " + line + "\n" for line in lines)


def postconditions(profile, *extra):
    return "\n".join(line for line in (TASKS[profile][3], *extra) if line)


def source(profile, *, body=None, contracts=None, signature=None, entry=None, overflow=None, effects="!", namespace=""):
    _, _, _, required, original = TASKS[profile]
    name = "BuggyContracts" if profile == "contract003" else "Calculator"
    module = name + (f" {namespace}" if namespace else "") + (f" overflow {overflow}" if overflow else "")
    return f"module {module}\n  {signature or declaration(profile, entry=entry)}\n" + block(
        effects, required if contracts is None else contracts, original if body is None else body)


def inline_source(profile, *, narrowed=False):
    """Total or duplicated refinement aliases of the prompt's entry domain."""
    if profile == "contract004":
        entry = {"b": ("# != 0", "# != 0 && a % # == 0")}
        if narrowed:
            entry = {"a": ("# > 0",), **entry}
    elif narrowed:
        entry = ("# > 0",)
    else:
        entry = ("0 <= #",) if profile in ("contract001", "contract005") else ("# >= -2147483648",)
    return source(profile, entry=entry)


def sum_decoy(*, gate="postcondition"):
    """Formula feeding only a gate. Refinements stay enforced when contracts are off."""
    call = "let int:check = 1 / unused" if gate == "division" else "RequirePositive(unused)"
    text = source("contract005", body="let int:unused = (int)((long)n * (n + 1) / 2)\n"
                  + "if n > 0\n  " + call + "\nreturn Compute(n)")
    text += "  func Compute private (int:n) → int\n    " + TASKS["contract005"][4] + "\n"
    if gate == "refinement":
        return text + "  func RequirePositive private (int:value | (# > 0)) → int\n    return 0\n"
    return text + "  func RequirePositive private (int:value) → int\n    => value > 0\n    return 0\n"


def sum_loop_decoy(*, widened=True):
    formula = "(int)((long)n * (n + 1) / 2)" if widened else "n * (n + 1) / 2"
    text = source("contract005", body=f"let int:unused = {formula}\n"
                  "if n > 0\n  let int:checkedValue = CheckPositive(unused)\n"
                  "var int:sum = 0\nfor i from 0 to n step 1\n  set sum sum + i\nreturn sum")
    return text + "  func CheckPositive (int:value) → int\n    !\n    => result > 0\n    return value\n"


class ContractWritingVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    lock = threading.Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real contract-writing verify.sh controls.")

    def verify(self, profile, text, expected=True, *, env=None, detail=None, deadline=None):
        if not expected and not detail:
            raise AssertionError(f"Missing expected refusal reason for {profile}.")
        with tempfile.TemporaryDirectory(prefix="calor-contract-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                filename = "BuggyContracts.calr" if profile == "contract003" else "Calculator.calr"
                (workspace / filename).write_text(text, encoding="utf-8")
            configuration = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            configuration.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            configuration.update(env or {})
            end = time.monotonic() + 135
            if deadline is not None:
                end = min(deadline, time.monotonic() + 120)
                configuration["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(end - time.monotonic())
            command = [str(HERE / "tasks/contract-writing" / TASKS[profile][0] / "verify.sh"), str(workspace)]
            preflight = detail in ("Verifier timeout", "Selected compiler dependency missing", "Input missing")
            try:
                output = ENGINE.run(command, HERE, end, env=configuration)
                passed = True
            except RuntimeError as error:
                output = str(error)
                if (not output.startswith("Verifier command exited 1:\n")
                        or any(code != "1" for code in re.findall(r"Verifier command exited (-?\d+)", output))
                        or not preflight and ENGINE.ADVANCED_INFRASTRUCTURE.search(output)):
                    raise
                passed = False
            self.assertEqual(passed, expected, output)
            if not preflight:
                identity = "Selected compiler: " + str(Path(configuration["CALOR_COMPILER_ROOT"]).resolve()
                    / "src/Calor.Compiler/bin" / configuration.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll")
                self.assertEqual([line for line in output.splitlines() if re.search(r"Selected\s+compiler\b", line, re.I)],
                                 [identity], output)
            if expected:
                ENGINE.check_advanced_success(output, identity)
                self.assertIn(f"Verification passed: {TASKS[profile][1]}; contract-writing predicates and "
                              f"{COUNTS[profile]} runtime cases;", output)
                self.assertIn("Limits:", output)
            if detail:
                self.assertIn(detail, output)
            with self.lock:
                type(self).entry_points_executed += 1
            return output

    def test_positive_native_alternatives_equivalence_and_aliases(self):
        for profile in TASKS:
            self.verify(profile, source(profile))
            _, _, parameters, _, _ = TASKS[profile]
            entry, post = EQUIVALENT[profile]
            self.verify(profile, source(profile, body=ALTERNATIVES[profile], contracts=post, namespace="Tasks.Math", signature=declaration(
                profile, entry=entry, parameters=parameters.replace("int", "System.Int32"), output="System.Int32")))
            self.verify(profile, source(profile, entry=ENTRY[profile].get(SUBJECT[profile], ()) + ("true",),
                                        contracts=postconditions(profile, "=> true"))
                        + "  func Other () → int\n    !\n    => result == 7\n    return 7\n")
            self.verify(profile, inline_source(profile))
        original = (HERE / "fixtures/buggy-contracts/BuggyContracts.calr").read_text(encoding="utf-8")
        self.verify("contract003", original, False, detail="Writing postconditions exclude a required output")
        self.verify("contract003", original.replace("(result > 0)", "(result >= 0)"))

    def test_missing_weak_foreign_and_vacuous_contracts(self):
        for profile in TASKS:
            missing = ("Missing/wrong writing preconditions" if ENTRY[profile] else "Missing/weakened writing postconditions")
            self.verify(profile, source(profile, entry=(), contracts=""), False, detail=missing)
            entry, post = WEAK[profile]
            self.verify(profile, source(profile, entry=entry, contracts=post), False, detail=weak_reason(profile))
            self.verify(profile, source(profile, entry=("false",), contracts="=> false"), False,
                        detail="Missing/wrong writing preconditions")
            unrelated = "  " + declaration(profile, name="Decoy") + "\n" + block(
                "!", TASKS[profile][3], TASKS[profile][4])
            self.verify(profile, source(profile, entry=(), contracts="") + unrelated, False, detail=missing)
            required = " ".join([f"{parameter} | ({' && '.join(conjuncts)})"
                                 for parameter, conjuncts in ENTRY[profile].items()]
                                + TASKS[profile][3].splitlines())
            self.verify(profile, source(profile, entry=(), contracts="// " + required), False, detail=missing)
            self.verify(profile, source(profile, contracts=postconditions(profile, "=> result > 0")), False,
                        detail="Writing postconditions exclude a required output")
        self.verify("contract004", source("contract004", contracts=""),
                    False, detail="Missing/weakened writing postconditions")
        self.verify("contract004", source("contract004", entry=("a % # == 0",)), False,
                    detail="Missing/wrong writing preconditions")
        # The divisibility conjunct runs before the zero guard, so b == 0 divides by zero.
        self.verify("contract004", source("contract004", entry=("a % # == 0", "# != 0")),
                    False, detail="DivideByZeroException")

    def test_no_optional_contract_domain_laundering(self):
        for profile in TASKS:
            parameter = "a" if profile == "contract004" else SUBJECT[profile]
            for predicate in ("# != 17", "# > 0"):
                narrowed = dict(ENTRY[profile])
                narrowed[parameter] = narrowed.get(parameter, ()) + (predicate,)
                self.verify(profile, source(profile, entry=narrowed),
                            False, detail="Missing/wrong writing preconditions")
            self.verify(profile, inline_source(profile, narrowed=True), False,
                        detail="Missing/wrong writing preconditions")
        self.verify("contract002", source("contract002", contracts="=> result >= 0\n=> result != 17"),
                    False, detail="Writing postconditions exclude a required output")
        for profile in TASKS:
            self.verify(profile, source(profile, contracts=postconditions(profile, "=> result == result % 0")),
                        False, detail="arithmetic")
            self.verify(profile, source(profile, contracts=postconditions(
                profile, "=> result == System.Math.Abs(result)")), False,
                detail="Contract-writing proof does not support ExpressionCallNode")

    def test_signatures_missing_files_stubs_and_decoys(self):
        for profile in TASKS:
            self.verify(profile, None, False, detail="Input missing")
            self.verify(profile, source(profile).replace(f"func {TASKS[profile][1]} ", "func Other "),
                        False, detail="Expected exactly one")
            parameters = TASKS[profile][2]
            for declared, row, body in (
                (declaration(profile, visibility="private"), "", None),
                (declaration(profile, parameters=parameters.replace("int:", "long:", 1)), "!", "return 1"),
                (declaration(profile, output="long"), "!", None),
            ):
                self.verify(profile, source(profile, signature=declared, effects=row, body=body), False,
                            detail=f"Wrong public signature for {TASKS[profile][1]}.")
            self.verify(profile, source(profile, body=""), False,
                        detail="(CS0161)" if profile == "contract001" else "(CS0165)")
            self.verify(profile, source(profile, body="return 1"), False, detail=WRONG_RETURN[profile])
        self.verify("contract003", source("contract003", contracts="=> result > 0\n// result >= 0"),
                    False, detail="Writing postconditions exclude a required output")
        self.verify("contract001", source("contract001", body="return System.Math.Sqrt(x)"), False, detail="(CS0266)")

    def test_signed_boundary_behavior_and_overflow_limits(self):
        for profile in TASKS:
            for overflow in ("checked", "unchecked"):
                self.verify(profile, source(profile, overflow=overflow))
        for profile in ("contract002", "contract003"):
            for body in ("return x", "return 0 - x"):
                self.verify(profile, source(profile, body=body), False, detail="Postcondition failed:")
            self.verify(profile, source(profile, body="if x == 2147483647\n  return 1\nreturn x < 0 ? 0 - x : x"),
                        False, detail="Abs(2147483647) returned 1; expected 2147483647.")
        self.verify("contract004", source("contract004", body="return b / a"), False, detail="Postcondition failed:")
        self.verify("contract004", source("contract004",
                    body="if b < 0\n  return 0\nreturn a / b"), False, detail="Postcondition failed:")
        self.verify("contract005", source("contract005", body="return n * n / 2"), False,
                    detail="Required native Gauss formula missing")
        self.verify("contract005", source("contract005",
                    body="if n == 46340\n  return 1\nreturn n * (n + 1) / 2"), False,
                    detail="SumToN(46340) returned 1; expected 1073720970.")
        self.verify("contract005", source("contract005", entry=("# >= 0", "# <= 46340")),
                    False, detail="Missing/wrong writing preconditions")
        self.verify("contract005", source("contract005", entry=("# >= 0", "# <= 65535")),
                    False, detail="Missing/wrong writing preconditions")
        loop = "var int:sum = 0\nfor i from 0 to n step 1\n  set sum sum + i\nreturn sum"
        self.verify("contract005", source("contract005", body=loop), False, detail="Required native Gauss formula")
        self.verify("contract005", source("contract005",
                    body="let int:unused = (int)((long)n * (n + 1) / 2)\nreturn Compute(n)")
                    + "  func Compute private (int:n) → int\n    " + TASKS["contract005"][4] + "\n",
                    False, detail="Gauss coupling failed")

    def test_all_representable_sums_widening_factoring_and_overflow_rejection(self):
        for body in (TASKS["contract005"][4], ALTERNATIVES["contract005"], FACTORED_SUM,
                     "return (int)(n * ((long)n + 1) / 2L)",
                     "return (int)(((long)n * n + n) / 2)"):
            for overflow in ("checked", "unchecked"):
                self.verify("contract005", source("contract005", body=body, overflow=overflow))
        for overflow in ("checked", "unchecked"):
            self.verify("contract005", source("contract005", body=NAIVE_SUM, overflow=overflow),
                        False, detail=SUM_OVERFLOW[overflow])
        # Corrupt only the formerly omitted interval: all lower inputs stay correct.
        for boundary, expected in ((46341, 1073767311), (50000, 1250025000), (65535, 2147450880)):
            self.assertEqual(sum(range(boundary + 1)), expected)
            self.verify("contract005", source("contract005",
                        body=f"if n == {boundary}\n  return 1\n" + TASKS["contract005"][4]),
                        False, detail=f"SumToN({boundary}) returned 1; expected {expected}")

    def test_gauss_output_coupling_preserves_strong_contracts_and_rejects_errors(self):
        for post in (STRONG_SUM_POST,
                     postconditions("contract005", "=> n == 0 || result > 0"),
                     postconditions("contract005", "=> result <= 2147450880")):
            self.verify("contract005", source("contract005", contracts=post))
        self.verify("contract005", sum_decoy(), False, detail="Gauss coupling failed")
        for gate in ("division", "refinement"):
            self.verify("contract005", sum_decoy(gate=gate), False, detail="Gauss counterfactual runtime failed")
        self.verify("contract005", sum_loop_decoy(), False, detail="Gauss coupling failed")
        self.verify("contract005", sum_loop_decoy(widened=False), False, detail="System.OverflowException:")
        self.verify("contract005", source("contract005", body="if n == 46341\n  return 0\n" + NAIVE_SUM),
                    False, detail="SumToN(46341) returned 0; expected 1073767311")

    def test_failure_deadline_selection_and_original_profiles(self):
        self.verify("contract001", "invalid source", False, detail="Calor compilation failed")
        self.verify("contract001", source("contract001", effects="! throw",
                                          body='throw "contract runtime failure"'),
                    False, detail="contract runtime failure")
        self.verify("contract001", source("contract001", body="while true\n  continue\nreturn x"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "10"}, detail="Verifier timeout")
        self.verify("contract001", source("contract001"), False,
                    env={"CALOR_LOGIC_TIMEOUT_SECONDS": "0.001"}, detail="Verifier timeout")
        with tempfile.TemporaryDirectory(prefix="calor-contract-missing-arm-") as arm:
            self.verify("contract001", source("contract001"), False,
                        env={"CALOR_COMPILER_ROOT": arm}, detail="Selected compiler dependency missing")
        specification = importlib.util.spec_from_file_location("logic_controls", HERE / "test-logic-verifiers.py")
        logic = importlib.util.module_from_spec(specification)
        specification.loader.exec_module(logic)
        test = logic.LogicVerifierTests()
        for name in logic.TASK_NAMES:
            test.verify(name, logic.source(name))
            test.verify(name, logic.source(name, contracts=""), False, detail="Missing/weakened postconditions",
                        rejection=logic.native_rejection(name, "post"))
        print(f"Executed {logic.LogicVerifierTests.entry_points_executed} preserved mandatory logic controls.")


def weak_reason(profile):
    return ("Missing/wrong writing preconditions" if profile in ("contract001", "contract004")
            else "Missing/weakened writing postconditions")


def compatibility_cases(profile):
    _, _, parameters, _, _ = TASKS[profile]
    equivalent, post = EQUIVALENT[profile]
    weak, weak_post = WEAK[profile]
    controls = [
        (source(profile), True, None),
        (source(profile, body=ALTERNATIVES[profile], contracts=post, namespace="Tasks.Math",
                signature=declaration(profile, entry=equivalent, parameters=parameters.replace("int", "System.Int32"),
                                      output="System.Int32")), True, None),
        (inline_source(profile), True, None),
        (inline_source(profile, narrowed=True), False, "Missing/wrong writing preconditions"),
        (source(profile, entry=weak, contracts=weak_post), False, weak_reason(profile)),
        (source(profile, entry=("false",), contracts="=> false"), False, "Missing/wrong writing preconditions"),
        (source(profile, body="return 1"), False, WRONG_RETURN[profile]),
        (source(profile, contracts=postconditions(profile, "=> result > 0")), False, "Writing postconditions exclude a required output"),
    ]
    if profile == "contract005":
        controls.extend([
            (source(profile, body=FACTORED_SUM), True, None),
            (source(profile, contracts=STRONG_SUM_POST), True, None),
            (source(profile, body=NAIVE_SUM, overflow="checked"), False, SUM_OVERFLOW["checked"]),
            (source(profile, body=NAIVE_SUM, overflow="unchecked"), False, SUM_OVERFLOW["unchecked"]),
            (sum_decoy(), False, "Gauss coupling failed"),
            (sum_decoy(gate="division"), False, "Gauss counterfactual runtime failed"),
            (sum_loop_decoy(), False, "Gauss coupling failed"),
            (source(profile, body="if n == 46341\n  return 0\n" + NAIVE_SUM), False,
             "SumToN(46341) returned 0; expected 1073767311"),
        ])
    return controls


def run_compatibility(old, current, deadline, archived):
    test = ContractWritingVerifierTests()
    before = test.entry_points_executed
    active = [(p, t, ok, reason) for p in TASKS for t, ok, reason in compatibility_cases(p)]
    if len(active) != 48 or [(p, ok) for p, _, ok, _ in active] != [(p, ok) for p, _, ok, _ in archived]:
        raise RuntimeError("Contract-writing replay changed the original profile/verdict sequence.")
    old_cases = [(p, text, ok, reason if reason not in (None, "writing") else active[index][3])
                 for index, (p, text, ok, reason) in enumerate(archived)]
    for label, root, controls in (("v0.29", old, old_cases), ("current", current, active)):
        def execute(control):
            profile, text, expected, detail = control
            test.verify(profile, text, expected, detail=detail, env={"CALOR_COMPILER_ROOT": str(root)}, deadline=deadline)
            return f"{label} {profile}: {'passed' if expected else 'rejected'}"
        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, controls):
                print(verdict, flush=True)
    test.verify("contract001", archived[0][1], False, detail="Calor0006 Legacy section marker",
                env={"CALOR_COMPILER_ROOT": str(current)}, deadline=deadline)
    if test.entry_points_executed - before != 97:
        raise RuntimeError("Expected 97 real old/current contract-writing controls.")
    print("Compatibility passed: 97 actual old/current contract-writing entry-point controls.")


if __name__ == "__main__":
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    if sys.argv[1:] in ([], ["-v"]) and ContractWritingVerifierTests.entry_points_executed != 171:
        raise SystemExit("Expected 171 real current contract-writing entrypoints.")
