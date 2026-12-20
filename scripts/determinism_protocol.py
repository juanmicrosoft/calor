#!/usr/bin/env python3
"""0.24 G2 (#1421): the verifier determinism protocol — protocol validator and decider.

The protocol is tests/TestData/DeterminismProtocol/protocol.json; its case registry is cases.json.
This module holds the validator (codes D003-D014 and D016), the value rules that turn one test
invocation into registered case values, and the agreement decider, which compares the values of
every attempt byte for byte. The execution machinery (workflow, environment check, attempt runner)
is scripts/determinism_runner.py and .github/workflows/determinism-protocol.yml.

#1584 (0.26 release contract, #1548) moved the protocol here from the archived evidence tree and removed its
governance: the freeze and amendment log (D001), the 0.24 evidence-contract link (D002, the contract
rows of D003, the inventory check of D010), the compute budget (D008), and the hash freeze of the
packet and harness (D015). Every structural check of the protocol against the tree (including the
workflow-part digests and the shard-step script pins, which catch a negated or skipped command), and
D016's check that a change does not weaken the protocol on protected main, stay.

  validate [--baseline-ref REF]   fail closed on protocol defects; with a baseline,
                                  also on changes that weaken the protocol
  decide --records DIR --execution-id ID --run-id ID --commit SHA --mode M --out FILE

Nothing here retries, normalizes a compared value, or converts a missing value to agreement.
"""
from __future__ import annotations

import argparse
from collections import Counter
import hashlib
import json
import ntpath
import posixpath
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PACKET = "tests/TestData/DeterminismProtocol"
PROTOCOL, CASES = (f"{PACKET}/{n}" for n in ("protocol.json", "cases.json"))
Z3_CONSUMERS = "eng/z3-consumers.json"
ORACLE_REPORT = "bench/phase0-agent-native/verifier-runtime-differential.json"
HARNESS = "scripts/determinism_protocol.py"
RECORDER = "tests/Calor.Verification.Tests/VerifierRuntimeDifferential/DeterminismRecord.cs"
# Instrumentation call sites that must stay in the oracle's test code (D014).
CALL_SITES = {"tests/Calor.Verification.Tests/VerifierRuntimeDifferential/DifferentialGate.cs": ["DeterminismRecord.WriteCells(results);"],
              "tests/Calor.Verification.Tests/VerifierRuntimeDifferential/VerifierRuntimeDifferentialTests.cs":
                  ['DeterminismRecord.WriteGenerated("verifier-runtime-differential.json"', 'DeterminismRecord.WriteGenerated("verifier-runtime-differential.md"'],
              "tests/Calor.Verification.Tests/ContractTranslatorSemanticsVersionGuardTests.cs": [
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v3"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v17"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v18"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v19"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v20"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v21"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v22"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v23"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v24"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v25"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v26"',
                  'DeterminismRecord.WriteGenerated(\n            "translator-fixture-v27"',
                  "RecordHistoricalTranslator();"],
              "scripts/determinism_runner.py": [
                  'str(ROOT / "scripts/registered_ledger_historical_replay.py")',
                  '"translator", "--record-dir", str(historical)'],
              "scripts/registered_ledger_historical_replay.py": [
                  "verify_result(result, TRANSLATOR_TEST, strict=True)",
                  'replay_translator(args.record_dir / "v4", v2_record=args.record_dir)',
                  'replay_translator(args.record_dir / "v17", v2_record=args.record_dir, v4_record=args.record_dir / "v4")',
                  'replay_translator(args.record_dir / "v18", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17")',
                  'replay_translator(args.record_dir / "v19", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18")',
                  'replay_translator(args.record_dir / "v20", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19")',
                  'replay_translator(args.record_dir / "v21", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20")',
                  'replay_translator(args.record_dir / "v22", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",\n                              v21_record=args.record_dir / "v21")',
                  'replay_translator(args.record_dir / "v23", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",\n                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22")',
                  'replay_translator(args.record_dir / "v24", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",\n                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22",\n                              v23_record=args.record_dir / "v23")',
                  'replay_translator(args.record_dir / "v25", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",\n                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22",\n                              v23_record=args.record_dir / "v23", v24_record=args.record_dir / "v24")',
                  'replay_translator(args.record_dir / "v26", v2_record=args.record_dir, v4_record=args.record_dir / "v4",\n                              v17_record=args.record_dir / "v17", v18_record=args.record_dir / "v18",\n                              v19_record=args.record_dir / "v19", v20_record=args.record_dir / "v20",\n                              v21_record=args.record_dir / "v21", v22_record=args.record_dir / "v22",\n                              v23_record=args.record_dir / "v23", v24_record=args.record_dir / "v24",\n                              v25_record=args.record_dir / "v25")']}
CELL_FIELDS = {"id": str, "formId": str, "category": str, "position": str, "nestingDepth": int, "polarity": str, "solverStatus": str,
               "runtimeVerdict": str, "guardForced": bool, "elidedWhenEnabled": bool, "solverHandled": bool, "mismatch": bool,
               "detail": (str, type(None))}
MODES = {"execution", "control"}


def parse_workflow(text: str) -> dict:
    """Minimal parser for the GitHub workflow subset the gates use (no YAML library is available):
    jobs at indent 2, job keys at 4, steps as '- ' items at 6 with keys at 8, block scalars kept.
    Returns {job: {"keys": {key: value}, "steps": [{key: value}]}}."""
    lines, jobs, i = text.splitlines(), {}, 0
    while i < len(lines) and lines[i] != "jobs:":
        i += 1
    job = step = None
    while i + 1 < len(lines):
        i += 1
        line = lines[i]
        indent, body = len(line) - len(line.lstrip(" ")), line.strip()
        if not body or body.startswith("#") or indent == 0:
            continue
        if indent == 2 and body.endswith(":"):
            job, step = jobs.setdefault(body[:-1], {"keys": {}, "steps": []}), None
            continue
        if job is None:
            continue
        if indent == 6 and body.startswith("- "):
            step = {}
            job["steps"].append(step)
            body, indent = body[2:], 8
        target = step if indent == 8 and step is not None else job["keys"] if indent == 4 else None
        if target is None:
            continue
        match = re.match(r"^([A-Za-z0-9_-]+):(?: (.*))?$", body)
        if match is None:  # quoted keys, flow mappings, anchors, merge keys: never silently ignored
            target.setdefault("__unparsed__", []).append(body)
            continue
        key, value = match.group(1), (match.group(2) or "").strip()
        if key == "steps" and target is job["keys"]:
            continue
        if value in ("|", ">-", ">", "|-") or value == "":
            block = []
            while i + 1 < len(lines) and (not lines[i + 1].strip() or len(lines[i + 1]) - len(lines[i + 1].lstrip(" ")) > indent):
                i += 1
                block.append(lines[i])
            width = min((len(b) - len(b.lstrip(" ")) for b in block if b.strip()), default=0)
            block = [b[width:].rstrip() for b in block]
            value = (" ".join(b for b in block if b) if value.startswith(">") else "\n".join(block).strip("\n")) if value else "\n".join(block)
        target[key] = value.strip("'\"") if value[:1] in "'\"" and value[-1:] == value[:1] else value
    return jobs


def shell_commands(script: str) -> list[tuple[int, str]]:
    """Logical commands of a bash script with their nesting depth (if/for/while/case/{/( blocks);
    heredoc bodies and comments are skipped."""
    out, depth, heredoc, pending = [], 0, None, ""
    for raw in script.splitlines():
        if heredoc is not None:
            heredoc = None if raw.strip() == heredoc else heredoc
            continue
        line = pending + raw.strip()
        if line.endswith("\\"):
            pending = line[:-1] + " "
            continue
        pending = ""
        if not line or line.startswith("#"):
            continue
        tag = re.search(r"<<-?\s*'?\"?([A-Za-z_]+)'?\"?", line)
        heredoc = tag.group(1) if tag else None
        first = re.split(r"[\s;]", line, 1)[0]
        if first in ("fi", "done", "esac", "}", ")") or line.startswith(")"):
            depth -= 1
        out.append((depth, line))
        opens = first in ("if", "for", "while", "until", "case", "{", "(") or line.startswith("(") or line.endswith(("{", "("))
        closes = bool(re.search(r"(;|\s)(fi|done|esac)$", line)) or (line.endswith("}") and "{" in line and first != "}")
        depth += 1 if opens and not closes else 0
    return out


def top_level_ok(script: str, command: str) -> bool:
    """The command is an unconditional top-level line after an effective 'set -euo pipefail',
    with no operator that can swallow its status and nothing before it that disables errexit or exits."""
    cmds = shell_commands(script)
    if not cmds or cmds[0] != (0, "set -euo pipefail"):
        return False
    for depth, line in cmds[1:]:
        if line == command:
            return depth == 0
        if depth == 0 and re.match(r"^(exit|return|set \+[a-z]*e|trap\b.*\bERR\b)", line):
            return False
    return False


def home_safe(source: str) -> bool:
    """The harness never touches the real home directory (it isolates HOME under the job temp dir):
    no home-directory lookup, user expansion, or read of the HOME or USERPROFILE variables."""
    return not re.search(r"Path\.home\(|expanduser\(|getenv\(\s*['\"](HOME|USERPROFILE)|environ(\.get\(|\[)\s*['\"](HOME|USERPROFILE)", source)


def check_gates(protocol, text) -> list[str]:
    """D014 structural check of every registered gate step (protocol.json gates)."""
    problems, parsed = [], {}
    gates = protocol.get("gates", {})
    always = re.compile(r"always\(\)|failure\(\)|cancelled\(\)")
    for gate in gates.get("steps", []) + gates.get("shardSteps", []):
        wf = parsed.setdefault(gate["workflow"], parse_workflow(text(gate["workflow"])))
        job = wf.get(gate["job"])
        where = f"{gate['workflow']} {gate['job']} '{gate['step']}'"
        # #1749: a gate that gathers other jobs' reports must run when one of them failed, or the
        # required check would report a skipped job, which GitHub counts as passing. It registers
        # jobIf "always()" and its job must carry exactly that; any other job condition is refused.
        job_if = gate.get("jobIf")
        if job is None or {"continue-on-error", "__unparsed__"} & set(job["keys"]) \
                or job_if not in (None, "always()") or job["keys"].get("if") != job_if:
            problems.append(f"{where}: job missing, conditional, or allowed to fail")
            continue
        names = [s.get("name") for s in job["steps"]]
        if names.count(gate["step"]) != 1:
            problems.append(f"{where}: not exactly one step with this name")
            continue
        index = names.index(gate["step"])
        step, script = job["steps"][index], job["steps"][index].get("run", "")
        if set(step) - {"name", "run", "env"} or step.get("shell", "bash") != "bash":
            problems.append(f"{where}: step has a condition, continue-on-error, a shell override, or is not a run step")
        if any(a not in names[:index] for a in gate.get("after", [])):
            problems.append(f"{where}: a required earlier step is missing or after it")
        for later in job["steps"][index + 1:]:
            if always.search(later.get("if", "")) and not later.get("uses", "").startswith("actions/upload-artifact@") \
                    and later.get("name") not in gates.get("alwaysAllowed", []):
                problems.append(f"{where}: later step '{later.get('name')}' runs after a failure and is not registered")
        if "script" in gate:
            lines = [ln for ln in script.splitlines() if ln.strip()]
            if lines != gate["script"] or any(not top_level_ok(script, c) for c in gate.get("commands", [])):
                problems.append(f"{where}: script differs from the frozen script or a gate command is not top-level")
        else:
            if "scriptPath" in gate:
                # #1666: the step is exactly one call of a checked-in script, with no inline shell, and
                # nothing in the job or workflow (env, defaults) can change how bash runs it. The checks
                # below then apply to the script file. The test host's TRX files are checked per part
                # by check_trx.py in "Enforce test inventory", so a script that skips or masks its tests
                # fails there even after a re-pin.
                if set(step) != {"name", "run"} or script != gate.get("run") \
                        or gate.get("run") != f'bash {gate["scriptPath"]} "${{{{ matrix.name }}}}" "${{{{ matrix.project }}}}"':
                    problems.append(f"{where}: shard step is not exactly `{gate.get('run')}` with no other key")
                if {"env", "defaults"} & set(job["keys"]) or re.search(r"(?m)^(env|defaults):", text(gate["workflow"])):
                    problems.append(f"{where}: the job or workflow sets env or defaults, which can change how the shard script runs")
                try:
                    script = text(gate["scriptPath"])
                except OSError:
                    problems.append(f"{where}: shard script {gate['scriptPath']} does not exist")
                    continue
            cmds = shell_commands(script)
            if gate.get("scriptSha256") != sha256_bytes("\n".join(ln for ln in script.splitlines() if ln.strip()).encode("utf-8")):
                problems.append(f"{where}: shard script differs from its pinned hash")
            # #1666: every trap is a registered one (the sampler cleanup), so `trap 'exit 0' EXIT` cannot turn a
            # failing script into a passing step, and no condition is arithmetic, such as `if (( 0 ))`.
            if any(c.startswith("trap ") and c not in gate.get("traps", []) for _, c in cmds) \
                    or any(re.match(r"^(el)?if\s+(\(\(|let\b)", c) for _, c in cmds):
                problems.append(f"{where}: shard script sets an unregistered trap or uses an arithmetic condition")
            # #1584 review round 2: the step must run exactly its registered dotnet test commands, and nothing may
            # end it before the last one, negate a command, or put a test behind a constant or negated condition.
            tests = [c for _, c in cmds if c.startswith("dotnet test ")]
            if not gate.get("testCommands") or tests != gate["testCommands"]:
                problems.append(f"{where}: shard dotnet test commands differ from the registered testCommands")
            last = max((i for i, (_, c) in enumerate(cmds) if c.startswith("dotnet test ")), default=-1)
            # Round 3: no loop wrapper at all (the registered scripts loop only with `for`), no condition comparing two
            # literals, and no ERR trap (it can turn a failing test into a successful step).
            constant = r"\[\[?\s+([^\s$`]+)\s+(=|==|!=|-eq|-ne|-lt|-gt|-le|-ge)\s+([^\s$`]+)\s+\]\]?"
            if any(re.match(r"^(exit|return)(\s+0)?\s*(;|$)", c) or (i < last and re.match(r"^(exit|return)\b", c))
                   or c.startswith("!") or re.match(r"^(el)?if\s+(!|false\b|true\b|:(\s|;))", c)
                   or re.match(r"^(while|until)\b", c) or re.match(rf"^(el)?if\s+{constant}", c)
                   or (c.startswith("trap ") and re.search(r"\bERR\b", c)) for i, (_, c) in enumerate(cmds)):
                problems.append(f"{where}: shard script ends early, negates a command, loops, traps ERR, or guards a test with a constant condition")
            masked = any(re.search(r"\|\|\s*(true|:|exit 0)\b|^set \+[a-z]*e", c) and not c.startswith("trap ") for _, c in cmds)
            if not cmds or cmds[0] != (0, "set -euo pipefail") or masked or not any("dotnet test" in c for _, c in cmds):
                problems.append(f"{where}: shard script lacks set -euo pipefail, runs no dotnet test, or masks a status")
    return problems


WORKFLOW, RUNNER = ".github/workflows/determinism-protocol.yml", "scripts/determinism_runner.py"
DECIDE_IF = "always() && needs.plan.result == 'success'"
WORKFLOW_PARTS = {  # SHA-256 (16 hex) of each job's keys (index 0) and each step, as parse_workflow reads them; a reviewed
    # change to the workflow updates this table (#1584: plan:3 for the plan step without main's validator)
    "plan:0": "5a48c415c7fc964b", "plan:1": "2db9c7c8a7174f79", "plan:2": "1f8548f9a3cb9cae", "plan:3": "8ba4c21af8e7f7c4",
    "attempts:0": "95c5a75705cbffaf", "attempts:1": "2db9c7c8a7174f79", "attempts:2": "664d96a21de47fa7", "attempts:3": "39bc936fd2af1aad",
    "attempts:4": "1b3c075981f376c2", "attempts:5": "871788616e61c5e0", "attempts:6": "ab7077183f82fb38", "attempts:7": "a841980fb7493496",
    "attempts:8": "526ff9b79dab0c0c", "attempts:9": "0d3233caf79b9ded", "decide:0": "f998a4391dcc9b1a", "decide:1": "2db9c7c8a7174f79",
    "decide:2": "664d96a21de47fa7", "decide:3": "d2835a355d99568d", "decide:4": "88f16bb61829ff93", "decide:5": "86288b3699fae02e",
}
ISOLATE = "Isolate the home directory and refuse a re-run"
JOB_SHAPE = {  # job -> (job keys compared exactly, [(step name, required runner command or action, if)])
    "plan": ({"runs-on": "ubuntu-24.04", "timeout-minutes": "planJobTimeoutMinutes"},
             [(ISOLATE, None, None), ("Checkout code", "actions/checkout@v4", None),
              ("Validate and plan the run", "plan", None)]),
    "attempts": ({"needs": "plan", "name": "attempts (${{ matrix.env }} job ${{ matrix.job }})", "runs-on": "${{ matrix.runner }}",
                  "timeout-minutes": "${{ matrix.timeout }}"},
                 [(ISOLATE, None, None), ("Checkout code", "actions/checkout@v4", None),
                  ("Install the pinned SDK into a private root", "install-sdk", None),
                  ("Bootstrap verified Z3 assets", "./.github/actions/bootstrap-z3", None),
                  ("Check and record the environment", "env-check", None), ("Build the registered test hosts", None, None),
                  ("Run every attempt of this job", "run-job", None), ("Record attempts that did not run", "fill-missing", "always()"),
                  ("Upload attempt records", "actions/upload-artifact@v4", "always()")]),
    "decide": ({"needs": "[plan, attempts]", "if": DECIDE_IF, "runs-on": "ubuntu-24.04", "timeout-minutes": "decideJobTimeoutMinutes"},
               [(ISOLATE, None, None), ("Checkout code", "actions/checkout@v4", None),
                ("Download every attempt record", "actions/download-artifact@v4", None),
                ("Decide agreement under the frozen rule", "decide", None),
                ("Upload the result record", "actions/upload-artifact@v4", "always()")]),
}


def _block(lines, key, indent) -> list[str]:
    if key not in lines:
        return []
    out = []
    for ln in lines[lines.index(key) + 1:]:
        if ln.strip() and len(ln) - len(ln.lstrip()) <= indent:
            break
        if ln.strip():
            out.append(ln)
    return out


def workflow_problems(text: str, protocol) -> list[str]:
    """D013 structure of the registered workflow: dispatch only with exactly the registered inputs; the
    three jobs with their registered keys, steps, order, runner commands, and timeouts; fail-fast false;
    nothing that can mask a status; no YAML form the minimal parser does not read."""
    problems, lines = [], [ln for ln in text.splitlines() if not ln.lstrip().startswith("#")]
    top = [ln for ln in lines if ln and not ln.startswith(" ")]
    if sorted(t.split(":")[0] for t in top) != sorted(["name", "run-name", "on", "permissions", "concurrency", "jobs"]) or "on:" not in top:
        problems.append(f"top-level keys differ from the registered set: {top}")
    triggers = [ln.strip() for ln in _block(lines, "on:", 0) if len(ln) - len(ln.lstrip()) == 2]
    if triggers != ["workflow_dispatch:"]:
        problems.append(f"triggers must be exactly workflow_dispatch (no automatic trigger): {triggers}")
    if [ln.strip() for ln in _block(lines, "    inputs:", 4)] != ["mode:", "type: choice", "options: [control, execution]", "required: true",
                                                               "execution_id:", "type: string", "required: true"]:
        problems.append("inputs must be exactly mode (choice of control, execution) and execution_id")
    if sorted(ln.strip() for ln in _block(lines, "permissions:", 0)) != ["actions: read", "contents: read"]:
        problems.append("permissions must be exactly contents: read and actions: read")
    if [ln.strip() for ln in _block(lines, "concurrency:", 0)] != ["group: determinism-protocol", "cancel-in-progress: false"]:
        problems.append("concurrency must be one global group that never cancels a run in progress")
    if re.search(r"continue-on-error|\|\||set \+[a-z]*e\b|<<:|:\s+[&*!]\w|^\s*-\s+[&*!]\w|:\s+\{(?!\{)|\s#|^---|^\.\.\.", re.sub(r"\$\{\{.*?\}\}", "", "\n".join(lines)), re.M):
        problems.append("a status can be masked (continue-on-error, ||, set +e) or the file uses YAML the checker does not read")
    jobs, budget = parse_workflow(text), protocol["budget"]
    if sorted(jobs) != sorted(JOB_SHAPE):
        return problems + [f"jobs must be exactly plan, attempts, decide: {sorted(jobs)}"]
    for name, (keys, steps) in JOB_SHAPE.items():
        job = jobs[name]
        want = {k: str(budget[v]) if v in budget else v for k, v in keys.items()}
        got = {k: v for k, v in job["keys"].items() if k not in ("outputs", "strategy", "defaults", "env")}
        if got != want:
            problems.append(f"job {name}: keys {got} differ from {want}")
        if [s.get("name") for s in job["steps"]] != [s[0] for s in steps]:
            problems.append(f"job {name}: steps differ from the registered steps")
            continue
        for step, (sname, command, condition) in zip(job["steps"], steps):
            run, uses = step.get("run", ""), step.get("uses", "")
            used = uses if uses else next(iter(re.findall(r"scripts/determinism_runner\.py (\S+)", run)), None)
            if "__unparsed__" in step or step.get("if") != condition or (command and used != command) or (uses and run) \
                    or (run and not run.startswith("set -euo pipefail\n")) or (not command and (uses or "determinism_runner" in run)) \
                    or len(re.findall(r"determinism_runner\.py", run)) > 1 or "timeout-minutes" in step:
                problems.append(f"job {name} step {sname!r}: command, condition, or form differs from the registration")
    strategy = [ln.strip() for ln in jobs["attempts"]["keys"].get("strategy", "").splitlines() if ln.strip()]
    if strategy != ["fail-fast: false", "matrix: ${{ fromJSON(needs.plan.outputs.matrix) }}"]:
        problems.append(f"attempts strategy must be exactly fail-fast false with the plan matrix: {strategy}")
    if 'test "$GITHUB_RUN_ATTEMPT" = 1' not in jobs["plan"]["steps"][0].get("run", "") or \
            len({j["steps"][0].get("run") for j in jobs.values()}) != 1:
        problems.append(f"every job must start with the same '{ISOLATE}' step")
    # Every job's keys and every step (script, action inputs, env, condition) are frozen line for line, so an
    # unconditional command cannot be negated, skipped, looped, or retried without amending this table.
    digests = {f"{n}:{i}": sha256_bytes(json.dumps(part, sort_keys=True).encode("utf-8"))[:16]
               for n, job in jobs.items() for i, part in enumerate([job["keys"]] + job["steps"])}
    if digests != WORKFLOW_PARTS:
        problems.append(f"job keys or step bodies differ from the registered ones: {sorted(k for k in digests.keys() | WORKFLOW_PARTS.keys() if digests.get(k) != WORKFLOW_PARTS.get(k))}")
    return problems



def _inside(path, roots) -> bool:
    if not isinstance(path, str) or not path or not roots:
        return False
    pm = ntpath if re.match(r"^[A-Za-z]:[\\/]", roots[0]) else posixpath
    norm = pm.normcase(pm.normpath(path))
    return any(norm == r or norm.startswith(r.rstrip(pm.sep) + pm.sep) for r in (pm.normcase(pm.normpath(x)) for x in roots))


def judge(protocol, env: dict, observed, commit: str) -> list[str]:
    """Environment violations of one job's observations (run by env-check and again by the decider)."""
    o, tc, v = observed if isinstance(observed, dict) else {}, protocol["toolchain"], []
    roots = [r for r in o.get("dotnetRoots") or [] if isinstance(r, str)]
    sdks = [re.match(r"^(\S+) \[(.+)\]$", s) if isinstance(s, str) else None for s in o.get("sdks") or []]
    runtimes = [re.match(r"^(\S+) (\S+) \[(.+)\]$", s) if isinstance(s, str) else None for s in o.get("runtimes") or []]
    if not sdks or not runtimes or None in sdks + runtimes:
        return ["SDK or runtime listing missing or unreadable"]
    netcore = [m.group(2) for m in runtimes if m.group(1) == "Microsoft.NETCore.App"]
    if [m.group(1) for m in sdks] != [tc["sdk"]] or o.get("dotnetVersion") != tc["sdk"]:
        v.append(f"SDKs {[m.group(1) for m in sdks]} (dotnet --version {o.get('dotnetVersion')}) are not exactly {tc['sdk']}")
    if netcore != [tc["runtime"]]:
        v.append(f"Microsoft.NETCore.App runtimes {netcore} are not exactly {tc['runtime']}")
    if not _inside(o.get("dotnetPath"), roots) or not all(_inside(m.group(m.lastindex), roots) for m in sdks + runtimes):
        v.append(f"dotnet {o.get('dotnetPath')} or an SDK or runtime is outside the private root {roots}")
    if (o.get("runnerOs"), o.get("runnerArch")) != (env["runnerOs"], env["runnerArch"]):
        v.append(f"runner {o.get('runnerOs')}/{o.get('runnerArch')} is not {env['runnerOs']}/{env['runnerArch']}")
    if o.get("logicalProcessors") != env["logicalProcessors"]:
        v.append(f"{o.get('logicalProcessors')} logical processors, registered {env['logicalProcessors']}")
    memory = o.get("memoryBytes")
    if not isinstance(memory, int) or memory < 0.9 * env["memoryGiB"] * 2 ** 30:
        v.append(f"physical memory {memory} bytes is below 90% of {env['memoryGiB']} GiB")
    rid = next(r for r in load(ROOT, Z3_CONSUMERS)["supportedRids"] if r["rid"] == env["rid"])
    pins = {p[1]: p[0] for p in (ln.split() for ln in (ROOT / ".github/z3-binaries-4.15.7.sha256").read_text(encoding="utf-8").splitlines()
                                 if ln.strip() and not ln.startswith("#")) if len(p) == 3}
    if o.get("z3") != {a: pins[a] for a in (rid["asset"], "Microsoft.Z3.dll")}:
        v.append(f"Z3 assets {o.get('z3')} differ from their pins")
    for key, want in (("commit", commit), ("autocrlf", "false"), ("dirty", ""), ("runAttempt", "1"), ("userProfileFollowsIsolatedHome", True)):
        if o.get(key) != want:
            v.append(f"{key} is {o.get(key)!r}, required {want!r}")
    if not all(isinstance(o.get(k), str) and o.get(k) for k in ("imageOs", "imageVersion")):
        v.append("the runner image (ImageOS, ImageVersion) is not recorded")
    return v


def harness_digest(root: Path) -> str:
    """Bind the runner, validator, workflow, and historical execution helpers to each record."""
    paths = (HARNESS, RUNNER, WORKFLOW, "scripts/registered_ledger_historical_replay.py",
             "scripts/ppe1_historical_replay.py")
    return sha256_bytes("\n".join(f"{rel} {sha256_file(root / rel)}" for rel in paths).encode("utf-8"))


ATTEMPT_STATUSES = ["completed", "timeout", "crash", "infrastructure-failure", "environment-violation", "invalid"]
VALUE_STATUSES = {"completed", "timeout", "crash"}
CASE_CLASSES = ["AGREE-PASS", "AGREE-FAIL", "DISAGREE", "INCOMPLETE"]
VERDICT_ORDER = ["INVALID", "NON-DETERMINISTIC", "FAILING", "INCOMPLETE", "DETERMINISTIC"]
MIN_ATTEMPTS_PER_ENVIRONMENT = 30
ORACLE_PROFILES = {"verification-full", "oracle-isolated"}
POSITIONS, POLARITIES, MAX_DEPTH = ["precondition", "postcondition", "obligation"], ["provable", "refutable"], 3
PROFILE_KEYS = {"profile", "status", "exitCode", "seconds", "calorCacheExisted", "invocation", "tests", "cells",
                "artifacts", "unregistered"}
FILL_VALUES = {"Missing", "Timeout", "Crash"}
# Amendment 1.5.0: the reason the runner records when its own job deadline cut an invocation.
HARNESS_CUT_REASON = "the job deadline cut an invocation"

CELL_VALUE = re.compile(r"^[0-9a-f]{32}\|[01]$")
SHA = re.compile(r"^[0-9a-f]{64}$")


def load(root: Path, rel: str):
    return json.loads((root / rel).read_text(encoding="utf-8"))


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    return sha256_bytes(path.read_bytes())


def cell_digest(cell: dict) -> str:
    canonical = json.dumps(cell, sort_keys=True, separators=(",", ":"), ensure_ascii=False)
    return sha256_bytes(canonical.encode("utf-8"))[:32]


def env_by_id(protocol) -> dict:
    return {e["id"]: e for e in protocol["environments"]}


def profile_by_id(protocol) -> dict:
    return {p["id"]: p for p in protocol["profiles"]}


def selection(profile, cases) -> dict[str, int]:
    """Registered test names (with multiplicity) a profile must report."""
    names = {t["name"]: t["multiplicity"] for t in cases["groups"][profile["group"]]["tests"]}
    return names if profile["select"] == "all" else {n: names.get(n, 0) for n in profile["select"]}


def profile_artifacts(profile, cases) -> list[dict]:
    return [a for a in cases["artifacts"] if profile["id"] in a["profiles"]]


def derive_cells(report: dict) -> list[dict]:
    """The F-4 generator's case order: form, then position, then depth, then polarity."""
    cells = []
    for form in (f for f in report["forms"] if f["applicable"]):
        for position in POSITIONS:
            for depth in range(1, MAX_DEPTH + 1):
                for polarity in POLARITIES:
                    cells.append({"id": f"case-{len(cells) + 1:06d}", "formId": form["id"], "position": position,
                                  "nestingDepth": depth, "polarity": polarity})
    return cells


def profile_keys(profile, cases) -> list[str]:
    """Every case key one invocation of a profile contributes to."""
    keys = [f"invocation:{profile['id']}"]
    if profile["select"] == "observed":
        return keys
    keys += [f"test:{profile['group']}:{n}" for n in selection(profile, cases)]
    if profile["oracle"]:
        keys += [f"cell:{c['id']}" for c in cases["cells"]["ids"]]
    return keys + [f"artifact:{a['name']}" for a in profile_artifacts(profile, cases)]


def case_universe(protocol, cases) -> set[str]:
    profiles = profile_by_id(protocol)
    return {k for e in protocol["environments"] for pid in e["profiles"] if pid in profiles
            for k in profile_keys(profiles[pid], cases)}


def contribution_matrix(protocol, cases) -> dict[str, int]:
    """Expected contributions per case per execution, with test multiplicity folded in."""
    profiles, per = profile_by_id(protocol), protocol["runPlan"]["jobsPerEnvironment"] * protocol["runPlan"]["attemptsPerJob"]
    matrix: dict[str, int] = {}
    for env in protocol["environments"]:
        for p in (profiles[pid] for pid in env["profiles"] if pid in profiles):
            for k in profile_keys(p, cases):
                mult = selection(p, cases).get(k.split(":", 2)[2], 1) if k.startswith("test:") else 1
                matrix[f"{env['id']}|{k}"] = matrix.get(f"{env['id']}|{k}", 0) + per * mult
    return matrix


def vkey(version: str) -> tuple:
    return tuple(int(x) for x in version.split("."))


LEGACY_PACKET = "/".join(("docs", "plans", "evidence", "g2-1421"))  # where protected main kept it before #1584
# The two calor-first-guard steps that ran main's copy of the validator; #1584 retired them on purpose.
RETIRED_GATES = {(".github/workflows/test.yml", "calor-first-guard", "Fetch main's determinism protocol validator (#1421)"),
                 (".github/workflows/test.yml", "calor-first-guard", "Validate the determinism protocol with main's validator (#1421)")}


def gates_weakened(old_p, protocol) -> bool:
    """D016: every gate on protected main is still registered under the same workflow, job and step, with
    every earlier step it required, every command and script line it had, and (shard steps) every registered
    dotnet test command and its scriptSha256. A gate may gain lines. A shard step's script may change only when
    the gate names the pin it replaces (repinnedFrom equal to main's scriptSha256), so the change is deliberate
    and visible in review; D014 still checks the new script's test commands and structure. The gates #1584
    retired (RETIRED_GATES) are not required."""
    retired = {step for _, _, step in RETIRED_GATES}
    for kind in ("steps", "shardSteps"):
        new = {(g["workflow"], g["job"], g["step"]): g for g in protocol.get("gates", {}).get(kind, [])}
        for old in old_p.get("gates", {}).get(kind, []):
            if (old["workflow"], old["job"], old["step"]) in RETIRED_GATES:
                continue
            now = new.get((old["workflow"], old["job"], old["step"]))
            if now is None:
                return True
            repinned = old.get("scriptSha256") == now.get("scriptSha256") or now.get("repinnedFrom") == old.get("scriptSha256")
            # #1666: a shard step moved once from inline shell to a checked-in script (scriptPath). Its
            # dotnet test commands then name the script's variables, not matrix expressions, so that one
            # re-pinned move may replace them; D014 checks the new ones. Afterwards the step stays that call.
            moved = "scriptPath" in now and "scriptPath" not in old and repinned
            if not set(old.get("after", [])) - retired <= set(now.get("after", [])) \
                    or not set(old.get("commands", [])) <= set(now.get("commands", [])) \
                    or not set(old.get("script", [])) <= set(now.get("script", [])) \
                    or (not moved and not set(old.get("testCommands", [])) <= set(now.get("testCommands", []))) \
                    or ("scriptPath" in old and (old["scriptPath"], old.get("run")) != (now.get("scriptPath"), now.get("run"))) \
                    or not set(now.get("traps", [])) <= set(old.get("traps", now.get("traps", []))) \
                    or not repinned:
                return True
    return False


def validate(root: Path, protocol=None, cases=None, texts=None, baseline=None) -> list[tuple[str, str]]:
    """texts maps a repository-relative path to replacement text (negative controls only).
    baseline is (protocol, cases) as registered on protected main, when one exists."""
    def text(rel):
        return texts[rel] if texts and rel in texts else (root / rel).read_text(encoding="utf-8")

    protocol = protocol if protocol is not None else load(root, PROTOCOL)
    cases = cases if cases is not None else load(root, CASES)
    v: list[tuple[str, str]] = []

    def add(code, message):
        v.append((code, message))

    semver = re.compile(r"^\d+\.\d+\.\d+$")
    envs, profiles = protocol.get("environments", []), profile_by_id(protocol)
    env_ids, by_env = [e.get("id") for e in envs], env_by_id(protocol)
    universe = case_universe(protocol, cases)
    # D003 determinism rows: each maps registered cases to registered environments that run them.
    rows = {r["id"]: r for r in protocol.get("determinismRows", [])}
    for row in rows.values():
        if not row.get("cases") or not set(row.get("environments", [])) <= set(env_ids):
            add("D003", f"row {row['id']} has no cases or names an unregistered environment")
        for key in row.get("cases", []):
            if key != "cell:*" and key not in universe:
                add("D003", f"row {row['id']} maps to unregistered case {key}")
            for eid in row.get("environments", []):
                if eid in by_env and not any((key == "cell:*" and profiles[p]["oracle"]) or key in profile_keys(profiles[p], cases)
                                             for p in by_env[eid]["profiles"] if p in profiles):
                    add("D003", f"row {row['id']} case {key} is not run on {eid}")

    # D004 environments: every supported RID, pinned labels, resources, both oracle profiles.
    z3c = load(root, Z3_CONSUMERS)
    if len(set(env_ids)) != len(env_ids) or {e.get("rid") for e in envs} != {r["rid"] for r in z3c["supportedRids"]}:
        add("D004", "environments must be unique and cover exactly the supported RIDs in eng/z3-consumers.json")
    for e in envs:
        required = ["id", "rid", "runner", "runnerOs", "runnerArch", "logicalProcessors", "memoryGiB", "profiles", "jobTimeoutMinutes"]
        if any(e.get(k) in (None, "", []) for k in required) or "latest" in e["runner"] \
                or not ORACLE_PROFILES <= set(e["profiles"]) or not set(e["profiles"]) <= set(profiles):
            add("D004", f"environment {e.get('id')} lacks a field, floats its runner label, or misses an oracle profile")
    if any(not any(pid in e.get("profiles", []) for e in envs) for pid in profiles):
        add("D004", "a profile runs in no environment")

    # D005 toolchain.
    tc, gj = protocol.get("toolchain", {}), json.loads(text("global.json"))["sdk"]
    sdk, runtime = str(tc.get("sdk", "")), str(tc.get("runtime", ""))
    if not semver.match(sdk) or not semver.match(runtime) or tc.get("globalJson") != {"version": gj["version"], "rollForward": gj["rollForward"]} \
            or sdk.split(".")[:2] != gj["version"].split(".")[:2] or vkey(sdk) < vkey(gj["version"]) or runtime.split(".")[:2] != sdk.split(".")[:2]:
        add("D005", "toolchain must pin exact SDK and runtime versions within global.json's band")

    # D006 Z3 pins, seed, and per-case timeout match the tree.
    z3 = protocol.get("z3", {})
    if z3.get("version") != z3c["z3Version"] or any(not (root / p["path"]).exists() or sha256_file(root / p["path"]) != p["sha256"]
                                                     for p in z3.get("pins", [])):
        add("D006", "Z3 version or a pin file differs from its registered value")
    for key in ("randomSeed", "perCaseTimeoutMs"):
        item = z3.get(key, {})
        if item.get("pattern", "\0") not in text(item.get("source", HARNESS)) or str(item.get("value")) not in item.get("pattern", ""):
            add("D006", f"z3.{key} does not match {item.get('source')}")

    # D007 run plan, agreement rate, retries, timeouts.
    rp, rt = protocol.get("runPlan", {}), protocol.get("retryPolicy", {})
    jobs, attempts = rp.get("jobsPerEnvironment", 0), rp.get("attemptsPerJob", 0)
    if not (isinstance(jobs, int) and isinstance(attempts, int) and jobs >= 2 and jobs * attempts >= MIN_ATTEMPTS_PER_ENVIRONMENT) \
            or rp.get("earlyStop") is not False or protocol.get("agreement", {}).get("requiredAgreementRate") != 1.0 \
            or rt.get("retriesPerAttempt") != 0 or rt.get("rerunJobs") is not False or rt.get("reexecuteCommit") is not False \
            or any(not isinstance(p.get("processTimeoutMinutes"), int) or p["processTimeoutMinutes"] <= 0 for p in profiles.values()):
        add("D007", f"run plan needs >= 2 jobs and >= {MIN_ATTEMPTS_PER_ENVIRONMENT} attempts per environment, rate 1.0, "
                    "no early stop, no retry or re-execution, and positive process timeouts")

    # D009 no normalization of compared values.
    ag = protocol.get("agreement", {})
    if ag.get("normalizationRules") != []:
        add("D009", "normalizationRules must be empty")
    for proj in ag.get("projections", []):
        dropped = " ".join(proj.get("dropped", [])).lower()
        if any(w in dropped for w in ("outcome", "testname", "crlf", "line ending", "whitespace", "newline")) \
                or set(proj.get("dropped", [])) & set(proj.get("kept", [])) or (proj.get("source") == "cells.json" and proj.get("dropped")):
            add("D009", f"projection of {proj.get('source')} drops a verdict-bearing field or normalizes text")

    # D010 the case registry.
    for p in profiles.values():
        g = cases.get("groups", {}).get(p.get("group"), {})
        names = [t["name"] for t in g.get("tests", [])]
        classes = tuple(c + "." for c in g.get("classes", [])) or ("",)
        if g.get("project") != p.get("project") or len(names) != len(set(names)) or not names \
                or sum(t["multiplicity"] for t in g["tests"]) != g.get("count") or any(t["multiplicity"] < 1 for t in g["tests"]) \
                or (p["select"] != "all" and (not p["select"] or not set(p["select"]) <= set(names))) \
                or any(not n.startswith(classes) for n in names) or (p.get("filter") == "FROM-CASES") != ("classes" in g):
            add("D010", f"profile {p['id']} or its group does not match the registry")
    derived = derive_cells(json.loads(text(ORACLE_REPORT)))
    if cases.get("cells", {}).get("ids") != derived or cases["cells"].get("count") != len(derived):
        add("D010", "registered cells differ from the cells derived from the committed oracle report")
    reports = [a for a in cases.get("artifacts", []) if "committedPath" in a]
    if any(tuple(a["profiles"]) != tuple(sorted(ORACLE_PROFILES)) or not (root / a["committedPath"]).is_file() for a in reports) or not reports:
        add("D010", "a registered report artifact is missing or is not compared by both oracle profiles")
    for a in (a for a in cases.get("artifacts", []) if "expected" in a):
        if any(part not in text(a["source"]) for part in a["expected"].split("|")) or not set(a["profiles"]) <= set(profiles):
            add("D010", f"artifact {a['name']} expected value does not match {a['source']}")

    # D011 timing-sensitive set: the decider gives it no semantics.
    ts = protocol.get("cases", {}).get("timingSensitiveSet")
    if ts != []:
        add("D011", "timingSensitiveSet must stay empty: the decider gives it no semantics")

    # D012 frozen vocabularies.
    if sorted(protocol.get("attemptStatuses", {})) != sorted(ATTEMPT_STATUSES) or sorted(protocol.get("caseClasses", {})) != sorted(CASE_CLASSES) \
            or protocol.get("executionVerdicts", {}).get("order") != VERDICT_ORDER:
        add("D012", "attempt statuses, case classes, or verdict order differ from the frozen sets")

    # D013 execution machinery: the registered workflow and runner, and no other workflow running the runner.
    wf = protocol.get("workflow", {})
    if wf.get("status") != "registered" or (wf.get("path"), wf.get("runner")) != (WORKFLOW, RUNNER) \
            or not all((root / wf.get(k, "missing")).exists() for k in ("path", "runner")):
        add("D013", "the execution machinery must be the registered workflow and runner")
    else:
        for problem in workflow_problems(text(wf["path"]), protocol):
            add("D013", f"{wf['path']}: {problem}")
        for other in sorted((root / ".github/workflows").glob("*.y*ml")):
            rel = other.relative_to(root).as_posix()
            if rel != wf["path"] and "determinism_runner" in text(rel):
                add("D013", f"{rel} runs the execution machinery outside the registered workflow")

    if any(not home_safe(text(rel)) for rel in (HARNESS, RUNNER)):
        add("D013", "a harness file references the real home directory")

    # D014 every declared gate site still runs the registered command; no runner configuration appeared.
    test_yml, publish = text(".github/workflows/test.yml"), text(".github/workflows/publish-nuget.yml")
    iso = profiles.get("oracle-isolated", {})
    if f"--filter \"{iso.get('filter')}\"" not in test_yml or any(f"project: {p['project']}" not in y for p in profiles.values()
                                                                   for y in (test_yml, publish)):
        add("D014", "a registered gate site no longer runs the registered oracle command or project")
    for problem in check_gates(protocol, text):
        add("D014", problem)
    if any(any((root / p["project"]).parent.glob(g)) for p in profiles.values() for g in ("xunit.runner.json", "*.runsettings")):
        add("D014", "a registered project gained a runner configuration file")
    if any(site not in text(rel) for rel, sites in CALL_SITES.items() for site in sites):
        add("D014", "a DeterminismRecord call site was removed from the oracle's test code")

    # D016 against the protocol on protected main: a change never weakens it.
    if baseline is not None:
        old_p, old_c = baseline
        old_m, new_m = contribution_matrix(old_p, old_c), contribution_matrix(protocol, cases)
        new_cells, new_arts = cases.get("cells", {}).get("ids", []), cases.get("artifacts", [])
        old_rows = {r["id"]: r for r in old_p["determinismRows"]}
        weaker = [name for name, bad in (
            ("cases or contributions removed", any(new_m.get(k, 0) < n for k, n in old_m.items())),
            ("a gate was removed or lost a command, script line, or prerequisite", gates_weakened(old_p, protocol)),
            ("a registered cell or artifact was repurposed", new_cells[:len(old_c["cells"]["ids"])] != old_c["cells"]["ids"]
             or any(a not in new_arts for a in old_c["artifacts"])),
            ("determinism row mapping narrowed", any(not (set(r["cases"]) <= set(rows.get(i, {}).get("cases", []))
                                                         and set(r["environments"]) <= set(rows.get(i, {}).get("environments", [])))
                                                     for i, r in old_rows.items())),
            ("environments removed", not set(env_by_id(old_p)) <= set(env_ids)),
            ("fewer attempts", jobs * attempts < old_p["runPlan"]["jobsPerEnvironment"] * old_p["runPlan"]["attemptsPerJob"]),
            ("determinism rows removed", not set(r["id"] for r in old_p["determinismRows"]) <= set(rows)),
        ) if bad]
        if weaker:
            add("D016", f"the change weakens the protocol on protected main: {', '.join(weaker)}")
    return v


def parse_trx(path: Path) -> tuple[dict[str, list[str]], str]:
    root = ET.parse(path).getroot()
    outcomes: dict[str, list[str]] = {}
    for result in root.findall(".//{*}UnitTestResult"):
        outcomes.setdefault(result.attrib["testName"], []).append(result.attrib.get("outcome", "Missing"))
    summary = root.find("./{*}ResultSummary")
    return outcomes, summary.attrib.get("outcome", "Missing") if summary is not None else "Missing"


def profile_values(profile, cases, outcomes, summary: str, exit_code, timed_out: bool, record_dir: Path | None) -> dict:
    """Turn one invocation's raw output into registered case values. Every observed value is kept;
    only a value that was never observed is filled (Timeout, Crash when no TRX exists, else Missing)."""
    fill = "Timeout" if timed_out else ("Crash" if outcomes is None else "Missing")
    outcomes = outcomes or {}
    result = {"invocation": f"{'timeout' if timed_out else exit_code}|{summary}", "tests": {}, "cells": None, "artifacts": {}, "unregistered": []}
    expected = selection(profile, cases) if profile["select"] != "observed" else {n: len(o) for n, o in outcomes.items()}
    for name, multiplicity in expected.items():
        got = sorted(outcomes.get(name, []))
        if len(got) > multiplicity:
            result["unregistered"].append(f"test:{name} (extra results)")
        result["tests"][name] = ",".join(got + [fill] * (multiplicity - len(got)))
    result["unregistered"] += [f"test:{n}" for n in outcomes if n not in expected]
    if profile["oracle"]:
        registered = {c["id"]: c for c in cases["cells"]["ids"]}
        cells = {cid: fill for cid in registered}
        cell_file = record_dir / "cells.json" if record_dir else None
        seen: set = set()
        for cell in json.loads(cell_file.read_text(encoding="utf-8")) if cell_file and cell_file.exists() else []:
            cid = cell.get("id") if isinstance(cell, dict) else None
            identity = {k: cell.get(k) for k in ("id", "formId", "position", "nestingDepth", "polarity")} if cid else None
            typed = isinstance(cell, dict) and set(cell) == set(CELL_FIELDS) and all(
                isinstance(cell[f], t) and not (t is int and isinstance(cell[f], bool)) for f, t in CELL_FIELDS.items())
            if cid not in registered or identity != registered[cid] or cid in seen or not typed:
                result["unregistered"].append(f"cell:{cid} (unregistered, duplicate, or malformed)")
                if cid in cells:
                    cells[cid] = "Malformed"
            else:
                cells[cid] = f"{cell_digest(cell)}|{1 if cell['mismatch'] else 0}"
            seen.add(cid)
        result["cells"] = cells
    for artifact in profile_artifacts(profile, cases):
        generated = record_dir / "generated" / artifact["name"] if record_dir else None
        result["artifacts"][artifact["name"]] = sha256_file(generated) if generated and generated.exists() else fill
    return result


def _is_pass(key: str, value: str, expected_artifacts: dict[str, str]) -> bool:
    kind, _, rest = key.partition(":")
    if kind == "invocation":
        return value == "0|Completed"
    if kind == "test":
        return all(part == "Passed" for part in value.split(","))
    if kind == "cell":
        return bool(CELL_VALUE.match(value)) and value.endswith("|0")
    return value == expected_artifacts.get(rest)


def _record_problem(r, protocol, cases, mode, envs, shape, expected_commit, run_ids, hashes) -> str | None:
    profiles_all, jobs, attempts = shape
    keys = set(protocol["recordFormats"]["attempt"])
    if set(r) - {"reason"} != keys:
        return "fields differ from recordFormats.attempt"
    if r["schemaVersion"] != 1 or (r["protocolSha256"], r["harnessSha256"]) != hashes or r["protocolVersion"] != protocol["protocolVersion"] \
            or r["mode"] != mode:
        return "made under other protocol or harness bytes, schema, or mode"
    if r["executionId"] not in run_ids or str(r["runId"]) != str(run_ids[r["executionId"]]) or r["commit"] != expected_commit:
        return "not from the registered run or commit"
    if r["environment"] not in envs or r["job"] not in range(1, jobs + 1) or r["attempt"] not in range(1, attempts + 1):
        return "from an unregistered environment, job, or attempt"
    if str(r["runAttempt"]) != "1":
        return "from a re-run job"
    check = r["environmentCheck"]
    if r["status"] not in ATTEMPT_STATUSES or (r["status"] != "infrastructure-failure" and not (
            isinstance(check, dict) and isinstance(check.get("violations"), list) and isinstance(check.get("observed"), dict))) \
            or (r["status"] == "environment-violation") != bool((check or {}).get("violations")):
        return "status inconsistent with its environment check, or no environment attestation"
    expected = [p["id"] for p in profiles_all if mode == "control" or p["id"] in envs[r["environment"]]["profiles"]]
    got = [p.get("profile") for p in r["profiles"]]
    if len(got) != len(set(got)) or got != expected[:len(got)] or (r["status"] in VALUE_STATUSES and got != expected):
        return "profiles duplicated, out of order, or missing"
    for res in r["profiles"]:
        p = next(x for x in profiles_all if x["id"] == res["profile"])
        if set(res) != PROFILE_KEYS:
            return "a profile result has unexpected fields"
        if p["select"] != "observed":
            sel = selection(p, cases)
            if set(res["tests"]) != set(sel) or any(len(res["tests"][n].split(",")) != m for n, m in sel.items()):
                return f"profile {p['id']} test names or multiplicities differ from the registry"
        if any(not re.match(r"^[A-Za-z]+$", part) for val in res["tests"].values() for part in val.split(",")):
            return f"profile {p['id']} has a malformed outcome"
        cells_ok = res["cells"] is None if not p["oracle"] else (
            isinstance(res["cells"], dict) and set(res["cells"]) == {c["id"] for c in cases["cells"]["ids"]}
            and all(CELL_VALUE.match(x) or x in FILL_VALUES | {"Malformed"} for x in res["cells"].values()))
        arts = {a["name"] for a in profile_artifacts(p, cases)}
        if not cells_ok or set(res["artifacts"]) != arts or any(not (SHA.match(x) or x in FILL_VALUES) for x in res["artifacts"].values()):
            return f"profile {p['id']} cells or artifacts differ from the registry"
        if res["unregistered"]:
            return f"profile {p['id']} reported unregistered {res['unregistered'][:3]}"
        fills = any(part in FILL_VALUES for val in res["tests"].values() for part in val.split(","))
        timed = str(res["invocation"]).startswith("timeout|")
        if res["status"] not in VALUE_STATUSES | {"invalid"} or (not timed and not str(res["invocation"]).startswith(f"{res['exitCode']}|")) \
                or (res["status"] in VALUE_STATUSES and timed != (res["status"] == "timeout")) \
                or (res["status"] == "completed" and fills) or (res["status"] == "crash" and not fills):
            return f"profile {p['id']} status, exit code, invocation, and values are inconsistent"
    statuses = [x["status"] for x in r["profiles"]]
    if r["status"] in VALUE_STATUSES and r["status"] != next(s for s in ("invalid", "timeout", "crash", "completed") if s in statuses + ["completed"]):
        return "attempt status inconsistent with its profiles"
    if r["status"] not in ("infrastructure-failure", "environment-violation"):
        # Amendment 1.1.0: the attestation is re-judged here, so an empty violations list cannot hide observations.
        bad = [] if check["violations"] else judge(protocol, envs[r["environment"]], check["observed"], expected_commit)
        if bad or any(p.get("calorCacheExisted") is not False for p in r["profiles"]):
            return f"environment observations contradict the attestation or a home was not fresh: {bad[:3]}"
    return None


def decide(root: Path, records: list[dict], run_ids: dict[str, str], expected_commit: str, mode: str, protocol=None, cases=None) -> dict:
    protocol = protocol if protocol is not None else load(root, PROTOCOL)
    cases = cases if cases is not None else load(root, CASES)
    envs = env_by_id(protocol)
    if mode == "control":
        shape = ([protocol["control"]["profile"]], protocol["control"]["jobsPerEnvironment"], protocol["control"]["attemptsPerJob"])
    else:
        shape = (protocol["profiles"], protocol["runPlan"]["jobsPerEnvironment"], protocol["runPlan"]["attemptsPerJob"])
    profiles, jobs, attempts = shape
    hashes = (sha256_file(root / PROTOCOL), harness_digest(root))
    expected_artifacts = {a["name"]: sha256_file(root / a["committedPath"]) if "committedPath" in a else sha256_bytes(a["expected"].encode())
                          for a in cases["artifacts"]}
    invalid, seen = [], {}
    if not re.match(r"^[0-9a-f]{40}$", expected_commit or "") or mode not in MODES or (mode == "execution" and len(run_ids) != 1):
        invalid.append("unknown mode, an expected commit that is not a full SHA, or more than one execution pooled")
    for r in records:
        key = tuple(r.get(k) for k in ("executionId", "environment", "job", "attempt"))
        problem = "duplicated" if key in seen else _record_problem(r, protocol, cases, mode, envs, shape, expected_commit, run_ids, hashes)
        if problem:
            invalid.append(f"record {key}: {problem}")
        else:
            seen[key] = r

    # Amendment 1.5.0 (harness-cut rule): an invocation that the harness's own job deadline cut is the last profile
    # of an invalid attempt whose reason is HARNESS_CUT_REASON, with status invalid and a 'timeout|' invocation. The
    # runner records that reason only when the job deadline, not the process timeout, was the bound that ended the
    # invocation (decided from the bound, never from the duration). Only what the harness filled in for it is left
    # out: its invocation value, every Missing/Timeout/Crash fill, and Malformed cells (a cells file cut mid-write).
    # Every value it did observe is still compared, so an observed difference is DISAGREE. The attempt is invalid,
    # so it never counts toward agreement: every case it should have covered stays INCOMPLETE.
    by_id = {p["id"]: p for p in profiles}
    harness_cut = set()
    for key, r in seen.items():
        last = r["profiles"][-1] if r.get("profiles") else None
        if r["status"] == "invalid" and r.get("reason") == HARNESS_CUT_REASON and last and last.get("status") == "invalid" \
                and str(last.get("invocation")).startswith("timeout|") and last.get("profile") in by_id:
            harness_cut.add(key + (last["profile"],))
    partial: dict[str, list[tuple[str, list[str]]]] = {}
    expected: dict[str, int] = {}
    values: dict[str, list[tuple[str, str]]] = {}
    establishing: dict[str, int] = {}
    status_counts = {s: 0 for s in ATTEMPT_STATUSES + ["missing"]}
    for eid in run_ids:
        for env_id, env in envs.items():
            for job in range(1, jobs + 1):
                for attempt in range(1, attempts + 1):
                    r = seen.get((eid, env_id, job, attempt))
                    status_counts[r["status"] if r else "missing"] += 1
                    results = {x["profile"]: x for x in (r["profiles"] if r and r["status"] not in ("environment-violation", "infrastructure-failure") else [])}
                    for p in (p for p in profiles if mode == "control" or p["id"] in env["profiles"]):
                        res = results.get(p["id"]) if results.get(p["id"], {}).get("status") in VALUE_STATUSES | {"invalid"} else None
                        cut = (eid, env_id, job, attempt, p["id"]) in harness_cut
                        names = list(res["tests"]) if p["select"] == "observed" and res else []
                        for k in profile_keys(p, cases) + [f"test:control:{n}" for n in names]:
                            expected[k] = expected.get(k, 0) + (0 if k.startswith("test:control:") else 1)
                            if res is not None:
                                kind, _, rest = k.partition(":")
                                source = {"invocation": {rest: res["invocation"]}, "test": res["tests"], "cell": res["cells"],
                                          "artifact": res["artifacts"]}[kind]
                                value = source[rest.split(":", 1)[1] if kind == "test" else rest]
                                if cut:  # amendment 1.5.0: compare only what the cut invocation observed
                                    parts = value.split(",") if kind == "test" else [value]
                                    observed = sorted(x for x in parts if x not in FILL_VALUES and not (kind == "cell" and x == "Malformed"))
                                    if kind == "invocation" or not observed:
                                        continue
                                    if len(observed) < len(parts):  # a partly observed theory row: checked as a sub-multiset
                                        partial.setdefault(k, []).append((env_id, observed))
                                        continue
                                values.setdefault(k, []).append((env_id, value))
                                establishing[k] = establishing.get(k, 0) + (r["status"] != "invalid" and res["status"] != "invalid")
    if mode == "control":  # an observed control name is expected from every attempt
        per = len(envs) * jobs * attempts * len(run_ids)
        expected.update({k: per for k in values if k.startswith("test:control:")})

    rows_out, counts = [], {c: 0 for c in CASE_CLASSES}
    for key in sorted(expected):
        present = values.get(key, [])
        distinct = sorted({x for _, x in present})
        # Values from invalid attempts can reveal a disagreement but never count toward agreement.
        # Amendment 1.5.0: a partly observed theory row from a harness-cut invocation disagrees when its observed
        # outcomes are not a sub-multiset of the one value every complete observation agrees on. With no complete
        # observation there is nothing to compare it with (the case is INCOMPLETE anyway).
        reference = Counter(distinct[0].split(",")) if len(distinct) == 1 else None
        partial_conflict = reference is not None and any(Counter(obs) - reference for _, obs in partial.get(key, []))
        klass = "DISAGREE" if len(distinct) > 1 or partial_conflict else "INCOMPLETE" if establishing.get(key, 0) < expected[key] or not present else \
            "AGREE-PASS" if _is_pass(key, distinct[0], expected_artifacts) else "AGREE-FAIL"
        counts[klass] += 1
        row = {"case": key, "class": klass, "contributions": establishing.get(key, 0), "expected": expected[key]}
        if klass != "AGREE-PASS":
            by_env: dict[str, dict[str, int]] = {}
            for env_id, x in present:
                by_env.setdefault(env_id, {})[x] = by_env.get(env_id, {}).get(x, 0) + 1
            row["valuesByEnvironment"] = by_env
            if key in partial:
                row["partialValuesByEnvironment"] = {e: [",".join(o) for x, o in partial[key] if x == e] for e in sorted({x for x, _ in partial[key]})}
            row["platformDependent"] = klass == "DISAGREE" and all(len(x) == 1 for x in by_env.values())
        rows_out.append(row)
    verdict = next(name for name, hit in (("INVALID", invalid), ("NON-DETERMINISTIC", counts["DISAGREE"]), ("FAILING", counts["AGREE-FAIL"]),
                                          ("INCOMPLETE", counts["INCOMPLETE"] or not rows_out), ("DETERMINISTIC", True)) if hit)
    classes = {r["case"]: r["class"] for r in rows_out}
    det_rows = []
    for row in protocol["determinismRows"] if mode == "execution" else []:
        mapped = [k for pat in row["cases"] for k in ([c for c in classes if c.startswith("cell:")] if pat == "cell:*" else [pat])]
        ran = all(any(e == x[0] for k in mapped for x in values.get(k, [])) for e in row["environments"])
        det_rows.append({"id": row["id"], "status": "RESOLVED" if not invalid and ran and all(classes.get(k) == "AGREE-PASS" for k in mapped) else "OPEN",
                         "classes": {c: sum(classes.get(k) == c for k in mapped) for c in CASE_CLASSES}})
    return {"schemaVersion": 1, "protocolVersion": protocol["protocolVersion"], "protocolSha256": hashes[0], "harnessSha256": hashes[1],
            "mode": mode, "executionIds": sorted(run_ids), "runIds": run_ids, "commit": expected_commit,
            "verdict": ("CONTROL-" + verdict) if mode == "control" else verdict,
            "complete": not invalid and not counts["INCOMPLETE"] and all(status_counts[s] == 0 for s in
                                                                          ("missing", "invalid", "infrastructure-failure", "environment-violation")),
            "attempts": status_counts, "invalidReasons": invalid, "classCounts": counts, "cases": rows_out,
            "harnessCut": [{"environment": k[1], "job": k[2], "attempt": k[3], "profile": k[4]} for k in sorted(harness_cut)],
            "determinismRows": det_rows, "environments": sorted(envs), "notCovered": protocol["scope"]["notCovered"],
            "limitations": protocol["limitations"] + (["CONTROL RUN: no registered case; never decision-bearing."] if mode == "control" else [])}


def load_baseline(root: Path, ref: str):
    """(protocol, cases) registered at ref, at this location or, for a ref before #1584, at LEGACY_PACKET;
    None only when ref verifiably has neither packet."""
    def git(*args):
        return subprocess.run(["git", *args], cwd=root, capture_output=True, check=False)
    if git("rev-parse", "--verify", "--quiet", f"{ref}^{{commit}}").returncode != 0:
        raise SystemExit(f"baseline ref {ref} does not resolve to a commit")
    for packet in (PACKET, LEGACY_PACKET):
        rels = [f"{packet}/{n}" for n in ("protocol.json", "cases.json")]
        present = [git("cat-file", "-e", f"{ref}:{rel}").returncode == 0 for rel in rels]
        if not any(present) and git("ls-tree", "-d", ref, packet).stdout == b"":
            continue
        if not all(present):
            raise SystemExit(f"baseline {ref} has a partial packet at {packet}")
        old = [json.loads(git("show", f"{ref}:{rel}").stdout) for rel in rels]
        return old[0], old[1]
    return None


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="command", required=True)
    v = sub.add_parser("validate")
    v.add_argument("--baseline-ref")
    v.add_argument("--root", default=str(ROOT), help="tree to validate")
    d = sub.add_parser("decide")
    d.add_argument("--records", action="append", required=True)
    d.add_argument("--execution-id", required=True)
    d.add_argument("--run-id", required=True)
    d.add_argument("--mode", required=True, choices=sorted(MODES))
    for name in ("--commit", "--out"):
        d.add_argument(name, required=True)
    args = parser.parse_args(argv)
    if args.command == "validate":
        root = Path(args.root).resolve()
        baseline = load_baseline(root, args.baseline_ref) if args.baseline_ref else None
        if args.baseline_ref:
            print(f"baseline {args.baseline_ref}: {'registered packet found' if baseline else 'no registered packet yet'}")
        violations = validate(root, baseline=baseline)
        for code, message in violations:
            print(f"{code}: {message}")
        print("protocol valid" if not violations else f"{len(violations)} violation(s)")
        return 1 if violations else 0
    records = [json.loads(p.read_text(encoding="utf-8")) for d in args.records for p in sorted(Path(d).rglob("attempt-*.json"))]
    result = decide(ROOT, records, {args.execution_id: args.run_id}, args.commit, args.mode)
    Path(args.out).parent.mkdir(parents=True, exist_ok=True)
    Path(args.out).write_bytes((json.dumps(result, indent=1, sort_keys=True) + "\n").encode("utf-8"))
    print(json.dumps({k: result[k] for k in ("verdict", "complete", "attempts", "classCounts", "determinismRows", "invalidReasons")}, indent=1))
    return 0 if result["verdict"] in ("DETERMINISTIC", "CONTROL-DETERMINISTIC") else 1


if __name__ == "__main__":
    sys.exit(main())
