#!/usr/bin/env python3
"""Six collection prerequisites: real entrypoints, disposable inputs, no agents."""

import importlib.util
import os
from concurrent.futures import ThreadPoolExecutor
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
TASKS = {
    "SumList": "01_list_creation", "CreateScores": "02_dictionary_creation",
    "UniqueCount": "03_hashset_creation", "BuildCollection": "04_push_put_operations",
    "HasValue": "05_contains_check", "GetListLength": "06_collection_count",
}
BODIES = {
    "SumList": "let List<int>:items = new List<int>()\nitems.Add(10)\nitems.Add(20)\nitems.Add(30)\n"
               "var int:sum = 0\neach item in items\n  set sum sum + item\nreturn sum",
    "CreateScores": 'let Dictionary<string, int>:scores = new Dictionary<string, int>()\nset scores["Alice"] 95\n'
                    'set scores["Bob"] 87\nset scores["Carol"] 92\nreturn scores.Count',
    "UniqueCount": "let HashSet<int>:items = new HashSet<int>()\n" + "".join(f"items.Add({value})\n" for value in [1, 2, 2, 3, 3, 3])
                   + "return items.Count",
    "BuildCollection": 'let List<int>:items = new List<int>()\nitems.Add(1)\nitems.Add(2)\n'
                       'let Dictionary<int, string>:words = new Dictionary<int, string>()\n'
                       'set words[1] "one"\nset words[2] "two"\nset words[3] "three"\n'
                       'return items.Count + words.Count',
    "HasValue": "let List<int>:items = new List<int>(System.Linq.Enumerable.Select("
                "System.Linq.Enumerable.Range(1, 3), (int:x) ! => x * 10))\nreturn items.Contains(value)",
    "GetListLength": "let List<int>:items = new List<int>()\nfor i from 1 to n step 1\n  items.Add(i)\nreturn items.Count",
}
COUNTS = {"HasValue": (21, 21), "GetListLength": (11, 11), "BuildCollection": (1, 2)}
PARAMETERS = {"HasValue": "int:value", "GetListLength": "int:n"}
# Preconditions are parameter refinements (#1618) on the single parameter.
ENTRY = {"GetListLength": "# >= 0"}
RETURNS = {"HasValue": "bool"}
EXPECTED = {"SumList": "60", "CreateScores": "3", "UniqueCount": "3", "BuildCollection": "5",
            "HasValue": "value == 10 || value == 20 || value == 30", "GetListLength": "n"}


def load(name, filename):
    specification = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(specification)
    specification.loader.exec_module(module)
    return module


def header(name, entry=None, *, visibility="public", parameters=None, returns=None):
    parameter = PARAMETERS.get(name, "") if parameters is None else parameters
    predicate = ENTRY.get(name) if entry is None else entry
    if predicate:
        parameter += f" | ({predicate})"
    return f"func {name} {visibility} ({parameter}) → {RETURNS.get(name, 'int') if returns is None else returns}"


def source(name, *, body=None, contracts="", signature=None, extra="", module="Collections Collections",
           effects="! alloc,mut"):
    # Public boundaries need their own effect row; private bodies infer it and reject one.
    lines = ([effects] if effects else []) + contracts.splitlines()
    lines += (BODIES[name] if body is None else body).splitlines()
    return f"module {module}\n  " + (signature or header(name)) + "\n" + "".join(
        "    " + line + "\n" for line in lines) + extra


def alternative(name):
    """Collection initializers, Add, indexers, while loops, helper returns and same-object aliases."""
    body = BODIES[name]
    if name == "HasValue":
        body = ("let List<int>:items = new List<int>() { 10, 20, 30 }\nlet List<int>:alias = items\n"
                "return Has(alias, value)")
        return source(name, body=body, extra="  func Has private (List<int>:xs, int:x) → bool\n"
                      "    return xs.Contains(x)\n")
    for target in ("scores", "words"):
        body = re.sub(rf"set {target}\[(.+?)\] (.+)", rf"{target}.Add(\1, \2)", body)
    if name == "UniqueCount":
        body = body.replace("return items.Count", "let int:count = items.Count\nreturn count")
    if name == "GetListLength":
        body = body.replace("for i from 1 to n step 1\n  items.Add(i)",
                            "var int:i = 1\nwhile i <= n\n  items.Add(i)\n  set i i + 1")
    if name == "SumList":
        body = body.replace("each item in items\n  set sum sum + item",
                            "var int:i = 0\nwhile i < items.Count\n  set sum sum + items[i]\n  set i i + 1")
    return source(name, body=body)


def shared_cases(name):
    original = BODIES[name]
    prefix, returned = original.rsplit("return ", 1)
    dead = prefix + ("" if name == "SumList" else f"let {RETURNS.get(name, 'int')}:unused = {returned}\n")
    wrong = {
        "SumList": original.replace("items.Add(30)", "items.Add(31)").replace("return sum", "return sum - 1"),
        "CreateScores": original.replace('["Bob"] 87', '["Bob"] 88'),
        "UniqueCount": original.replace("items.Add(2)\n", "", 1),
        "BuildCollection": original.replace('[3] "three"', '[3] "wrong"'),
        "HasValue": original.replace("x * 10", "x * 10 + 1").replace(
            "return items.Contains(value)", "return " + EXPECTED[name]),
        "GetListLength": original.replace("items.Add(i)", "items.Add(n)"),
    }
    result = [
        (source(name), True, None),
        (alternative(name), True, None),
        (source(name, module="Collections", signature=header(name).replace("int", "System.Int32")
                .replace("bool", "System.Boolean")), True, None),
        (source(name, body=dead + "return " + EXPECTED[name]), False, "coupling"),
        (source(name, body=wrong[name]), False, "provenance"),
        (source(name, signature=header(name, visibility="private"), effects=None),
         False, "Wrong public signature"),
        (source(name, body="return " + EXPECTED[name]), False, "provenance"),
    ]
    if name == "GetListLength":
        result += [(source(name, signature=header(name, predicate)), False, "writing preconditions")
                   for predicate in ("", "# >= 0 && # <= 257", "# > 0")]
        result.append((source(name, signature=header(name, "0 <= #")), True, None))
    elif name == "HasValue":
        result.append((source(name, signature=header(name, "# >= 0")), False, "writing preconditions"))
        result.append((source(name, body=BODIES["SumList"].split("var int:sum")[0] + "return items.Contains(value)"),
                       True, None))
        for count in (1, 2):
            body = original.replace("Range(1, 3)", f"Range(1, {count})").replace(
                "return items.Contains(value)",
                "".join(f"items.Add({value})\n" for value in (10, 20, 30)[count:]) + "return items.Contains(value)")
            result.append((source(name, body=body), True, None))
    else:
        # No parameter can carry a refinement; exclude the required result instead.
        result.append((source(name, contracts=f"=> result != {EXPECTED[name]}"), False,
                       "Writing postconditions exclude a required output"))
    return result


ENGINE = load("collection_process", "lib/verify-logic.py")


class CollectionVerifierTests(unittest.TestCase):
    entry_points_executed = 0
    lock = threading.Lock()

    @classmethod
    def tearDownClass(cls):
        print(f"Executed {cls.entry_points_executed} real collection verify.sh controls.")

    def verify(self, name, text, expected=True, *, env=None, detail=None, overall_deadline=None, prerequisite=False):
        with tempfile.TemporaryDirectory(prefix="calor-collection-control-") as temporary:
            workspace = Path(temporary)
            if text is not None:
                (workspace / "Collections.calr").write_text(text, encoding="utf-8")
            environment = dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT))
            environment.pop("CALOR_LOGIC_TIMEOUT_SECONDS", None)
            environment.update(env or {})
            deadline = time.monotonic() + min(120, float(environment.get("CALOR_LOGIC_TIMEOUT_SECONDS", "120"))) + 2
            if overall_deadline is not None:
                deadline = min(time.monotonic() + 120, overall_deadline)
                environment["CALOR_LOGIC_TIMEOUT_SECONDS"] = str(deadline - time.monotonic())
            command = [str(HERE / "tasks/collections" / TASKS[name] / "verify.sh"), str(workspace)]
            try:
                output = ENGINE.run(command, HERE, deadline, env=environment)
                passed = True
            except RuntimeError as error:
                output = str(error)
                if (not output.startswith("Verifier command exited 1:\n")
                        or any(code != "1" for code in re.findall(r"Verifier command exited (-?\d+)", output))
                        or not prerequisite and ENGINE.ADVANCED_INFRASTRUCTURE.search(output)):
                    raise
                passed = False
            self.assertEqual(passed, expected, output)
            image = (Path(environment["CALOR_COMPILER_ROOT"]).resolve() / "src/Calor.Compiler/bin"
                     / environment.get("CALOR_COMPILER_CONFIGURATION", "Debug") / "net10.0/calor.dll")
            identity = f"Selected compiler: {image}"
            if not prerequisite and text is not None:
                self.assertEqual([line for line in output.splitlines() if re.search(r"Selected\s+compiler\b", line, re.I)],
                                 [identity], output)
            if expected:
                ENGINE.check_advanced_success(output, identity)
                runtime, coupling = COUNTS.get(name, (1, 1))
                self.assertIn(f"Verification passed: {name}; native/CLR signature; {runtime} runtime cases; "
                              f"{coupling} successful identity-specific output counterfactuals.", output)
                self.assertIn("not a universal body proof", output)
            if detail:
                self.assertIn(detail, output)
            with self.lock:
                type(self).entry_points_executed += 1
            return output

    def test_shared_actual_controls(self):
        for name in TASKS:
            for text, expected, detail in shared_cases(name):
                with self.subTest(name=name, expected=expected, detail=detail):
                    self.verify(name, text, expected, detail=detail)

    def test_exact_states_sequences_and_dead_decoys(self):
        negatives = {
            "SumList": [
                BODIES["SumList"].replace("new List<int>()", "new List<int>(System.Linq.Enumerable.Repeat(10, 1))")
                    .replace("items.Add(10)\n", ""),
                BODIES["SumList"].replace("set sum sum + item", "set sum sum + 20"),
                BODIES["SumList"].replace("each item in items", "for item from 10 to 30 step 10"),
                BODIES["SumList"].replace("items.Add(20)", "items.Add(10)").replace("return sum", "return sum + 10"),
            ],
            "CreateScores": [
                BODIES["CreateScores"].replace('"Carol"', '"Charlie"'),
                BODIES["CreateScores"].replace('["Alice"] 95', '["Alice"] 0'),
                BODIES["CreateScores"].replace("return scores.Count", "return 1 + 2"),
                BODIES["CreateScores"].replace("return scores.Count",
                    "let Dictionary<string, int>:other = new Dictionary<string, int>(scores)\nreturn other.Count"),
            ],
            "UniqueCount": [
                BODIES["UniqueCount"].replace("items.Add(3)\n", "", 1),
                BODIES["UniqueCount"].replace("items.Add(1)\nitems.Add(2)\n", "items.Add(2)\nitems.Add(1)\n", 1),
                "let HashSet<int>:items = new HashSet<int>(System.Linq.Enumerable.Range(1, 3))\nreturn items.Count",
                BODIES["UniqueCount"].replace("return items.Count", "return 1 + 2"),
            ],
            "BuildCollection": [
                BODIES["BuildCollection"].replace("return items.Count + words.Count", "return items.Count + 3"),
                BODIES["BuildCollection"].replace("return items.Count + words.Count", "return 2 + words.Count"),
                BODIES["BuildCollection"].replace("items.Add(2)", "items.Add(1)"),
                BODIES["BuildCollection"].replace('[2] "two"', '[2] "one"'),
            ],
            "HasValue": [
                (BODIES["SumList"].split("var int:sum")[0] + "return items.Contains(value)").replace(
                    "items.Add(20)", "set items[0] 11\nitems.Add(20)\nset items[0] 10"),
                BODIES["HasValue"].replace("return items.Contains(value)",
                    "let bool:unused = items.Contains(value)\nreturn " + EXPECTED["HasValue"]),
                BODIES["HasValue"].replace("return items.Contains(value)",
                    "let List<int>:other = new List<int>(items)\nreturn " + EXPECTED["HasValue"]),
                BODIES["HasValue"].replace("return items.Contains(value)",
                    "if value == -2147483648\n  return true\nreturn items.Contains(value)"),
            ],
            "GetListLength": [
                BODIES["GetListLength"].replace("items.Add(i)", "items.Add(1)"),
                "let List<int>:items = new List<int>()\nfor i from 1 to n step 1\n  let int:unused = i\nreturn n",
                BODIES["GetListLength"].replace("items.Add(i)", "items.Add(i + 1)"),
                BODIES["GetListLength"].replace("return items.Count", "return n"),
            ],
        }
        provenance = "Collection provenance failed"
        coupling = "Collection output coupling failed"
        reasons = {
            "SumList": (provenance, coupling, provenance, provenance),
            "HasValue": (provenance, coupling, provenance, "HasValue(-2147483648) returned True; expected False"),
        }
        for name, bodies in negatives.items():
            for body, reason in zip(bodies, reasons.get(name, (provenance,) * len(bodies)), strict=True):
                with self.subTest(name=name, body=body):
                    self.verify(name, source(name, body=body), False, detail=reason)

    def test_signatures_optional_guards_failures_and_mapping(self):
        for name in TASKS:
            self.verify(name, None, False, detail="Input missing")
            self.verify(name, source(name).replace(f"func {name} ", "func Decoy "), False, detail="Expected exactly one")
            self.verify(name, source(name, contracts="=> false"), False, detail="postconditions exclude")
        self.verify("HasValue", source("HasValue", signature=header("HasValue", parameters="long:value"),
                                       body="return false"), False, detail="Wrong public signature")
        self.verify("GetListLength", source("GetListLength", signature=header("GetListLength", returns="long")), False,
                    detail="Wrong public signature")
        self.verify("GetListLength", source("GetListLength", signature=header("GetListLength", "# >= 0 && # <= 2147483646")),
                    False, detail="writing preconditions")
        self.verify("HasValue", source("HasValue", signature=header("HasValue", "# != 2147483647")), False,
                    detail="writing preconditions")
        self.verify("GetListLength", source("GetListLength", contracts="=> result == n"))
        self.verify("HasValue", source("HasValue", contracts="=> result == (" + EXPECTED["HasValue"] + ")"))
        self.verify("SumList", source("SumList", contracts="=> result == 60"))
        self.verify("HasValue", source("HasValue", signature=header("HasValue", "# + 1 == # + 1")), False, detail="undefined")
        self.verify("HasValue", source("HasValue", contracts="=> 0 / (value - value) == 0"), False, detail="undefined")
        self.verify("SumList", source("SumList", body="return unknown"), False, detail="Calor compilation failed")
        self.verify("GetListLength", source("GetListLength", body="while true\n  let int:unused = 1\nreturn 0"),
                    False, env={"CALOR_LOGIC_TIMEOUT_SECONDS": "4"}, detail="Verifier timeout", prerequisite=True)

    def test_native_helpers_aliases_and_successful_counterfactual_oracles(self):
        empty = "let List<int>:items = new List<int>()"
        extra = "  func Empty private () → List<int>\n    return new List<int>()\n"
        self.verify("SumList", source("SumList", body=BODIES["SumList"].replace(
            empty, "let List<int>:items = Empty()"), extra=extra))
        for name in ("SumList", "GetListLength"):
            body = BODIES[name].replace(empty, empty + "\nlet List<int>:alias = items").replace(
                "items.Add(", "alias.Add(").replace("items.Count", "alias.Count")
            self.verify(name, source(name, body=body))
        factory = "let List<int>:items = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Range(0, 0))"
        self.verify("SumList", source("SumList", body=BODIES["SumList"].replace(empty, factory)))
        has_factory = ("let List<int>:items = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select("
                       "System.Linq.Enumerable.Range(1, 3), (int:x) ! => x * 10))\nreturn items.Contains(value)")
        # The current compiler resolves this nested factory's effects, so the
        # correct Select-built list is an accepted factory, not a compiler-limit control.
        self.verify("HasValue", source("HasValue", body=has_factory, module="Collections Other.Namespace"))
        # These return the right original result and change under a mutation,
        # but still do not compute the independent mutated sum/count.
        self.verify("SumList", source("SumList", body=BODIES["SumList"].replace(
            "set sum sum + item", "set sum sum + (item == 10 ? 10 : (item == 20 ? 20 : (item == 30 ? 30 : 1)))")),
            False, detail="coupling")
        self.verify("UniqueCount", source("UniqueCount", body=BODIES["UniqueCount"].replace(
            "return items.Count", "return items.Count == 3 ? 3 : 99")), False, detail="coupling")
        self.verify("GetListLength", source("GetListLength", body=BODIES["GetListLength"].replace(
            "return items.Count", "return items.Count == n ? n : 99")), False, detail="coupling")
        # A mutant-only division failure must reject, not count as dependence.
        self.verify("SumList", source("SumList", body=BODIES["SumList"].replace(
            "return sum", "if sum != 60\n  return 1 / (sum - sum)\nreturn sum")), False, detail="counterfactual runtime failed")
        # Copy constructors independently expose nonempty initial dictionary and
        # list states; the otherwise valid source collection is not the counted one.
        self.verify("CreateScores", source("CreateScores", body=BODIES["CreateScores"].replace(
            "return scores.Count", "let Dictionary<string, int>:copy = new Dictionary<string, int>(scores)\n"
            "return copy.Count")), False, detail="provenance")
        self.verify("BuildCollection", source("BuildCollection", body=BODIES["BuildCollection"].replace(
            "return items.Count + words.Count",
            "let List<int>:copy = new List<int>(items)\nreturn copy.Count + words.Count")), False, detail="provenance")
        # The global-namespace module lookup still runs provenance on a wrong body.
        self.verify("SumList", source("SumList", module="Collections", body=BODIES["SumList"].replace(
            "items.Add(30)", "items.Add(31)").replace("return sum", "return sum - 1")), False, detail="provenance")
        fixture = (HERE / "fixtures/collections-project/Collections.calr").read_text(encoding="utf-8")
        self.verify("SumList", fixture, False, detail="provenance")
        # Copy the unchanged fixture's native initialized-list binding into a
        # disposable HasValue control; no new active source.
        list_binding = next(line.strip() for line in fixture.splitlines() if line.strip().startswith("let List<int>:"))
        self.verify("HasValue", source("HasValue", body=list_binding + "\nreturn numbers.Contains(value)"))

    def test_preserved_profiles_and_native_selection(self):
        suites = [
            ("logic", "test-logic-verifiers.py", "LogicVerifierTests", ["Factorial", "Clamp", "IsPositive", "Max"]),
            ("basic", "test-basic-syntax-verifiers.py", "BasicSyntaxVerifierTests", ["GetZero", "Multiply", "IsPositive", "PrintNumber"]),
            ("flow", "test-control-flow-verifiers.py", "ControlFlowVerifierTests", ["PrintNumbers", "Countdown", "DoWhileDemo", "Classify"]),
            ("remaining", "test-remaining-control-flow-verifiers.py", "RemainingControlFlowTests",
             ["Max", "GradeToLetter", "PrintEvenNumbers", "PrintDictionary"]),
            ("enum", "test-enum-verifiers.py", "EnumVerifierTests", ["Status", "Color", "Priority"]),
            ("contract", "test-contract-writing-verifiers.py", "ContractWritingVerifierTests",
             ["contract001", "contract002", "contract003", "contract004", "contract005"]),
            ("idiom", "test-idiom-verifiers.py", "IdiomVerifierTests", ["Clamp", "IsEven"]),
        ]
        preserved = 0
        for label, filename, class_name, names in suites:
            suite = load("collection_preserved_" + label, filename)
            test = getattr(suite, class_name)()
            for name in names:
                test.verify(name, suite.source(name))
                preserved += 1
        self.assertEqual(preserved, 26)
        print("Executed 26 preserved profile controls.")
        output = ENGINE.run([sys.executable, str(HERE / "lib/verify-logic.py"), "--check-native"],
                              HERE, time.monotonic() + 120,
                              env=dict(os.environ, CALOR_COMPILER_ROOT=str(COMPILER_ROOT)))
        self.assertIn("Selected native Z3 prerequisite passed: SATISFIABLE.", output)
        print("Executed 1 selected native-only control.")
        self.verify("SumList", source("SumList"), False, env={"CALOR_COMPILER_CONFIGURATION": "../Debug"},
                    detail="CALOR_COMPILER_CONFIGURATION must be a nonempty directory name", prerequisite=True)
        self.verify("SumList", source("SumList"), False, env={"CALOR_COMPILER_ROOT": ""},
                    detail="CALOR_COMPILER_ROOT must name a compiler checkout", prerequisite=True)


def run_compatibility(old, current, deadline, archived):
    test = CollectionVerifierTests()
    initial = test.entry_points_executed
    native = [(name, text, ok, reason) for name in TASKS for text, ok, reason in shared_cases(name)]
    if len(native) != 54 or [(p, ok) for p, _, ok, _ in native] != [(p, ok) for p, _, ok, _ in archived]:
        raise RuntimeError("Collection controls changed the original profile/verdict sequence.")
    for label, root, controls in (("v0.29", old, archived), ("current", current, native)):
        def execute(control):
            name, text, ok, reason = control
            test.verify(name, text, ok, detail=reason, overall_deadline=deadline, env={"CALOR_COMPILER_ROOT": str(root)})
            return f"{label} {name}: {'accepted' if ok else 'rejected'} actual entrypoint."
        with ThreadPoolExecutor(max_workers=2) as workers:
            for verdict in workers.map(execute, controls):
                print(verdict, flush=True)
    original = next(text for name, text, ok, _ in archived if name == "GetListLength" and ok)
    test.verify("GetListLength", original, False, detail="Calor0006 Legacy section marker",
                overall_deadline=deadline, env={"CALOR_COMPILER_ROOT": str(current)})
    if test.entry_points_executed - initial != 109:
        raise RuntimeError("Expected exactly 109 actual old/current collection entrypoints.")
    print("Compatibility passed: 109 actual old/current collection entry-point controls.")


if __name__ == "__main__":
    result = unittest.main(exit=False).result
    if not result.wasSuccessful():
        sys.exit(1)
    if sys.argv[1:] in ([], ["-v"]) and CollectionVerifierTests.entry_points_executed != 123:
        raise RuntimeError(f"Expected exactly 123 current collection entrypoints; observed {CollectionVerifierTests.entry_points_executed}.")
