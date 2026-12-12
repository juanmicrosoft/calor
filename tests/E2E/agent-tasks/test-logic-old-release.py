#!/usr/bin/env python3
"""Mandatory-failure v0.29 compatibility control, not an experiment baseline."""

import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tarfile
import tempfile
import time


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
OLD_COMMIT = "d82f3ae95175ecd09581c6922701706be72b0ca9"
BENCHMARK_GENERATOR = "df1aeeda87ac8aff8f66a66ad311e9ee07f4f3a9"
# Commits whose control-flow verifiers still generate the original v0.29 inputs.
CONTROL_FLOW_REVISION = "cf81fb40a655d1be46ee69779b6935ce283e0545"
REMAINING_CONTROL_FLOW_REVISION = "51543fb1c8e74295795a5820cb9a5f37d5fc1466"
# Last suite whose effects and advanced-contract runners author their controls in
# the retired notation and replay both arms (#1736). HEAD's runners are native-only.
LEGACY_NOTATION_SUITE = "aa7056cddeb2dbb7a76e10973989fc8fdd7fd602"
# Archived v0.29 inputs. The current language retired this syntax (#1736), so the
# old arm keeps its own explicit sources instead of deriving them from native samples.
OLD_DECLARATIONS = {
    "Factorial": (
        "§F{Factorial:pub} (i32:n) -> i32",
        "§Q (>= n 0)\n§Q (<= n 5)\n§S (>= result 1)",
        "§IF (<= n 1)\n  §R 1\n§EI (== n 2)\n  §R 2\n§EI (== n 3)\n  §R 6\n§EI (== n 4)\n  §R 24\n§R 120",
        "§R (? (<= n 1) 1 (? (== n 2) 2 (? (== n 3) 6 (? (== n 4) 24 120))))",
    ),
    "Clamp": (
        "§F{Clamp:pub} (i32:value, i32:min, i32:max) -> i32",
        "§Q (<= min max)\n§S (>= result min)\n§S (<= result max)",
        "§IF (< value min)\n  §R min\n§IF (> value max)\n  §R max\n§R value",
        "§R (? (< value min) min (? (> value max) max value))",
    ),
    "IsPositive": (
        "§F{IsPositive:pub} (i32:x) -> bool",
        "§S (== result (> x 0))",
        "§IF (> x 0)\n  §R true\n§R false",
        "§R (> x 0)",
    ),
    "Max": (
        "§F{Max:pub} (i32:a, i32:b) -> i32",
        "§S (>= result a)\n§S (>= result b)\n§S (|| (== result a) (== result b))",
        "§IF (>= a b)\n  §R a\n§R b",
        "§R (? (>= a b) a b)",
    ),
}
OLD_WEAK = {
    "Factorial": "§Q (>= n 0)\n§Q (<= n 5)\n§S (>= result 0)",
    "Clamp": "§Q (<= min max)\n§S (|| (>= result min) (<= result max))",
    "IsPositive": "§S (|| (! result) (> x 0))",
    "Max": "§S (>= result a)\n§S (>= result b)",
}
CURRENT_WEAK = {
    "Factorial": "=> result >= 0",
    "Clamp": "=> result >= min || result <= max",
    "IsPositive": "=> !result || x > 0",
    "Max": "=> result >= a\n=> result >= b",
}


def load(name, path):
    specification = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(specification)
    specification.loader.exec_module(module)
    return module


def original_controls(verifier, directory, deadline, revision, filename, *, dependencies=()):
    relative = Path("tests/E2E/agent-tasks")
    root = directory / "original-inputs" / relative
    for path in (*dependencies, filename):
        fixture = root / path
        fixture.parent.mkdir(parents=True, exist_ok=True)
        fixture.write_text(verifier.run(["git", "show", f"{revision}:{(relative / path).as_posix()}"], ROOT, deadline),
                           encoding="utf-8")
    return load("original_controls", root / filename)


def benchmark_original(verifier, directory, deadline):
    suite = "tests/E2E/agent-tasks"
    archive = directory / "benchmark-inputs.tar"
    verifier.run(["git", "archive", "--format=tar", f"--output={archive}", BENCHMARK_GENERATOR, suite], ROOT, deadline)
    tree = directory / "benchmark-inputs"
    tree.mkdir()
    with tarfile.open(archive) as source:
        source.extractall(tree, filter="data")
    return tree / suite / "test-refactoring-benchmark-verifiers.py"


def archived_suite(verifier, directory, deadline, revision, filename):
    """Load a runner from the complete archived suite, with its own verifier and tasks."""
    suite = "tests/E2E/agent-tasks"
    archive = directory / f"suite-{revision[:12]}.tar"
    verifier.run(["git", "archive", "--format=tar", f"--output={archive}", revision, suite], ROOT, deadline)
    tree = directory / f"suite-{revision[:12]}"
    tree.mkdir()
    with tarfile.open(archive) as source:
        source.extractall(tree, filter="data")
    return load(f"archived_{Path(filename).stem.replace('-', '_')}", tree / suite / filename)


def archived_effects_controls(original):
    """The archived runner's bounded v0.29 subset, selected exactly as it selected it,
    in that release's syntax (local helpers included)."""
    controls = []
    for profile in original.TASKS:
        for index, (text, expected, detail) in enumerate(original.cases(profile)):
            if (index in (0, 1, 2, 3, 4, 5, 7, 8)
                or detail and ("Effects coupling" in detail or "counterfactual runtime" in detail
                               or detail == "Required resolved BCL effects operation missing"
                               or detail == "FetchUrl is a simulation")
                or profile == "eff006" and detail in ("Original declared effects missing", "Effects BCL provenance/arguments")
                or profile in ("eff002", "eff003") and detail == "Wrong instrumented effects baseline"
                or profile == "eff005" and '§R (+ url "Response from: ")' in text):
                controls.append((profile, original.historical_syntax(text), expected, detail, False))
    if len(controls) != 60:
        raise RuntimeError(f"Expected exactly 60 archived effects cases, observed {len(controls)}.")
    controls += [("eff005", original.historical_syntax(text), expected, detail, True)
                 for text, expected, detail in original.local_cases(True)]
    controls.append(("eff002", original.historical_syntax(original.source("eff002", body="§R §C{System.Console.ReadLine} §/C")),
                     False, "Calor0273", False))
    return controls


def benchmark_lineage(verifier, task, files, deadline):
    category = task.split("-")[0]
    fixture = f"refactor-{'signature' if category == 'sig' else category}-calor"
    declarations = []
    for file in sorted(files):
        original = verifier.run(["git", "show", f"{OLD_COMMIT}:tests/E2E/agent-tasks/fixtures/{fixture}/{file}"],
                                ROOT, min(time.monotonic() + 30, deadline))
        module = re.search(r"(?m)^§M\{([^:}]+):([^}]+)\}", original)
        functions = re.findall(r"(?m)^  §F\{(f\d+):([^:}]+):pub\} \(([^)]*)\) -> ([^\n\r]+)", original)
        if not module or not functions:
            raise AssertionError(f"Missing original native declaration lineage: {fixture}/{file}")
        identity, container = module.groups()
        declarations.append(dict(Id=identity, File=file, Container="", Kind=0, Name=container, Signature=""))
        for identity, name, parameters, output in functions:
            signature = json.dumps(dict(arity=0, parameters=[
                dict(type=p.strip().split(":")[0], modifier="None") for p in parameters.split(",") if p.strip()],
                output=output), separators=(",", ":"))
            declarations.append(dict(Id=identity, File=file, Container=container, Kind=1, Name=name, Signature=signature))
    return dict(Version=1, Files=sorted(files), Declarations=declarations)


def old_basic_cases(original, name):
    source = original.source
    cases = [
        (source(name), True, None),
        (source(name, body=original.ALTERNATIVES[name], signature=original.SIGNATURES[name].replace("i32", "int"),
                contracts="§Q true\n§S true"), True, None),
        (source(name, body=original.WRONG[name]), False, "Wrong stdout" if name == "PrintNumber" else "expected"),
        (source(name, signature=original.SIGNATURES[name].replace(":pub", ":priv")), False, "Wrong public signature"),
        (source(name, contracts="§Q false"), False, "Basic preconditions exclude prompt inputs"),
    ]
    if name == "PrintNumber":
        cases += [(source(name, effect=None, body=""), False, "Declared console-write effect"),
                  (source(name, body='§P x\n§P "extra"'), False, "Wrong stdout")]
    if name == "Multiply":
        cases += [(source(name, overflow=mode), True, None) for mode in ("checked", "unchecked")]
    return [(original.historical_syntax(text), ok, detail) for text, ok, detail in cases]


def historical_syntax(text):
    """Keep the original parameter/ID adapter for unmigrated historical callers."""
    lines = []
    serial = 0
    for line in text.splitlines():
        stripped = line.lstrip()
        if stripped.startswith(("§M{", "§F{", "§L{")):
            serial += 1
            line = line.replace("{", f"{{id{serial}:", 1)
            if stripped.startswith("§F{") and " | " in line:
                header, parameters = line.split("} (", 1)
                parameters, output = parameters.rsplit(") -> ", 1)
                lines.append(header + "}")
                for parameter in parameters.split(", "):
                    binding, separator, predicate = parameter.partition(" | ")
                    lines.append("    §I{" + binding + "}" + (separator + predicate if separator else ""))
                lines.append("    §O{" + output + "}")
                continue
        elif stripped.startswith("§IF "):
            serial += 1
            line = line.replace("§IF ", f"§IF{{if{serial}}} ", 1)
        lines.append(line)
    return "\n".join(lines) + "\n"


def old_oop_cases(oop, original):
    text = original.source("Calculator")
    rows = oop.representatives(original.cases, lambda name: original.source(name) +
                               "  §CSHARP{public class Unrelated { }}§/CSHARP\n", {
        "missing-input": None,
        "comment-only-native-decoy": "// " + text.replace("\n", " ") + "\n§M{Domain}\n",
        "named-module-not-class": text.replace("§CL{Calculator:pub}", "§M{Calculator:pub}").replace("§MT{", "§F{"),
        "unrelated-owner": text.replace("  §CL{Calculator:pub}", "  §CL{Calculator:pub}\n  §CL{Unrelated:pub}"),
    })
    return [(name, category, original.historical_syntax(text) if text is not None else None, ok, detail)
            for name, category, text, ok, detail in rows]


def old_lambda_cases(lambdas, original):
    captured = original.source("lam001").replace("i32", "int").replace("Func<int,int>", "System.Func<int,int>")
    captured = captured.replace("    §B{double", "    §Q true\n    §S true\n    §S (== result (* x 2))\n"
                                "    §B{factor:int} 2\n    §B{double").replace("(* n 2)", "(* n factor)")
    captured = captured.replace("    §R §C{double}", "    §B{answer:int} §C{double}") + "    §R answer\n"
    implicit = original.source("lam002").replace("§LAM{n:i32}", "§LAM{static:n}")
    event = original.source("lam004").replace("EventHandler", "System.EventHandler")
    event = event.replace(":System.EventHandler}", ":?System.EventHandler}")
    event = event.replace("(System.EventHandler:handler)", "(?System.EventHandler:listener)")
    event = event.replace("OnDataReceived handler", "OnDataReceived listener").replace("-> void", "-> i32") + "      §R 0\n"
    rows = lambdas.representatives(original.source, original.controls, (captured, implicit, event))
    return [(p, key, original.historical(text), ok) for p, key, text, ok in rows]


def old_collection_cases(original):
    adapter = original.load("collection_historical", "test-contract-writing-verifiers.py").historical_syntax

    def released(text):
        lines = adapter(text).splitlines()
        for index, line in enumerate(lines):
            if line.lstrip().startswith("§WH "):
                lines[index] = line.replace("§WH ", f"§WH{{collectionWhile{index}}} ", 1)
        return ("\n".join(lines) + "\n").replace("§LAM{", "§LAM{collectionLambda:").replace(
            "§/LAM", "§/LAM{collectionLambda}")

    return [(name, released(text), ok, reason)
            for name in original.TASKS for text, ok, reason in original.shared_cases(name)]


def old_contract_cases(original, profile):
    _, name, parameters, contracts, _ = original.TASKS[profile]
    source = original.source
    cases = [
        (source(profile), True, None),
        (source(profile, body=original.ALTERNATIVES[profile], contracts=original.EQUIVALENT[profile],
                signature=f"§F{{{name}:pub}} ({parameters.replace('i32', 'int')}) -> int"), True, None),
        (original.inline_source(profile), True, None),
        (original.inline_source(profile, narrowed=True), False, "Missing/wrong writing preconditions"),
        (source(profile, contracts=original.WEAK[profile]), False, "writing"),
        (source(profile, contracts="§Q false\n§S false"), False, "Missing/wrong writing preconditions"),
        (source(profile, body="§R 1"), False, None),
        (source(profile, contracts=contracts + "\n§S (> result 0)"), False, "Writing postconditions exclude a required output"),
    ]
    if profile == "contract005":
        cases.extend([
            (source(profile, body=original.FACTORED_SUM), True, None),
            (source(profile, contracts=original.STRONG_SUM_POST), True, None),
            (source(profile, body=original.NAIVE_SUM, overflow="checked"), False, None),
            (source(profile, body=original.NAIVE_SUM, overflow="unchecked"), False, None),
            (original.sum_decoy(), False, "Gauss coupling failed"),
            (original.sum_decoy(runtime_failure=True), False, "Gauss counterfactual runtime failed"),
            (original.sum_loop_decoy(), False, "Gauss coupling failed"),
            (source(profile, body="§IF (== n 46341)\n  §R 0\n" + original.NAIVE_SUM), False,
             "SumToN(46341) returned 0; expected 1073767311"),
        ])
    return [(profile, original.historical_syntax(text), ok, reason) for text, ok, reason in cases]


def old_generic_cases(original, name):
    # These nine archived negatives specified only an exit status. In particular,
    # v0.29 rejected Identity's null predicate at binding, not at invocation.
    reasons = {
        "Identity": {8: "Precondition failed: false", 9: "Postcondition failed: false",
                     12: "(CS0029)", 14: "(CS0161)",
                     16: "Calor0200: Precondition can only reference parameters. Unknown identifier: 'null'"},
        "Container": {20: "Precondition failed: false", 21: "Postcondition failed: false",
                      26: "Precondition failed: value != null"},
        "Repository": {21: "Precondition failed: false"},
    }
    return [(original.historical_syntax(text), ok, detail if ok or detail is not None else reasons[name][index])
            for index, (text, ok, detail) in enumerate(original.cases(name))]


def old_control_flow_cases(original):
    """The 33 archived cf-001..004 inputs, in the order of `compatibility_cases()` in the active script.

    Each entry is (task, text, expected, detail, coupling label).
    """
    source, bodies, signatures = original.source, original.BODIES, original.SIGNATURES
    cases = []
    for name in original.TASK_NAMES:
        classify = name == "Classify"
        cases += [
            (name, source(name), True, None, None),
            (name, source(name, nested=True).replace("i32", "int"), True, None, None),
            (name, source(name, signature=signatures[name].replace(":pub", ":priv")), False,
             "Wrong public signature", None),
            (name, source(name, body="§R 1" if classify else ""), False, "Required native control flow", None),
            (name, source(name, body=bodies[name].replace("§R -1", "§R 1") if classify
                          else bodies[name] + '\n§P "extra"'), False, "expected" if classify else "Wrong stdout", None),
        ]
        if classify:
            cases.append((name, source(name, body="§IF (== x INT:-2147483648)\n  §R 0\n" + bodies[name]),
                          False, "expected", None))
        else:
            cases.append((name, source(name, effect=None), False, None, None))
    for name, coupling in original.COUPLING_CASES.items():
        cases += [(name, source(name, body=body), False, "Control-flow coupling failed", label)
                  for label, body in coupling]
    cases.append(("Classify", source("Classify", body=original.ASSIGNING_CLASSIFY), True, None, None))
    return [(name, original.historical_syntax(text), ok, detail, label) for name, text, ok, detail, label in cases]


def old_remaining_cases(original):
    """The 58 archived cf-005..008 inputs, in the order of `compatibility_cases()` in the active script.

    Each entry is (task, text, expected, detail, timeout). The timeout caps the verifier for the three
    PrintEvenNumbers failure controls at the end and is None for every other entry.
    """
    source, bodies, signatures = original.source, original.BODIES, original.SIGNATURES
    cases = []
    for name in original.TASK_NAMES:
        wrong_signature = (signatures[name].replace("i32", "i64", 1) if name != "PrintEvenNumbers"
                           else "§F{PrintEvenNumbers:pub} (i32:extra) -> void")
        texts = [(source(name), True), (source(name).replace("i32", "int").replace("str,", "string,"), True),
                 (source(name, signature=signatures[name].replace(":pub", ":priv")), False),
                 (source(name, body="§R 0" if name in ("Max", "GradeToLetter") else ""), False),
                 (None, False), ("", False), (source(name, signature=wrong_signature), False)]
        if name == "Max":
            texts += [(source(name, body="§R (? (> a b) a b)"), True),
                      (source(name, contracts="§Q (> a b)"), False)]
        elif name == "GradeToLetter":
            inline = "§F{GradeToLetter:pub} (i32:grade | (&& (>= # 0) (<= # 100))) -> i32"
            texts += [(source(name, contracts="§Q (&& (<= 0 grade) (>= 100 grade))"), True),
                      (source(name, contracts="§Q (> grade 0)\n§Q (<= grade 100)"), False),
                      (source(name, body="§IF true\n  §IF false\n    §R 0\n" + original.GRADE_INDEPENDENT), False),
                      (source(name, body="§R " + original.GRADE_EXPRESSION), True),
                      (source(name, body=bodies[name].replace("(>= grade 90)", "(> grade 90)")), False),
                      (source(name, signature=inline, contracts=""), True),
                      (source(name, signature=inline.replace("(>= # 0)", "(> # 0)"), contracts=""), False),
                      (source(name, signature=inline.replace("(<= # 100)", "(<= # 101)"), contracts=""), False)]
            texts += [(source(name, contracts=contracts), False) for contracts in (
                "", "§Q false", "§Q (>= grade 0)", original.CONTRACTS + "\n§Q (! (== grade 37))")]
        elif name == "PrintEvenNumbers":
            texts += [(source(name, effect=None), False),
                      (source(name, body="§L{number:2:10:2}\n  §IF true\n    §P number"), False),
                      (source(name, body=bodies[name] + "\n§P 12"), False),
                      (source(name, body="§L{number:1:10:1}\n  §IF (== (% number 2) 1)\n    §CN\n  §P number"), True),
                      (source(name, body=bodies[name].replace("§P number", "§B{unused:i32} number")
                              + "\n§P 2\n§P 4\n§P 6\n§P 8\n§P 10"), False),
                      (source(name, body='§L{number:1:10:1}\n  §IF (== number 2)\n    §P number\n'
                              '  §C{Console.Write} §A (? (&& (== (% number 2) 0) (! (== number 2))) (+ number "\\n") "") §/C'),
                       False)]
        else:
            helper = (
                "  §F{PrintActual:pub} (Dictionary<str,i32>:dictionary) -> void\n"
                "    §E{cw}\n    §EACHKV{k:v} dictionary\n      §P k\n      §P v\n"
            )
            texts += [(source(name).replace("items", "lookup"), True),
                      (source(name, body='§EACHKV{k:v} items\n  §P (+ (+ k ": ") v)'), True),
                      (source(name, body='§EACHKV{k:v} items\n  §P (+ (+ (+ "Key: " k) ", Value: ") v)'), True),
                      (source(name, effect=None), False),
                      (source(name, body="§EACHKV{k:v} items\n  §P k\n  §P 0"), False),
                      (source(name, body="§C{items.Clear} §/C\n" + bodies[name]), False),
                      (source(name, body="§EACHKV{k:v} items\n  §B{unused:i32} v\n§C{PrintActual} §A items §/C")
                       + helper, False)]
        cases += [(name, text, expected, None, None) for text, expected in texts]
    cases += [("PrintEvenNumbers", source("PrintEvenNumbers", body=body, effect=effect), False, detail, timeout)
              for body, effect, timeout, detail in (
                  ("§WH true\n  §CN\n" + bodies["PrintEvenNumbers"], "cw", "8", "timeout"),
                  (bodies["PrintEvenNumbers"] + '\n§TH STR:"runtime failure"', "cw,throw", "120", "runtime failure"),
                  (bodies["PrintEvenNumbers"] + "\n§C{Console.WriteLine} §A 1 §A 2 §/C", "cw", "120",
                   "Generated C# failed compilation"))]
    cases = [(name, original.historical_syntax(text) if text is not None else None, ok, detail, timeout)
             for name, text, ok, detail, timeout in cases]
    # The archived suite tested this rewrite directly: the released parser needs separate parameter declarations.
    for lower, upper in ((">=", 100), (">", 100), (">=", 101)):
        predicate = f"(&& ({lower} # 0) (<= # {upper}))"
        released = original.historical_syntax(source(
            "GradeToLetter", signature=f"§F{{GradeToLetter:pub}} (i32:grade | {predicate}) -> i32", contracts=""))
        if f"    §I{{i32:grade}} | {predicate}\n    §O{{i32}}\n" not in released or " (i32:grade | " in released:
            raise RuntimeError(f"Archived Grade refinement kept its compact form: {predicate}")
    return cases


def old_source(name, *, contracts=None, body=None, signature=None, expression=False):
    declaration, required, statement, alternative = OLD_DECLARATIONS[name]
    lines = (required if contracts is None else contracts).splitlines()
    lines += (body if body is not None else alternative if expression else statement).splitlines()
    text = "§M{Calculator}\n  " + (signature or declaration) + "\n" + "".join(
        "    " + line + "\n" for line in lines
    )
    # v0.29 required declaration IDs in source.
    text = text.replace("§M{Calculator}", "§M{m001:Calculator}")
    for task in OLD_DECLARATIONS:
        text = text.replace(f"§F{{{task}:", f"§F{{f001:{task}:")
    numbered = []
    conditional = 0
    for line in text.splitlines():
        if "§IF " in line:
            conditional += 1
            line = line.replace("§IF ", f"§IF{{if{conditional}}} ", 1)
        numbered.append(line)
    return "\n".join(numbered) + "\n"


def main():
    if sys.argv[1:] not in ([], ["--control-flow"], ["--remaining-control-flow"], ["--basic-syntax"], ["--contract-writing"], ["--native-prerequisite"], ["--enums"], ["--idioms"], ["--generics"], ["--strings"], ["--collections"], ["--scalar-patterns"], ["--oop"], ["--type-arithmetic"], ["--carriers"], ["--async-functions"], ["--effects-system"], ["--carrier-patterns"], ["--refactoring"], ["--lambdas-delegates"], ["--advanced-contracts"], ["--refactoring-benchmark"], ["--refactoring-benchmark-native"], ["--refactoring-benchmark-native-interim"]):
        raise RuntimeError("Usage: test-logic-old-release.py [--control-flow|--remaining-control-flow|--basic-syntax|--contract-writing|--native-prerequisite|--enums|--idioms|--generics|--strings|--collections|--scalar-patterns|--oop|--type-arithmetic|--carriers|--async-functions|--effects-system|--carrier-patterns|--refactoring|--lambdas-delegates|--advanced-contracts|--refactoring-benchmark|--refactoring-benchmark-native|--refactoring-benchmark-native-interim]")
    verifier = load("verify_logic", HERE / "lib/verify-logic.py")
    controls = load("logic_controls", HERE / "test-logic-verifiers.py")
    current = controls.COMPILER_ROOT
    configuration = os.environ.get("CALOR_COMPILER_CONFIGURATION", "Debug")
    if not (current / "src/Calor.Compiler/bin" / configuration / "net10.0/calor.dll").is_file():
        raise RuntimeError(f"Build the selected current compiler first: {current}")
    deadline = time.monotonic() + 600
    def bootstrap_deadline():
        return min(deadline, time.monotonic() + 120) if sys.argv[1:] in (["--carriers"], ["--carrier-patterns"], ["--lambdas-delegates"], ["--advanced-contracts"]) else deadline

    with tempfile.TemporaryDirectory(prefix="calor-v029-compatibility-") as temporary:
        directory = Path(temporary)
        archive = directory / "v029.tar"
        old = directory / "v029"
        old.mkdir()
        verifier.run(["git", "cat-file", "-e", OLD_COMMIT + "^{commit}"], ROOT, bootstrap_deadline())
        verifier.run(["git", "archive", "--format=tar", f"--output={archive}", OLD_COMMIT], ROOT, bootstrap_deadline())
        with tarfile.open(archive) as archived:
            archived.extractall(old, filter="data")
        # These are gitignored build prerequisites, verified against the archived
        # release's own manifest before its unchanged compiler source is built.
        for relative in ("src/Calor.Compiler/z3", "src/Calor.Compiler/runtimes"):
            source = current / relative
            if not source.is_dir():
                raise RuntimeError(f"Verified Z3 build prerequisite missing: {source}")
            shutil.copytree(source, old / relative, dirs_exist_ok=True)
        print(verifier.run([sys.executable, "scripts/verify-z3-assets.py"], old, bootstrap_deadline()), end="")
        print(verifier.run([
            "dotnet", "restore", "src/Calor.Compiler/Calor.Compiler.csproj", "--locked-mode",
            *(["--source", str(Path.home() / ".nuget/packages")] if sys.argv[1:] in (["--carrier-patterns"], ["--refactoring"], ["--lambdas-delegates"], ["--advanced-contracts"], ["--refactoring-benchmark"], ["--refactoring-benchmark-native"], ["--refactoring-benchmark-native-interim"]) else []),
            "--disable-build-servers", "-p:UseSharedCompilation=false", "-nodeReuse:false", "-v", "quiet",
        ], old, bootstrap_deadline()), end="")
        print(verifier.run([
            "dotnet", "build", "src/Calor.Compiler/Calor.Compiler.csproj", "--no-restore",
            "-c", configuration, "--disable-build-servers", "-p:UseSharedCompilation=false",
            "-nodeReuse:false", "--nologo", "-v", "quiet",
        ], old, bootstrap_deadline()), end="")
        print(f"Built actual v0.29.0 source from Git commit {OLD_COMMIT}.")
        if sys.argv[1:] == ["--refactoring-benchmark-native"]:
            benchmark = load("benchmark_controls", HERE / "test-refactoring-benchmark-verifiers.py")
            original = load("original_benchmark", benchmark_original(verifier, directory, deadline))
            original.ROOT = current
            benchmark.run_native_compatibility(old, current, deadline, original)
            return
        if sys.argv[1:] == ["--refactoring-benchmark-native-interim"]:
            benchmark = load("interim_benchmark", benchmark_original(verifier, directory, deadline))
            benchmark.ROOT = current
            print(f"Explicit interim lane only: {benchmark.INTERIM_NATIVE_COMMIT}; not selected-root or final-parent evidence.")
            benchmark.INTERIM_NATIVE_AUTHORING = True
            with benchmark.source_built_native(benchmark.INTERIM_NATIVE_COMMIT, deadline) as native_current:
                benchmark.run_native_compatibility(old, native_current, deadline)
            return
        if sys.argv[1:] == ["--refactoring-benchmark"]:
            benchmark = load("benchmark_controls", HERE / "test-refactoring-benchmark-verifiers.py")
            benchmark.run_compatibility(old, current, deadline)
            return
        if sys.argv[1:] == ["--refactoring"]:
            refactoring = load("refactoring_controls", HERE / "test-refactoring-verifiers.py")
            original = original_controls(verifier, directory, deadline, "fae94fd05735ffd883ebebd77e28f34f426ad076",
                                         "test-refactoring-verifiers.py", dependencies=(
                                             "lib/verify-logic.py", "test-carrier-pattern-verifiers.py",
                                             "test-effects-verifiers.py", "fixtures/refactoring-impure/Impure.calr",
                                             "fixtures/effects-project/Effects.calr", "fixtures/basic-calor-project/Calculator.calr",
                                             "fixtures/buggy-contracts/BuggyContracts.calr"))
            rows = refactoring.representatives(original.controls, lambda text: text.replace("i32", "int"))
            archived = [(p, k, original.historical(text), ok) for p, k, text, ok in rows]
            incompatible = original.source("ref006").replace("§M{BuggyContracts}", "§M{rf0:BuggyContracts}", 1)
            refactoring.run_compatibility(old, current, deadline, archived, original.historical(original.builtin_digit()),
                                          incompatible, original.REJECTIONS)
            return
        if sys.argv[1:] == ["--advanced-contracts"]:
            advanced = load("advanced_controls", HERE / "test-advanced-contract-verifiers.py")
            original = archived_suite(verifier, directory, deadline, LEGACY_NOTATION_SUITE,
                                      "test-advanced-contract-verifiers.py")
            archived = [(category, profile, original.historical_syntax(text) if text is not None else None, ok, detail)
                        for category, profile, text, ok, detail in advanced.representative(original.matrix())]
            if len(archived) != 78 or sum(item[3] for item in archived) != 16:
                raise RuntimeError("Archived advanced representative matrix/count changed.")
            advanced.run_compatibility(old, current, deadline, archived)
            return
        if sys.argv[1:] == ["--native-prerequisite"]:
            for arm, root in (("v0.29", old), ("current", current)):
                root = root.resolve()
                environment = dict(os.environ, CALOR_COMPILER_ROOT=str(root),
                                   CALOR_COMPILER_CONFIGURATION=configuration,
                                   CALOR_LOGIC_TIMEOUT_SECONDS=str(min(120, deadline - time.monotonic())))
                output = verifier.run(
                    [sys.executable, str(HERE / "lib/verify-logic.py"), "--check-native"],
                    HERE, deadline, env=environment)
                expected = [
                    f"Selected compiler: {root / 'src/Calor.Compiler/bin' / configuration / 'net10.0/calor.dll'}",
                    "Selected native Z3 prerequisite passed: SATISFIABLE.",
                ]
                if output.splitlines() != expected:
                    raise RuntimeError(f"{arm}: native prerequisite identity/result mismatch: "
                                       f"expected {expected!r}, observed {output.splitlines()!r}.")
                print(f"{arm}: actual selected native prerequisite passed.")
            print("Compatibility passed: 2 actual old/current native prerequisite controls.")
            return
        if sys.argv[1:] == ["--contract-writing"]:
            contracts = load("contract_controls", HERE / "test-contract-writing-verifiers.py")
            original = original_controls(verifier, directory, deadline, "20d4666e4ddca2750d409f54f1f9fcf3fd323298",
                                         "test-contract-writing-verifiers.py")
            archived = [control for profile in original.TASKS for control in old_contract_cases(original, profile)]
            contracts.run_compatibility(old, current, deadline, archived)
            return
        if sys.argv[1:] == ["--idioms"]:
            idioms = load("idiom_controls", HERE / "test-idiom-verifiers.py")
            original = original_controls(verifier, directory, deadline, "b835217620b8adedfac50c0d4faa70c8c6839ef4",
                                         "test-idiom-verifiers.py", dependencies=("test-contract-writing-verifiers.py",))
            archived = {name: [(original.historical_syntax(text), ok, detail) for text, ok, detail in original.cases(name)]
                        for name in idioms.TASKS}
            idioms.run_compatibility(old, current, deadline, archived)
            return
        if sys.argv[1:] == ["--strings"]:
            strings = load("string_controls", HERE / "test-string-verifiers.py")
            original = original_controls(verifier, directory, deadline, "05a8a6d99b38cb5eacc3fa1b303fbc2bc4244eec",
                                         "test-string-verifiers.py", dependencies=("test-contract-writing-verifiers.py",))
            archived = [(profile, original.historical_syntax(text), ok, detail)
                        for profile in original.TASKS for text, ok, detail in original.cases(profile)]
            strings.run_compatibility(old, current, deadline, archived)
            return
        if sys.argv[1:] == ["--collections"]:
            collections = load("collection_controls", HERE / "test-collection-verifiers.py")
            original = original_controls(verifier, directory, deadline, "f74ea9d341b816e23d2df8be6741e028a8a8ec48",
                                         "test-collection-verifiers.py", dependencies=("test-contract-writing-verifiers.py",))
            collections.run_compatibility(old, current, deadline, old_collection_cases(original))
            return
        if sys.argv[1:] == ["--scalar-patterns"]:
            patterns = load("scalar_pattern_controls", HERE / "test-scalar-pattern-verifiers.py")
            original = original_controls(verifier, directory, deadline, "926c24c7686226eb1095c349950ef5c13471dc5b",
                                         "test-scalar-pattern-verifiers.py", dependencies=("lib/verify-logic.py",))
            old_cases = {profile: [] for profile in patterns.TASKS}
            for profile, text, ok in original.controls():
                old_cases[profile].append((original.historical(text) if text is not None else None, ok))
            patterns.run_compatibility(old, current, deadline, old_cases)
            return
        if sys.argv[1:] == ["--type-arithmetic"]:
            arithmetic = load("arithmetic_controls", HERE / "test-type-arithmetic-verifiers.py")
            original = original_controls(verifier, directory, deadline, "9b22c424f1155962ed40e8c9ad227168210989dd",
                                         "test-type-arithmetic-verifiers.py", dependencies=("test-contract-writing-verifiers.py",))
            adapt = original.load("arithmetic_historical", "test-contract-writing-verifiers.py").historical_syntax
            archived = {name: [(category, adapt(text), ok, "Calor0200" if category == "foreign-contract-reference" else detail)
                               for category, text, ok, detail in original.compatibility_cases(name)] for name in arithmetic.TASKS}
            arithmetic.run_compatibility(old, current, deadline, archived)
            return
        if sys.argv[1:] == ["--carriers"]:
            carriers = load("carrier_controls", HERE / "test-carrier-verifiers.py")
            original = original_controls(verifier, directory, deadline, "8041c032e2ad68534b007550912a1822afec5a94",
                                         "test-carrier-verifiers.py")
            carriers.run_compatibility(old, current, deadline, original)
            return
        if sys.argv[1:] == ["--async-functions"]:
            asynchronous = load("async_controls", HERE / "test-async-verifiers.py")
            original = original_controls(verifier, directory, deadline, "ea4dedcee02b31bdceb24dcdd73665e4ddd7138c",
                                         "test-async-verifiers.py")
            asynchronous.run_compatibility(old, current, deadline, original)
            return
        if sys.argv[1:] == ["--effects-system"]:
            effects = load("effects_controls", HERE / "test-effects-verifiers.py")
            original = archived_suite(verifier, directory, deadline, LEGACY_NOTATION_SUITE,
                                      "test-effects-verifiers.py")
            effects.run_compatibility(old, current, deadline, archived_effects_controls(original))
            return
        if sys.argv[1:] == ["--carrier-patterns"]:
            patterns = load("carrier_pattern_controls", HERE / "test-carrier-pattern-verifiers.py")
            original = original_controls(verifier, directory, deadline, "1620337ff246239b16024c09641e6d90b00584dc",
                                         "test-carrier-pattern-verifiers.py", dependencies=("lib/verify-logic.py",))
            archived_cases = [(profile, category, original.historical(text), ok)
                              for profile, category, text, ok in patterns.representatives(original.controls)]
            patterns.run_compatibility(old, current, deadline, archived_cases,
                                       original.historical(original.source("pm004")), original.REJECTIONS)
            return
        if sys.argv[1:] == ["--lambdas-delegates"]:
            lambdas = load("lambda_controls", HERE / "test-lambda-verifiers.py")
            original = original_controls(verifier, directory, deadline, "6dc83658cf41a59d34830ae2a3533ba58341b331",
                                         "test-lambda-verifiers.py", dependencies=("lib/verify-logic.py",
                                         "test-carrier-pattern-verifiers.py", "fixtures/basic-calor-project/Calculator.calr",
                                         "fixtures/oop-project/Domain.calr"))
            lambdas.run_compatibility(old, current, deadline, old_lambda_cases(lambdas, original),
                                      original.historical(original.source("lam003")), original.REJECTIONS)
            return
        if sys.argv[1:] == ["--enums"]:
            enums = load("enum_controls", HERE / "test-enum-verifiers.py")
            # Only use the case generator from the original verifier revision.
            # Both arms execute today's verifier against their selected compiler.
            original = original_controls(verifier, directory, deadline, "d6afa267a803f7dc7757f6f2fec5ada5b186bd5b",
                                         "test-enum-verifiers.py")
            enums.run_compatibility(old, current, deadline, original)
            return
        if sys.argv[1:] == ["--generics"]:
            generics = load("generic_controls", HERE / "test-generic-verifiers.py")
            original = original_controls(verifier, directory, deadline, "bd51c9002727cb5546e4bea0e39dc893d371b9c0",
                                         "test-generic-verifiers.py")
            generics.run_compatibility(old, current, deadline, {n: old_generic_cases(original, n) for n in generics.TASKS})
            return
        if sys.argv[1:] == ["--oop"]:
            oop = load("oop_controls", HERE / "test-oop-verifiers.py")
            original = original_controls(verifier, directory, deadline, "8e970b45fc5b82c5dfbadace44327d08ee3a6ea3",
                                         "test-oop-verifiers.py", dependencies=("lib/verify-logic.py",))
            oop.run_compatibility(old, current, deadline, old_oop_cases(oop, original),
                                  original.historical_syntax(original.source("Person")))
            return
        if sys.argv[1:] == ["--basic-syntax"]:
            basic = load("basic_controls", HERE / "test-basic-syntax-verifiers.py")
            original = original_controls(verifier, directory, deadline, "4ecddf8c48e191aacfb0b30880e9c01ce3cb408e",
                                         "test-basic-syntax-verifiers.py")
            basic.run_compatibility(old, current, deadline, {name: old_basic_cases(original, name) for name in basic.TASK_NAMES})
            return
        if sys.argv[1:] == ["--control-flow"]:
            control_flow = load("control_flow_controls", HERE / "test-control-flow-verifiers.py")
            original = original_controls(verifier, directory, deadline, CONTROL_FLOW_REVISION,
                                         "test-control-flow-verifiers.py")
            control_flow.run_compatibility(old, current, deadline, old_control_flow_cases(original))
            return
        if sys.argv[1:] == ["--remaining-control-flow"]:
            remaining = load("remaining_cf_controls", HERE / "test-remaining-control-flow-verifiers.py")
            # The archived remaining-profile generator loads the archived control-flow generator from its own
            # directory, so both revisions must sit side by side in the temporary input tree.
            original = original_controls(verifier, directory, deadline, REMAINING_CONTROL_FLOW_REVISION,
                                         "test-remaining-control-flow-verifiers.py", dependencies=("test-control-flow-verifiers.py",))
            remaining.run_compatibility(old, current, deadline, old_remaining_cases(original))
            return
        test = controls.LogicVerifierTests()

        def execute(root, arm, name, text, expected=True, category=None, rejection=None):
            if time.monotonic() >= deadline:
                raise RuntimeError("Old/new compatibility control exceeded its 600-second deadline.")
            remaining = min(120, deadline - time.monotonic())
            output = test.verify(name, text, expected, env={
                "CALOR_COMPILER_ROOT": str(root),
                "CALOR_COMPILER_CONFIGURATION": configuration,
                "CALOR_LOGIC_TIMEOUT_SECONDS": str(remaining),
            }, rejection=rejection or (controls.native_rejection(name, category) if category else None))
            verdict = next((line for line in output.splitlines()
                            if "Verification passed:" in line or "Exception:" in line), output.splitlines()[0])
            print(f"{arm} {name}: {verdict}")

        arms = (
            ("v0.29", old, old_source, OLD_WEAK, lambda declaration: (
                declaration.replace("i32", "int"), declaration.replace("i32:", "int:", 1)),
             lambda declaration: declaration.replace("i32:", "i64:", 1), "§S", "§R false", "§R 1"),
            ("current", current, controls.source, CURRENT_WEAK, lambda declaration: (
                declaration, declaration.replace("int:", "System.Int32:", 1)),
             lambda declaration: declaration.replace("int:", "long:", 1), "=>", "return false", "return 1"),
        )
        for arm, root, render, weak, aliases, widen, postcondition, false_body, one_body in arms:
            declarations = OLD_DECLARATIONS if arm == "v0.29" else controls.DECLARATIONS
            for name in controls.TASK_NAMES:
                declaration, required = declarations[name][:2]
                for expression, signature in zip((False, True), aliases(declaration)):
                    execute(root, arm, name, render(name, signature=signature, expression=expression))
                wrong = false_body if name == "IsPositive" else one_body
                execute(root, arm, name, render(name, signature=widen(declaration), body=wrong),
                        False, "signature")
                execute(root, arm, name, render(name, contracts="\n".join(
                    line for line in required.splitlines() if not line.startswith(postcondition))),
                    False, "post")
                execute(root, arm, name, render(name, contracts=weak[name]), False, "post")
                execute(root, arm, name, render(name, body=wrong), False, "behavior")
        execute(current, "current rejects old syntax", "Max", old_source("Max"), False,
                rejection=r"System\.InvalidOperationException: Calor compilation failed:\n"
                          r"[^\n]*Calculator\.calr:1:1 Calor0006 Legacy section marker '§M' is removed\.")
        if controls.LogicVerifierTests.entry_points_executed != 49:
            raise RuntimeError("Expected exactly 49 executed compatibility controls.")
        print(f"Compatibility passed: {controls.LogicVerifierTests.entry_points_executed} actual old/current entry-point controls.")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print(f"Compatibility failed: {error}", file=sys.stderr)
        sys.exit(1)
