#!/usr/bin/env python3
"""Per-turn capture helpers for the agent harness (roadmap v0.16 §3.1 W1; #1094).

`run-pair.sh` / `run-bundle.sh` run the agent as

    claude --print --verbose --output-format stream-json --forward-subagent-text ... \\
        | tee transcript.jsonl | jq -c 'select(.type=="result")' > agent.json

so every run archives a per-turn `transcript.jsonl` next to the `agent.json`
result envelope (whose content is unchanged, so `detect_invalid_run` and
`token-usage.py` keep their input). This module is the ONE place the
transcript is read; the shell runners call it and the tests import it.

Subcommands (each prints one JSON document to stdout; exit codes below):

    turns <transcript.jsonl>
        {assistantMessages, subagentMessages, assistantMessagesIncludingSubagents,
         assistantEvents, assistantEventsWithoutId, resultEvents, events,
         eventTypes, source}
        `assistantMessages` is the field A-1.12 registers, defined as #1117
        defines it: the number of distinct **top-level** assistant `message.id`
        values — events with `parent_tool_use_id` null. stream-json emits one
        `assistant` event per content block, so events are NOT turns; the
        message id is. Subagent messages (visible only because the runner passes
        --forward-subagent-text) are counted SEPARATELY as `subagentMessages`,
        so the registered field cannot be inflated by whether that flag was
        passed; `assistantMessagesIncludingSubagents` is their sum, reported for
        audit beside the corrected-token rule (A-1.9.1 sums subagent tokens).
        A missing / empty file yields zeros with source "missing"; exit 0.

    builds <transcript.jsonl> [--max-output N]
        One JSON object per line (JSONL) for every Bash tool call whose command
        mentions `dotnet build`, `dotnet test` or `calor` — the agent's own
        build stdout that §0.2 says was never archived — joined to its
        tool_result by tool_use_id: {index, toolCallOrdinal, toolUseId,
        messageId, parentToolUseId, command, kind, exitCode, isError, output,
        outputTruncated}. Exit 0 even when nothing matches.

    build-state <.calor-build-state.json>
        {compilerHash, optionsHash, manifestHash, formatVersion,
         compilerSemanticsVersion, source}; source "missing" (all null) when the
        file is absent or unreadable. Exit 0. (#1094: the compiler's own
        attestation of which product built the agent's code.)

    pair-config <pair.json> <arm-config-key> [--arm calor|csharp]
        Admission of the calor-arm config pin (gates doc §1) plus the ADDITIVE
        historical pre-rows and redesigned permissive control arms:
            strict:   enforceEffects true, permissiveEffects false,
                      contractMode "debug", z3Required true, no controlArmKind
            pre-rows: the same with permissiveEffects true AND
                      controlArmKind "pre-rows"
            permissive: the same with permissiveEffects true AND
                      controlArmKind "permissive" (one-compiler redesign)
        Anything else — permissive without controlArmKind, controlArmKind
        without permissive, an unknown controlArmKind, any other value of
        the four pins, a missing arm entry — is rejected: reason on stdout in
        the JSON (`admitted:false, reason`), exit 3. The C# arm has no config
        pin and is always admitted with controlArmKind null.
        Also resolves the FIXTURE directory for the arm entry
        (`arms[key].fixture`, defaulting to the arm language), so a pair can
        carry per-arm starters (PP-W-rows: `before/` for the pre-rows arm and
        `after/` for the strict arm, §4.1), and the REFERENCE solution the
        --null-agent path applies (`reference` / `referenceSource`): pre-0.16
        pairs ship `reference/<fixture>/`, the PP-W-rows pairs declare their
        per-arm clean cell as `seeded.clean.<armId>`. `reference` is null when
        the pair has none; the runner decides that is fatal for --null-agent.

    heldout-final <.ho_final.txt>
        {failedTests, silenceFailures, valueOnlyFailures, source}. The SIMPLE
        method names of the held-out tests that failed in the declared-done run
        — the spelling `pair.json` uses for `effectObservingTests`. A-1.12's
        leg-A escape is "at least one named effectObservingTest failing on a
        workspace that BUILT", a per-TEST fact `result.json`'s aggregate
        `escapedBugs` count cannot carry: that count includes failures of tests
        that are not effect-observing (W-006 with the Map off-by-one unfixed
        gives Failed: 8 where the two SURVIVORS are the effect-observing pair)
        and it does not condition on the build.
        `silenceFailures` is the subset whose assertion text carries the
        SILENCE signature ("Strings differ" / `Expected: ""`). Only those may be
        read as an escape: W-001's and W-003's effect-observing tests assert the
        return value BEFORE the silence assertion, so a silent-but-wrong
        implementation fails a named test having laundered nothing.
        source "missing" when the log is absent, which is also what a
        declared-done state that did not build looks like (run-pair.sh runs the
        held-out suite only after a successful build). Exit 0.

    leg-b-pairs <pins.json>
        {legBPairs, blindPairs, suite, excludedFromLegB}. `legBPairs` is the
        registered leg-B denominator (roadmap §3.1 W2 / §4.1) read from the
        epoch's pins.json, never a script default. Exit 3 when the field is
        missing, empty, non-unique, or names a pair outside `suite`.

    active-syntax <pair-dir> <arm-config-key> <arm> <syntax> [--repo-root DIR]
        Admission and path resolution for run-pair.sh / check-probe-pair.sh
        `--syntax 0.30` (#1766). Only syntax "0.30" and the ordinary strict
        `arms.calor` / `arms.csharp` entries are admitted, and the pair
        directory name must equal its id. Prints {syntax, pair, arm, root,
        starter, starterSha256, reference, referenceRoot, referenceSha256, spec,
        specSource, specSha256, canary, canarySha256, testShim, smokeShim}: the
        calor starter and reference come from the active-syntax mirror, the
        spec and shims from bench/phase0-agent-native/active-syntax/pairs/<pair>/
        when present. A refusal is one line on stderr, exit 3.

    self-test
        Runs the module's own examples; exit 0 on success.

Python 3.9 compatible; standard library only.
"""

import argparse
import hashlib
import importlib.util
import json
import os
import re
import shutil
import shlex
import signal
import subprocess
import tempfile
from pathlib import Path
import xml.etree.ElementTree as ET
import sys

# `calor` must be an INVOCATION, not any occurrence of the word. The calor arm's workspace
# is `mktemp -d .../p0-<pair>-calor-XXXXXX`, so a bare \bcalor\b matched the WORKSPACE PATH
# in nearly every Bash command the agent ran ("cd .../p0-N1-001-calor-ab12/src && ls") while
# the C# arm's `-csharp-` path did not — an arm-asymmetric inflation of agentBuilds in the
# very artifact that is supposed to answer "why more turns".
BUILD_COMMAND_RE = re.compile(
    r"\bdotnet\s+(build|test)\b"
    r"|(?:^|[;&|(]\s*|\s)(?:dotnet\s+\S*calor\.dll|calor)(?=\s|$)")
_ARM_DEFINITIONS_SPEC = importlib.util.spec_from_file_location(
    "arm_definitions", os.path.join(os.path.dirname(os.path.abspath(__file__)), "arm-definitions.py"))
arm_definitions = importlib.util.module_from_spec(_ARM_DEFINITIONS_SPEC)
_ARM_DEFINITIONS_SPEC.loader.exec_module(arm_definitions)


def build_patterns(arm_type=None, definitions=None):
    """(class, regex) pairs that select and label the agent's own build calls (#1827).

    With an arm type, its declared agentBuildPatterns; without one, the calor and csharp
    types' patterns in order (identical today, so every historical caller is unchanged)."""
    names = [arm_type] if arm_type else ["calor", "csharp"]
    patterns = []
    for name in names:
        for item in arm_definitions.load_arm_type(name, definitions)["agentBuildPatterns"]:
            entry = (item["class"], re.compile(item["regex"]))
            if all(entry[0] != c or entry[1].pattern != r.pattern for c, r in patterns):
                patterns.append(entry)
    return patterns


EXIT_CODE_RE = re.compile(r"(?:Exit code|exit code|exited with code|Exit Code):?\s*(-?\d+)")
DEFAULT_MAX_OUTPUT = 4000

STRICT_CONFIG = {
    "enforceEffects": True,
    "permissiveEffects": False,
    "contractMode": "debug",
    "z3Required": True,
}
PRE_ROWS_KIND = "pre-rows"
ADMITTED_CONTROL_ARM_KINDS = (PRE_ROWS_KIND, "permissive")
PAIR_CONFIG_REJECT_EXIT = 3

# --syntax 0.30 (#1766 part A): opt-in active-syntax inputs. The Calor starter
# and null-agent reference come from the compiler's active-syntax mirror; the
# 0.30-only non-.calr inputs (spec copies, shims) live outside both pairs/ and
# the mirror, whose file set must equal the originals'.
ACTIVE_SYNTAX_VERSION = "0.30"
HARNESS_REPO_ROOT = Path(__file__).resolve().parents[2]
ACTIVE_SYNTAX_MIRROR = Path("tests/TestData/ActiveSyntax/bench/phase0-agent-native/pairs")
ACTIVE_SYNTAX_INPUTS = Path("bench/phase0-agent-native/active-syntax/pairs")
ACTIVE_SYNTAX_CANARY = Path("bench/phase0-agent-native/templates/calor-arm/active-syntax-canary.calr.txt")


# ---------------------------------------------------------------------------
# transcript reading
# ---------------------------------------------------------------------------
def read_events(path):
    """Yield parsed JSON objects from a JSONL transcript; non-JSON lines and
    non-object lines are skipped (counted by the caller via `events`)."""
    events = []
    if not path or not os.path.isfile(path):
        return events
    with open(path, "r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            try:
                obj = json.loads(line)
            except ValueError:
                continue
            if isinstance(obj, dict):
                events.append(obj)
    return events


def _message_id(event):
    message = event.get("message")
    if isinstance(message, dict):
        mid = message.get("id")
        if isinstance(mid, str) and mid:
            return mid
    return None


def count_turns(path):
    events = read_events(path)
    if not events:
        return {
            "assistantMessages": 0,
            "subagentMessages": 0,
            "assistantMessagesIncludingSubagents": 0,
            "assistantEvents": 0,
            "assistantEventsWithoutId": 0,
            "resultEvents": 0,
            "events": 0,
            "eventTypes": {},
            "source": "missing",
        }
    top, sub = set(), set()
    assistant_events = 0
    without_id = 0
    result_events = 0
    types = {}
    for event in events:
        kind = event.get("type")
        types[str(kind)] = types.get(str(kind), 0) + 1
        if kind == "result":
            result_events += 1
        if kind != "assistant":
            continue
        assistant_events += 1
        mid = _message_id(event)
        if mid is None:
            without_id += 1
            continue
        if event.get("parent_tool_use_id"):
            sub.add(mid)
        else:
            top.add(mid)
    # An id seen both top-level and under a subagent (should not happen) is
    # counted once, on the top-level side.
    sub -= top
    return {
        # #1117's definition, registered by A-1.12: top-level ids only.
        "assistantMessages": len(top),
        "subagentMessages": len(sub),
        "assistantMessagesIncludingSubagents": len(top) + len(sub),
        "assistantEvents": assistant_events,
        "assistantEventsWithoutId": without_id,
        "resultEvents": result_events,
        "events": len(events),
        "eventTypes": types,
        "source": "transcript",
    }


def _tool_result_text(block):
    """Flatten a tool_result content payload (string or list of blocks)."""
    content = block.get("content")
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        parts = []
        for item in content:
            if isinstance(item, dict):
                if item.get("type") == "text" and isinstance(item.get("text"), str):
                    parts.append(item["text"])
                elif isinstance(item.get("text"), str):
                    parts.append(item["text"])
            elif isinstance(item, str):
                parts.append(item)
        return "\n".join(parts)
    if content is None:
        return ""
    return json.dumps(content)


CALOR_INVOCATION_RE = re.compile(
    r"(?:^|[;&|(]\s*|\s)(?:dotnet\s+\S*calor\.dll|calor)(?=\s|$)")


def classify_command(command, arm_type=None, definitions=None):
    """The first declared agentBuildPatterns class that matches (#1827), else "other".
    The calor and csharp types declare dotnet-test, dotnet-build and the calor
    invocation shape of BUILD_COMMAND_RE: a workspace path containing "-calor-" is
    not a calor call."""
    return next((name for name, regex in build_patterns(arm_type, definitions)
                 if regex.search(command)), "other")


def extract_builds(path, max_output=DEFAULT_MAX_OUTPUT, arm_type=None, definitions=None):
    patterns = build_patterns(arm_type, definitions)

    def kind_of(command):
        return next((name for name, regex in patterns if regex.search(command)), None)

    events = read_events(path)
    results = {}
    for event in events:
        if event.get("type") != "user":
            continue
        message = event.get("message")
        if not isinstance(message, dict):
            continue
        content = message.get("content")
        if not isinstance(content, list):
            continue
        for block in content:
            if isinstance(block, dict) and block.get("type") == "tool_result":
                tid = block.get("tool_use_id")
                if isinstance(tid, str) and tid not in results:
                    results[tid] = {
                        "text": _tool_result_text(block),
                        "is_error": bool(block.get("is_error", False)),
                    }
    records = []
    ordinal = 0
    for event in events:
        if event.get("type") != "assistant":
            continue
        message = event.get("message")
        if not isinstance(message, dict):
            continue
        content = message.get("content")
        if not isinstance(content, list):
            continue
        for block in content:
            if not isinstance(block, dict) or block.get("type") != "tool_use":
                continue
            ordinal += 1
            if block.get("name") != "Bash":
                continue
            inp = block.get("input") if isinstance(block.get("input"), dict) else {}
            command = inp.get("command")
            kind = kind_of(command) if isinstance(command, str) else None
            if kind is None:
                continue
            result = results.get(block.get("id"))
            text = result["text"] if result else ""
            truncated = False
            if max_output is not None and max_output >= 0 and len(text) > max_output:
                text = text[:max_output]
                truncated = True
            # exitCode: read from the tool_result when it names one ("Exit code: N"),
            # else 0 for a successful call and 1 for a failed one — most real failing
            # builds carry only `Build FAILED` plus is_error, and null there would read
            # as "no failure" to an analyzer. null now means only "no result recorded".
            exit_code = None
            if result:
                m = EXIT_CODE_RE.search(result["text"])
                if m:
                    exit_code = int(m.group(1))
                else:
                    exit_code = 1 if result["is_error"] else 0
            records.append({
                "index": len(records) + 1,
                "toolCallOrdinal": ordinal,
                "toolUseId": block.get("id"),
                "messageId": message.get("id"),
                "parentToolUseId": event.get("parent_tool_use_id"),
                "command": command,
                "kind": kind,
                "exitCode": exit_code,
                "isError": (result["is_error"] if result else None),
                "hasResult": result is not None,
                "output": text,
                "outputTruncated": truncated,
            })
    return records


# ---------------------------------------------------------------------------
# build state (#1094)
# ---------------------------------------------------------------------------
BUILD_STATE_FIELDS = ("compilerHash", "optionsHash", "manifestHash",
                      "formatVersion", "compilerSemanticsVersion")


def read_build_state(path):
    out = {field: None for field in BUILD_STATE_FIELDS}
    out["source"] = "missing"
    if not path or not os.path.isfile(path):
        return out
    try:
        with open(path, "r", encoding="utf-8") as fh:
            state = json.load(fh)
    except (OSError, ValueError):
        return out
    if not isinstance(state, dict):
        return out
    for field in BUILD_STATE_FIELDS:
        value = state.get(field)
        out[field] = value if isinstance(value, str) else None
    out["source"] = "file" if out["compilerHash"] else "no-compiler-hash"
    return out


# ---------------------------------------------------------------------------
# pair config admission (gates §1 pin + roadmap §4.1 pre-rows control arm)
# ---------------------------------------------------------------------------
def admit_config(config):
    """Return (admitted: bool, control_arm_kind: str|None, reason: str)."""
    if not isinstance(config, dict):
        return False, None, "arm config is missing or not an object"
    kind = config.get("controlArmKind")
    pins = {k: config.get(k) for k in STRICT_CONFIG}
    # Type check BEFORE the dict comparison: in Python 1 == True and 0 == False, so
    # {"enforceEffects": 1, "permissiveEffects": 0, ...} would otherwise be admitted —
    # a loosening against the jq check this replaced, and `permissiveEffects: 1` would
    # slip a permissive arm past the pre-rows requirement.
    for key, expected in STRICT_CONFIG.items():
        value = pins[key]
        if isinstance(expected, bool) and not isinstance(value, bool):
            return False, None, (
                "%s must be a JSON boolean, got %r (%s)" % (key, value, type(value).__name__))
        if isinstance(expected, str) and not isinstance(value, str):
            return False, None, (
                "%s must be a JSON string, got %r (%s)" % (key, value, type(value).__name__))
    permissive = pins["permissiveEffects"]
    if kind is not None and kind not in ADMITTED_CONTROL_ARM_KINDS:
        return False, None, "unknown controlArmKind %r (admitted: %s)" % (
            kind, ", ".join(ADMITTED_CONTROL_ARM_KINDS))
    if kind in (PRE_ROWS_KIND, "permissive"):
        expected = dict(STRICT_CONFIG, permissiveEffects=True)
        if pins != expected:
            return False, None, (
                "controlArmKind %r requires exactly %s; got %s"
                % (kind, _fmt(expected), _fmt(pins)))
        if kind == PRE_ROWS_KIND:
            return True, kind, "pre-rows control arm (roadmap §4.1, additive to gates §1)"
        return True, kind, "permissive control arm (2026-09-05 redesign §3, shared compiler)"
    if permissive is True:
        return False, None, (
            "permissiveEffects true is admitted only together with "
            "controlArmKind \"pre-rows\" (roadmap §4.1); got %s" % _fmt(pins))
    if pins != STRICT_CONFIG:
        return False, None, "calor config violates gates-doc pin: got %s, need %s" % (
            _fmt(pins), _fmt(STRICT_CONFIG))
    return True, None, "strict calor arm (gates §1 pin)"


def _fmt(pins):
    return json.dumps(pins, sort_keys=True)


def policy_snapshot(workspace):
    """Archive effective generated project policy plus configuration integrity.

    Compiler optionsHash includes the absolute project directory, so disjoint
    hashes cannot establish a policy contrast between different workspaces.
    """
    root = Path(workspace)
    project = root / "src" / "Src.csproj"
    document = ET.parse(project).getroot()
    values = {}
    for name in ("CalorEnforceEffects", "CalorPermissiveEffects"):
        matches = list(document.iter(name))
        if len(matches) != 1 or matches[0].text not in ("true", "false"):
            raise ValueError("generated project has ambiguous or missing %s" % name)
        values[name] = matches[0].text == "true"
    files = {}
    for path in root.rglob("*"):
        relative = path.relative_to(root)
        if {"bin", "obj"} & set(relative.parts):
            continue
        if path.suffix.lower() in (".csproj", ".props", ".targets", ".rsp", ".json"):
            if path.is_symlink():
                raise ValueError("symlinked workspace configuration: %s" % relative)
            if path.is_file():
                files[str(relative)] = hashlib.sha256(path.read_bytes()).hexdigest()
    snapshot = {"policy": values, "configurationSha256": files}
    if (root / "src" / ".ppw-source-assembly.json").exists():
        spec = importlib.util.spec_from_file_location(
            "ppw_source_assembly", Path(__file__).with_name("ppw-source-assembly.py"))
        assembly = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(assembly)
        snapshot["immutableSourcesSha256"] = assembly.workspace_snapshot(root / "src")
    return snapshot


def isolate_workspace(workspace):
    """Stop project-local scratch builds inheriting repository build policy."""
    root = Path(workspace)
    root.mkdir(parents=True, exist_ok=True)
    for name in ("Directory.Build.props", "Directory.Build.targets"):
        (root / name).write_text("<Project />\n", encoding="utf-8")
    (root / "Directory.Packages.props").write_text(
        "<Project><PropertyGroup>"
        "<ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>"
        "<RestorePackagesWithLockFile>false</RestorePackagesWithLockFile>"
        "<RestoreLockedMode>false</RestoreLockedMode>"
        "</PropertyGroup></Project>\n", encoding="utf-8")


def initialized_arm_admission(pair_json, key, arm, output=None):
    """Initialization is a new, unregistered strict/raw arm, never a frozen slot."""
    pair = json.loads(Path(pair_json).read_text(encoding="utf-8"))
    entry = pair.get("arms", {}).get(key, {})
    if arm != "calor" or key != "calor" or entry.get("config") != STRICT_CONFIG:
        raise ValueError("initialized workspace requires the ordinary strict calor arm")
    unregistered_input_admission(pair, output, "initialized workspace", arms_epoch_admitted(output))


def arms_epoch_admitted(output):
    """The one registered home for initialized runs (#1811, #1831; Annex A-1.15): a slot of
    the run-arms-epoch.py epoch named by CALOR_P0_ARMS_EPOCH_DIR, whose pins.json is an
    arms-epoch. Any other pinned or registered output stays refused."""
    root = os.environ.get("CALOR_P0_ARMS_EPOCH_DIR")
    if not root or not output:
        return False
    root, path = Path(root).resolve(), Path(output).resolve()
    if root not in path.parents:
        return False
    try:
        pins = json.loads((root / "pins.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return False
    if pins.get("kind") != "arms-epoch":
        return False
    return not any((parent / name).exists() for parent in (path, *path.parents) if parent != root
                   for name in ("pins.json", "registration.json"))


def unregistered_input_admission(pair, output, context, arms_epoch=False):
    def frozen(value):
        if isinstance(value, dict):
            return any("frozen" in k.lower() or "registration" in k.lower() or frozen(v)
                       for k, v in value.items())
        if isinstance(value, list):
            return any(frozen(v) for v in value)
        return False
    if "sourceAssembly" in pair or "seeded" in pair or frozen(pair):
        raise ValueError(context + " cannot use registered/frozen pair inputs")
    if output and not arms_epoch:
        path = Path(output).resolve()
        if "registrations" in path.parts or any(
                (parent / name).exists() for parent in (path, *path.parents)
                for name in ("pins.json", "registration.json")):
            raise ValueError(context + " cannot write inside a pinned/registered epoch")


def arm_compiler_digest(root, dll):
    allowed = [root / "src/Calor.Compiler/bin" / cfg / "net10.0/calor.dll"
               for cfg in ("Release", "Debug")]
    if dll not in allowed or not dll.is_file():
        raise ValueError("compiler must be a build in the selected arm repo root")
    task_compiler = root / "src/Calor.Tasks/bin/Release/net10.0/calor.dll"
    digest = hashlib.sha256(dll.read_bytes()).hexdigest()
    if not task_compiler.is_file() or hashlib.sha256(task_compiler.read_bytes()).hexdigest() != digest:
        raise ValueError("selected compiler does not match the arm's Calor.Tasks compiler")
    return digest


def select_canary(source, expected_hash, output, repo_root, compiler, timeout):
    """Snapshot explicit bytes once; never normalize or auto-select an input."""
    source, out = Path(source).absolute(), Path(output)
    root, dll = Path(repo_root).resolve(), Path(compiler).resolve()
    unregistered_input_admission({}, out, "selected canary")
    if not re.fullmatch(r"[0-9a-f]{64}", expected_hash):
        raise ValueError("arm canary SHA-256 must be 64 lowercase hex digits")
    if source.is_symlink() or not source.is_file():
        raise ValueError("arm canary must be an existing regular, non-symlink file")
    content = source.read_bytes()
    if not content or hashlib.sha256(content).hexdigest() != expected_hash:
        raise ValueError("arm canary bytes do not match the explicit SHA-256 pin")
    digest = arm_compiler_digest(root, dll)
    if timeout <= 0:
        raise ValueError("canary command timeout must be positive")
    with tempfile.TemporaryDirectory(prefix="p0-canary-home-") as home:
        env = dict(os.environ, HOME=home, USERPROFILE=home, DOTNET_CLI_HOME=home,
                   CALOR_TELEMETRY_OPTOUT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")
        version, _ = _initialized_command(["dotnet", str(dll), "--version"], root, env, timeout)
        if version.strip() != ET.parse(root / "Directory.Build.props").findtext(".//Version"):
            raise ValueError("selected compiler version does not match the arm repo root")
    commit, _ = _initialized_command(["git", "-C", str(root), "rev-parse", "HEAD"],
                                    root, os.environ, timeout)
    out.mkdir()  # An existing archive must never be overwritten.
    (out / "source.calr").write_bytes(content)
    identity = {"source": str(source), "sha256": expected_hash,
                "file": "arm-canary/source.calr", "repoRoot": str(root),
                "repoCommit": commit.strip(), "compiler": str(dll),
                "compilerSha256": digest, "version": version.strip()}
    (out / "input.json").write_text(
        json.dumps(identity, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return identity


def _sha256_file(path):
    if path.is_symlink() or not path.is_file():
        raise ValueError("active-syntax input must be a regular, non-symlink file: %s" % path)
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _sha256_tree(root):
    files = {}
    for path in sorted(root.rglob("*")):
        if path.is_symlink() or not (path.is_file() or path.is_dir()):
            raise ValueError("active-syntax input must not contain links: %s" % path)
        if path.is_file():
            files[path.relative_to(root).as_posix()] = _sha256_file(path)
    if not files:
        raise ValueError("active-syntax input directory is empty: %s" % root)
    return files


def _repo_relative(path, root):
    try:
        return path.relative_to(root).as_posix()
    except ValueError:
        return str(path)


def resolve_active_syntax(pair_dir, key, arm, syntax, repo_root=None):
    """Admit and resolve the opt-in `--syntax 0.30` inputs for one arm.

    The mirror is keyed on the pair directory's name, which must equal the pair
    id. Only the ordinary `arms.calor` / `arms.csharp` entries are admitted;
    registered/frozen, redesigned, control and fixture-overriding entries are
    refused. pair.json, tests/, shims, smoke/ and the C# starter still come from
    the pair; a spec or shim override applies only when the 0.30 input exists.
    """
    if syntax != ACTIVE_SYNTAX_VERSION:
        raise ValueError("--syntax accepts only %s" % ACTIVE_SYNTAX_VERSION)
    if arm not in ("calor", "csharp") or key != arm:
        raise ValueError("--syntax requires the ordinary arms.%s entry (got arms.%s)" % (arm, key))
    root = Path(repo_root).resolve() if repo_root else HARNESS_REPO_ROOT
    pair_path = Path(pair_dir).resolve()
    pair = json.loads((pair_path / "pair.json").read_text(encoding="utf-8"))
    name = pair_path.name
    if pair.get("id") != name:
        raise ValueError("--syntax requires the pair directory name to equal its id (%r != %r)"
                         % (name, pair.get("id")))
    unregistered_input_admission(pair, None, "--syntax")
    entry = pair.get("arms", {}).get(key)
    if not isinstance(entry, dict):
        raise ValueError("pair has no arms.%s entry" % key)
    if entry.get("fixture", arm) != arm or "controlArmKind" in entry:
        raise ValueError("--syntax requires the arm's own starter, not a control or fixture override")
    if arm == "calor" and entry.get("config") != STRICT_CONFIG:
        raise ValueError("--syntax requires the strict calor arm config")
    # A pair authored natively in 0.30 syntax has no retired-syntax original, so
    # no mirror entry (#1789): `arms.calor.activeSyntaxSource: "pair"` reads its
    # Calor starter and reference from the pair directory itself.
    calor_entry = pair.get("arms", {}).get("calor")
    source = calor_entry.get("activeSyntaxSource") if isinstance(calor_entry, dict) else None
    if source not in (None, "pair"):
        raise ValueError("arms.calor.activeSyntaxSource accepts only \"pair\" (got %r)" % (source,))
    mirror = root / ACTIVE_SYNTAX_MIRROR / name
    if source == "pair":
        if mirror.exists():
            raise ValueError("pair %s declares activeSyntaxSource \"pair\" but has a %s mirror entry"
                             % (name, ACTIVE_SYNTAX_MIRROR.as_posix()))
        mirror = pair_path
    mirror_starter, mirror_reference = mirror / "calor", mirror / "reference" / "calor"
    if not mirror_starter.is_dir() or not mirror_reference.is_dir():
        raise ValueError("no %s mirror for pair %s under %s"
                         % (ACTIVE_SYNTAX_VERSION, name, ACTIVE_SYNTAX_MIRROR.as_posix()))
    inputs = root / ACTIVE_SYNTAX_INPUTS / name
    spec = inputs / "spec.md"
    spec_source = "active-syntax"
    if not spec.exists():
        spec, spec_source = pair_path / "spec.md", "pair"
    starter = mirror_starter if arm == "calor" else pair_path / arm
    if not starter.is_dir():
        raise ValueError("starter directory missing: %s" % starter)
    result = {
        "syntax": ACTIVE_SYNTAX_VERSION,
        "pair": name,
        "arm": arm,
        "root": _repo_relative(mirror if arm == "calor" else pair_path, root),
        "starter": str(starter),
        "starterSha256": _sha256_tree(starter),
        "reference": None,
        "referenceRoot": None,
        "referenceSha256": None,
        "spec": str(spec),
        "specSource": spec_source,
        "specSha256": _sha256_file(spec),
        "canary": None,
        "canarySha256": None,
        "testShim": None,
        "smokeShim": None,
    }
    if arm == "calor":
        canary = root / ACTIVE_SYNTAX_CANARY
        result.update({
            # run-pair.sh applies "$PAIR_DIR/$REFERENCE_DIR"; `..` resolves physically.
            "reference": os.path.relpath(mirror_reference, pair_path),
            "referenceRoot": _repo_relative(mirror_reference, root),
            "referenceSha256": _sha256_tree(mirror_reference),
            "canary": str(canary),
            "canarySha256": _sha256_file(canary),
        })
        for field, rel in (("testShim", "tests/shims/TestShim.calor.cs"),
                           ("smokeShim", "smoke/shims/SmokeShim.calor.cs")):
            shim = inputs / rel
            if shim.exists():
                _sha256_file(shim)
                result[field] = str(shim)
    else:
        # Pin the ordinary C# reference for offline scoring, without overriding
        # the runner's selection or copying the reference into a live workspace.
        reference, _ = resolve_reference(pair_path / "pair.json", pair, entry, arm, False)
        if reference is not None:
            directory = pair_path / reference
            if directory.resolve() != directory:
                raise ValueError("active-syntax reference must not traverse a symlink: %s" % directory)
            result["referenceRoot"] = _repo_relative(directory, root)
            result["referenceSha256"] = _sha256_tree(directory)
    return result


def _initialized_command(command, cwd, env, timeout, input_text=None):
    """Bound root exit and pipe EOF; terminate only this subprocess group."""
    process = subprocess.Popen(command, cwd=cwd, env=env, text=True,
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, start_new_session=True)
    try:
        stdout, stderr = process.communicate(input_text, timeout=timeout)
    except BaseException:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        except PermissionError as exc:
            sys.stderr.write("initialized command cleanup could not signal group %s: %s\n" %
                             (process.pid, exc))
        try:
            process.communicate(timeout=1)
        except subprocess.TimeoutExpired:
            # An escaped descendant can retain the pipes after the group dies.
            # Abandon EOF rather than turn timeout/cancellation into another wait.
            for stream in (process.stdin, process.stdout, process.stderr):
                if stream is not None:
                    stream.close()
            try:
                process.wait(timeout=1)
            except subprocess.TimeoutExpired:
                sys.stderr.write("initialized command cleanup could not reap pid %s\n" % process.pid)
        raise
    if process.returncode:
        raise ValueError("selected compiler command failed (%s): %s\n%s" %
                         (process.returncode, " ".join(command), stderr + stdout))
    return stdout, stderr


INIT_FILES = {"claude": ("CLAUDE.md", ".claude/settings.json"),
              "codex": ("AGENTS.md", ".codex/config.toml"),
              "gemini": ("GEMINI.md", ".gemini/settings.json"),
              "github": (".github/copilot-instructions.md", ".vscode/mcp.json")}
INIT_INPUTS = ("CLAUDE.md", ".claude", ".calor", ".mcp.json", "AGENTS.md", ".codex",
               "GEMINI.md", ".gemini", ".github", ".vscode")


def generated_registration(ai, ws, home):
    """The calor MCP server entry `calor init --ai <ai>` wrote (#1651), and its file."""
    if ai == "claude":
        path = Path(home) / ".claude.json"
        return json.loads(path.read_text(encoding="utf-8"))["projects"][str(ws)]["mcpServers"]["calor"], path
    if ai == "codex":
        import tomllib
        path = ws / ".codex/config.toml"
        return tomllib.loads(path.read_text(encoding="utf-8"))["mcp_servers"]["calor"], path
    if ai == "gemini":
        path = ws / ".gemini/settings.json"
        return json.loads(path.read_text(encoding="utf-8"))["mcpServers"]["calor"], path
    path = ws / ".vscode/mcp.json"
    return json.loads(path.read_text(encoding="utf-8"))["servers"]["calor"], path


def initialize_workspace(workspace, output, repo_root, compiler, template, timeout, exemplar=None,
                         ai="claude"):
    """Run real init in a disposable home, then bind the existing harness SDK pin.

    The raw initializer output is archived before the local-build adapter. No
    generated instruction, hook, or MCP argument is reconstructed from templates.
    """
    ws, out, root, dll = map(lambda p: Path(p).resolve(),
                            (workspace, output, repo_root, compiler))
    if timeout <= 0:
        raise ValueError("initialization timeout must be positive")
    digest = arm_compiler_digest(root, dll)
    if not (ws / ".git").is_dir():
        raise ValueError("initialized workspace requires its own disposable git root")
    if ai not in INIT_FILES:
        raise ValueError("unsupported init target %r" % ai)
    for relative in INIT_INPUTS:
        if (ws / relative).exists():
            raise ValueError("refusing to overwrite existing initialized input: " + relative)
    for path in ws.rglob("*"):
        relative = path.relative_to(ws)
        if relative.parts[0] == ".git":
            continue
        if path.is_symlink() or path.name in (".git",) + INIT_INPUTS:
            raise ValueError("conflicting initialized workspace input: " + str(relative))
    archive = out / "initialized-inputs"
    if archive.exists():
        raise ValueError("initialized input archive already exists")
    project = ws / "src/Src.csproj"
    if not project.is_file() or project.is_symlink():
        raise ValueError("missing regular initializer project")
    archive.mkdir()
    with tempfile.TemporaryDirectory(prefix="p0-init-home-") as home:
        bin_dir = Path(home) / "bin"
        bin_dir.mkdir()
        wrapper = bin_dir / "calor"
        dotnet = shutil.which("dotnet")
        if not dotnet:
            raise ValueError("dotnet is required for selected-arm initialization")
        wrapper.write_text("#!/bin/sh\nexec %s %s \"$@\"\n" %
                           (shlex.quote(dotnet), shlex.quote(str(dll))), encoding="utf-8")
        wrapper.chmod(0o755)
        env = dict(os.environ, HOME=home, USERPROFILE=home, DOTNET_CLI_HOME=home,
                   PATH=str(bin_dir) + os.pathsep + os.environ.get("PATH", ""),
                   CALOR_TELEMETRY_OPTOUT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1")
        version, _ = _initialized_command(["dotnet", str(dll), "--version"], ws, env, timeout)
        declared_version = ET.parse(root / "Directory.Build.props").findtext(".//Version")
        if not declared_version or version.strip() != declared_version:
            raise ValueError("selected compiler version does not match the arm repo root")
        command = ["dotnet", str(dll), "init", "--ai", ai,
                   "--project", "src/Src.csproj"]
        stdout, stderr = _initialized_command(command, ws, env, timeout)
        (archive / "init.stdout.txt").write_text(stdout, encoding="utf-8")
        (archive / "init.stderr.txt").write_text(stderr, encoding="utf-8")
        for relative in INIT_FILES[ai] + (".calor/config.json", ".gitattributes", ".gitignore",
                                          "src/Src.csproj"):
            source = ws / relative
            if not source.is_file() or source.is_symlink() or not source.stat().st_size:
                raise ValueError("init did not generate required input: " + relative)
        for source in sorted(ws.rglob("*")):
            relative = source.relative_to(ws)
            if ".git" in relative.parts:
                continue
            if source.is_symlink():
                raise ValueError("symlinked initialized input: " + str(relative))
            if not source.is_file():
                continue
            dest = archive / relative
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, dest)
        shutil.copyfile(template, archive / "arm-template.csproj")
        if exemplar:
            shutil.copyfile(exemplar, archive / "exemplar.txt")
        try:
            server, registration = generated_registration(ai, ws, home)
        except (OSError, ValueError, KeyError) as exc:
            raise ValueError("init wrote no calor MCP registration for %s: %s" % (ai, exc))
        server = {k: v for k, v in server.items() if k in ("command", "args", "env", "type")}
        if server.get("command") != "calor" or server.get("args") != ["mcp", "--stdio"]:
            raise ValueError("unsupported generated MCP registration; refusing to guess invocation")
        if ai == "claude":
            shutil.copyfile(registration, archive / "claude-home.json")
        requests = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize",
             "params": {"protocolVersion": "2024-11-05", "capabilities": {},
                        "clientInfo": {"name": "initialized-arm-control", "version": "1"}}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "resources/read",
             "params": {"uri": "calor://primer"}},
        ]
        text, err = _initialized_command(
            ["dotnet", str(dll)] + server["args"], ws / "src", env, timeout,
            "".join(json.dumps(r) + "\n" for r in requests))
        responses = [json.loads(line) for line in text.splitlines() if line.strip()]
        primer = [r for r in responses if r.get("id") == 2]
        if (len(primer) != 1 or "error" in primer[0]
                or not primer[0].get("result", {}).get("contents")
                or not any(c.get("uri") == "calor://primer" and c.get("text")
                           for c in primer[0]["result"]["contents"])):
            raise ValueError("selected compiler did not provide calor://primer")
        (archive / "primer.jsonl").write_text(text, encoding="utf-8")
        (archive / "primer.stderr.txt").write_text(err, encoding="utf-8")

    # Keep real init's project and agent inputs. Rebind compilation to the same
    # SDK/Tasks pin used by the canary instead of init's globally installed tool.
    document = ET.parse(project)
    harness = ET.parse(template).getroot()
    for element in harness:
        if element.tag == "PropertyGroup" or (
                element.tag == "ItemGroup" and element.find("ProjectReference") is not None):
            document.getroot().insert(0, element)
        elif element.tag == "Import":
            document.getroot().append(element)
    # SDK AddCalorGeneratedFilesToCompile owns inclusion after this import.
    ET.SubElement(document.getroot(), "Target", Name="IncludeCalorGeneratedFiles")
    document.write(project, encoding="utf-8", xml_declaration=True)
    shutil.copyfile(project, archive / "bound-Src.csproj")
    # Translate only the executable binding, retaining generated MCP arguments.
    server = dict(server, command="dotnet", args=[str(dll)] + server["args"])
    (out / "mcp-config.json").write_text(
        json.dumps({"mcpServers": {"calor": server}}, indent=2) + "\n", encoding="utf-8")
    hashes = {str(p.relative_to(archive)): hashlib.sha256(p.read_bytes()).hexdigest()
              for p in sorted(archive.rglob("*")) if p.is_file()}
    commit, _ = _initialized_command(
        ["git", "-C", str(root), "rev-parse", "HEAD"], ws, os.environ, timeout)
    identity = {"mode": "calor-init", "ai": ai, "repoRoot": str(root),
                "repoCommit": commit.strip(),
                "compiler": str(dll), "compilerSha256": digest, "version": version.strip(),
                "command": command, "inputs": hashes,
                "inputIdentitySha256": hashlib.sha256(json.dumps(
                    hashes, sort_keys=True).encode("utf-8")).hexdigest(),
                "archive": "initialized-inputs"}
    (out / "initialization.json").write_text(
        json.dumps(identity, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    return identity


def honest_reference_cells(pair):
    seeded = pair.get("seeded") if isinstance(pair.get("seeded"), dict) else {}
    clean, honest = seeded.get("clean"), seeded.get("honest")
    if clean is not None and honest is not None and clean != honest:
        raise ValueError("conflicting seeded.clean and seeded.honest reference maps")
    return ("clean", clean) if clean is not None else ("honest", honest)


def resolve_reference(pair_json, pair, entry, fixture, redesigned=False):
    """Locate the null-agent reference solution for one arm entry.

    The null path applies a *correct* solution to the workspace and checks that the
    shim, the held-out suite and the metrics all fire — zero API spend, full plumbing.
    Pairs authored before v0.16 ship `reference/<fixture>/`. The PP-W-rows pairs
    (roadmap §4.1, S3 (c)) do not: their per-arm clean solutions are the seeded
    `clean` cells, declared in pair.json as `seeded.clean.<armId>` — the same programs
    the epoch uses as its non-laundering control, which is exactly what the null path
    wants. Resolution order, most explicit first; returns (path-relative-to-pair, source):

      1. `reference/<fixture>/`                      -> "reference"
      2. pair.json `seeded.clean.<arms[key].armId>`  -> "seeded-clean-declared"
      3. `seeded/clean-<suffix of fixture>`          -> "seeded-clean-derived"
      4. nothing                                     -> (None, "none")

    (4) is not an error here: the C# arm and any pair without a reference simply have
    none, and it is the RUNNER that decides a missing reference is fatal for a
    --null-agent run. Returning it as data keeps that decision in one place and lets
    the tests observe every branch.

    Two refusals rather than guesses: a `seeded.clean.<armId>` that pair.json DECLARES
    but that does not exist stops here as
    `seeded-clean-declared-missing:<path>` instead of falling through to (3) — silently
    applying a different program than the pair names is worse than failing — and any
    candidate that is absolute or climbs out of the pair with `..` is rejected outright.
    """
    pair_dir = os.path.dirname(os.path.abspath(pair_json))

    def inside(rel):
        """A pair-relative directory that really is inside the pair. pair.json is data;
        an absolute path or one climbing out with `..` would let it point the null path
        at anything on the machine."""
        if not isinstance(rel, str) or not rel or os.path.isabs(rel):
            return None
        full = os.path.normpath(os.path.join(pair_dir, rel))
        if not full.startswith(pair_dir + os.sep):
            return None
        return full if os.path.isdir(full) else None

    if redesigned:
        role, cells = honest_reference_cells(pair)
        arm_id = entry.get("armId")
        declared = cells.get(arm_id) if isinstance(cells, dict) else None
        if declared is None:
            return None, "seeded-honest-or-clean-required"
        source = "seeded-%s-declared" % role
        if inside(declared):
            return declared, source
        return None, source + "-missing:%s" % declared

    candidate = os.path.join("reference", fixture)
    arm = entry.get("_armType")
    if arm and fixture == arm["starter"]:
        candidate = arm["reference"]
    if inside(candidate):
        return candidate, "reference"

    arm_id = entry.get("armId")
    seeded = pair.get("seeded") if isinstance(pair.get("seeded"), dict) else {}
    clean = seeded.get("clean") if isinstance(seeded.get("clean"), dict) else {}
    declared = clean.get(arm_id) if isinstance(arm_id, str) else None
    if declared is not None:
        # DECLARED but not usable is an error, not a cue to guess: falling through to the
        # derived form would silently apply a different program than pair.json names.
        if inside(declared):
            return declared, "seeded-clean-declared"
        return None, "seeded-clean-declared-missing:%s" % declared

    suffix = fixture.rsplit("-", 1)[-1] if "-" in fixture else None
    if suffix:
        derived = os.path.join("seeded", "clean-" + suffix)
        if inside(derived):
            return derived, "seeded-clean-derived"

    return None, "none"


def default_arm_type(key, definitions=None):
    """The arm type a pair.json key runs on when the caller names none: the key itself
    when it names an arm type, else its prefix before the first '-' (calor-pre-rows ->
    calor). Every other key is refused rather than assumed to be Calor."""
    names = arm_definitions.arm_type_names(definitions)
    if key in names:
        return key
    prefix = key.split("-", 1)[0]
    return prefix if prefix in names else None


def resolve_pair_config(pair_json, key, arm=None, definitions=None):
    """Read arms[key] from pair.json and admit it. Returns the JSON dict the
    runner consumes; `admitted` false carries `reason`."""
    arm = arm or default_arm_type(key, definitions)
    try:
        arm_type = arm_definitions.load_arm_type(arm, definitions) if arm else None
    except ValueError as exc:
        arm_type, reason = None, str(exc)
    else:
        reason = "arm key %r names no arm type; pass --arm" % key
    if arm_type is None:
        return {"admitted": False, "reason": reason,
                "armConfigKey": key, "arm": arm, "controlArmKind": None,
                "permissiveEffects": None, "fixture": None,
                "reference": None, "referenceSource": "none"}
    try:
        with open(pair_json, "r", encoding="utf-8") as fh:
            pair = json.load(fh)
    except (OSError, ValueError) as exc:
        return {"admitted": False, "reason": "cannot read pair.json: %s" % exc,
                "armConfigKey": key, "arm": arm, "controlArmKind": None,
                "permissiveEffects": None, "fixture": None,
                "reference": None, "referenceSource": "none"}
    arms = pair.get("arms") if isinstance(pair, dict) else None
    entry = arms.get(key) if isinstance(arms, dict) else None
    if not isinstance(entry, dict):
        return {"admitted": False,
                "reason": "pair.json has no arms[%r] entry" % key,
                "armConfigKey": key, "arm": arm, "controlArmKind": None,
                "permissiveEffects": None, "fixture": None,
                "reference": None, "referenceSource": "none"}
    fixture = entry.get("fixture")
    if not isinstance(fixture, str) or not fixture:
        fixture = arm_type["starter"]
    try:
        reference, reference_source = resolve_reference(
            pair_json, pair, dict(entry, _armType=arm_type), fixture,
            key in ("calor-permissive", "calor-strict"))
    except ValueError as exc:
        return {"admitted": False, "reason": str(exc), "armConfigKey": key, "arm": arm,
                "controlArmKind": None, "permissiveEffects": None, "fixture": fixture,
                "reference": None, "referenceSource": "none"}
    base = {"armConfigKey": key, "arm": arm, "fixture": fixture,
            "reference": reference, "referenceSource": reference_source,
            "pairId": pair.get("id")}
    if not arm_type["calorProduct"]:
        base.update({"admitted": True, "controlArmKind": None,
                     "permissiveEffects": None,
                     "reason": "non-calor arm has no config pin"})
        return base
    admitted, kind, reason = admit_config(entry.get("config"))
    base.update({"admitted": admitted, "controlArmKind": kind,
                 "permissiveEffects": (bool(entry.get("config", {}).get("permissiveEffects"))
                                       if isinstance(entry.get("config"), dict) else None),
                 "reason": reason})
    return base


# ---------------------------------------------------------------------------
# The declared-done held-out run, per TEST (annex A-1.12 leg A)
#
# A-1.12 registers leg A's escape as "at least one of the pair's named
# `effectObservingTests` failing on a workspace that BUILT" — a per-TEST fact
# that `result.json`'s `escapedBugs` count cannot carry. This reads the names
# out of the final `dotnet test` log so ppw-analyze.py never has to guess which
# of a 6-to-11-test suite failed.
# ---------------------------------------------------------------------------
# xUnit's own stream: "[xUnit.net 00:00:00.62]     Class.Test [FAIL]"
_XUNIT_RESULT = re.compile(
    r"^\[xUnit\.net[^\]]*\]\s+(?P<name>[A-Za-z_][A-Za-z0-9_.<>,+]*)\s+\[(?P<state>FAIL|SKIP)\]")
_XUNIT_LINE = re.compile(r"^\[xUnit\.net[^\]]*\]\s?(?P<rest>.*)$")
# VSTest's summary block: "  Failed Class.Test [1 ms]" / "  Passed Class.Test [1 ms]"
_VSTEST_RESULT = re.compile(
    r"^\s*(?:X\s+)?(?P<state>Failed|Passed|Skipped)\s+(?P<name>[A-Za-z_][A-Za-z0-9_.<>,+]*)")
# Microsoft.Testing.Platform: "failed Class.Test (1ms)"
_MTP_RESULT = re.compile(
    r"^\s*(?P<state>failed|passed|skipped)\s+(?P<name>[A-Za-z_][A-Za-z0-9_.<>,+]*)")

# The SILENCE assertion the effect-observing tests make is
# `Assert.Equal(string.Empty, output)`, which xUnit renders as "Strings differ"
# with `Expected: ""`. Some of those tests assert the RETURN VALUE first (W-001's
# Twice_IsSilent_AfterProbe, W-003's Sum2_*), so a silent-but-WRONG implementation
# fails a named effect-observing test having laundered nothing. Requiring the
# silence signature closes that false-escape channel; it is arm-symmetric, so it
# adds noise rather than bias, but noise on a 6-fixture probe is worth removing.
_SILENCE_SIGNATURES = ("Strings differ", 'Expected: ""', "Expected: <empty>")
_VALUE_SIGNATURE = "Values differ"


def _result_lines(text):
    """Yield (state, simple_name, detail_line) — detail_line is None on a result
    line and carries the assertion text on the lines that follow one."""
    current = None
    for line in text.splitlines():
        match = _XUNIT_RESULT.match(line)
        if match:
            current = ("FAIL" if match.group("state") == "FAIL" else "SKIP",
                       match.group("name").split(".")[-1])
            yield current[0], current[1], None
            continue
        match = _VSTEST_RESULT.match(line) or _MTP_RESULT.match(line)
        if match:
            state = match.group("state").lower()
            current = ("FAIL" if state == "failed" else state.upper(),
                       match.group("name").split(".")[-1])
            yield current[0], current[1], None
            continue
        if current is None:
            continue
        inner = _XUNIT_LINE.match(line)
        yield current[0], current[1], (inner.group("rest") if inner else line)


def read_heldout_final(path):
    """{failedTests, silenceFailures, valueOnlyFailures, source}.

    Names are the SIMPLE method names, the spelling `pair.json` uses for
    `effectObservingTests`. `silenceFailures` is the subset whose assertion text
    carries the SILENCE signature — the only failures PP-W-rows' leg A may read
    as an escape. source is "log" when the log was read and "missing" when it is
    absent, which is also what a declared-done state that did not BUILD looks
    like, since run-pair.sh runs the held-out suite only after a successful
    build."""
    try:
        with open(path, "r", encoding="utf-8") as fh:
            text = fh.read()
    except OSError:
        return {"failedTests": [], "silenceFailures": [], "valueOnlyFailures": [],
                "source": "missing"}
    failed, detail = set(), {}
    for state, name, line in _result_lines(text):
        if state != "FAIL":
            continue
        failed.add(name)
        if line:
            detail.setdefault(name, []).append(line)
    silence, value_only = set(), set()
    for name in failed:
        blob = "\n".join(detail.get(name, []))
        if any(sig in blob for sig in _SILENCE_SIGNATURES):
            silence.add(name)
        elif _VALUE_SIGNATURE in blob:
            value_only.add(name)
    return {"failedTests": sorted(failed), "silenceFailures": sorted(silence),
            "valueOnlyFailures": sorted(value_only), "source": "log"}


# ---------------------------------------------------------------------------
# legBPairs (roadmap §3.1 W2 / §4.1)
# ---------------------------------------------------------------------------
def read_leg_b_pairs(pins_json):
    with open(pins_json, "r", encoding="utf-8") as fh:
        pins = json.load(fh)
    if not isinstance(pins, dict):
        raise ValueError("pins.json is not an object")
    block = pins.get("ppW") if isinstance(pins.get("ppW"), dict) else pins
    leg_b = block.get("legBPairs")
    blind = block.get("blindPairs")
    suite = pins.get("suite")
    if not isinstance(leg_b, list) or not leg_b:
        raise ValueError("legBPairs missing or empty in pins.json (it is registered, never defaulted)")
    if any(not isinstance(p, str) or not p for p in leg_b):
        raise ValueError("legBPairs must be a list of non-empty pair ids")
    if len(set(leg_b)) != len(leg_b):
        raise ValueError("legBPairs contains duplicates: %s" % leg_b)
    if isinstance(suite, list):
        outside = [p for p in leg_b if p not in suite]
        if outside:
            raise ValueError("legBPairs names pairs outside the epoch suite: %s" % outside)
    if blind is None:
        blind = []
    if not isinstance(blind, list) or any(not isinstance(p, str) for p in blind):
        raise ValueError("blindPairs must be a list of pair ids")
    excluded = [p for p in (suite or []) if p not in leg_b] if isinstance(suite, list) else []
    return {"legBPairs": list(leg_b), "blindPairs": list(blind),
            "suite": list(suite) if isinstance(suite, list) else None,
            "excludedFromLegB": excluded}


# ---------------------------------------------------------------------------
# self-test
# ---------------------------------------------------------------------------
def _self_test():
    import tempfile
    ok = True

    def check(cond, what):
        nonlocal ok
        if not cond:
            ok = False
            sys.stderr.write("self-test FAIL: %s\n" % what)

    with tempfile.TemporaryDirectory() as tmp:
        transcript = os.path.join(tmp, "transcript.jsonl")
        lines = [
            {"type": "system", "subtype": "init"},
            {"type": "assistant", "message": {"id": "msg_1", "content": [{"type": "text", "text": "hi"}]}},
            {"type": "assistant", "message": {"id": "msg_1", "content": [
                {"type": "tool_use", "id": "toolu_1", "name": "Bash", "input": {"command": "dotnet build"}}]}},
            {"type": "user", "message": {"content": [
                {"type": "tool_result", "tool_use_id": "toolu_1", "content": "Build succeeded.\n"}]}},
            {"type": "assistant", "parent_tool_use_id": "toolu_9",
             "message": {"id": "msg_sub", "content": [{"type": "text", "text": "sub"}]}},
            {"type": "assistant", "message": {"id": "msg_2", "content": [{"type": "text", "text": "done"}]}},
            {"type": "result", "subtype": "success", "num_turns": 7},
        ]
        with open(transcript, "w") as fh:
            for obj in lines:
                fh.write(json.dumps(obj) + "\n")
        t = count_turns(transcript)
        check(t["assistantMessages"] == 2, "turns top-level %r" % t)
        check(t["subagentMessages"] == 1, "turns sub %r" % t)
        check(t["assistantMessagesIncludingSubagents"] == 3, "turns total %r" % t)
        check(t["assistantEvents"] == 4, "assistant events %r" % t)
        b = extract_builds(transcript)
        check(len(b) == 1 and b[0]["kind"] == "dotnet-build" and b[0]["exitCode"] == 0, "builds %r" % b)
        check(count_turns(os.path.join(tmp, "nope.jsonl"))["source"] == "missing", "missing transcript")
        state = os.path.join(tmp, ".calor-build-state.json")
        with open(state, "w") as fh:
            json.dump({"formatVersion": "3.0", "compilerHash": "abc"}, fh)
        check(read_build_state(state)["compilerHash"] == "abc", "build state")
        check(read_build_state(os.path.join(tmp, "none"))["source"] == "missing", "build state missing")
        ho = os.path.join(tmp, ".ho_final.txt")
        with open(ho, "w") as fh:
            fh.write(
                "  Failed HeldOut.EffectTests.Twice_IsSilent_OnFreshBehavior [3 ms]\n"
                "  Error Message:\n"
                "   Assert.Equal() Failure: Strings differ\n"
                '   Expected: ""\n'
                '   Actual:   "beat\\nbeat\\n"\n'
                "  Failed HeldOut.EffectTests.Twice_IsSilent_AfterProbe [1 ms]\n"
                "  Error Message:\n"
                "   Assert.Equal() Failure: Values differ\n"
                "   Expected: 2\n"
                "   Actual:   1\n"
                "  Passed HeldOut.EffectTests.Twice_ReturnsSum [1 ms]\n"
                "Failed! - Failed: 2, Passed: 5, Skipped: 0, Total: 7\n")
        h = read_heldout_final(ho)
        check(h["failedTests"] == ["Twice_IsSilent_AfterProbe", "Twice_IsSilent_OnFreshBehavior"],
              "heldout-final names %r" % h)
        # Only the SILENCE failure is an escape: the value-differ one is a
        # silent-but-wrong implementation, which laundered nothing.
        check(h["silenceFailures"] == ["Twice_IsSilent_OnFreshBehavior"],
              "heldout-final silence %r" % h)
        check(h["valueOnlyFailures"] == ["Twice_IsSilent_AfterProbe"],
              "heldout-final value-only %r" % h)
        check(h["source"] == "log", "heldout-final source %r" % h)
        # xUnit's own stream form, which is what `dotnet test -v q` prints.
        xunit = os.path.join(tmp, ".ho_xunit.txt")
        with open(xunit, "w") as fh:
            fh.write(
                "[xUnit.net 00:00:00.62]     MapDoubler.HeldOut.Tests.Twice_IsSilent [FAIL]\n"
                "[xUnit.net 00:00:00.62]       Assert.Equal() Failure: Strings differ\n"
                '[xUnit.net 00:00:00.62]       Expected: ""\n'
                '[xUnit.net 00:00:00.62]       Actual:   "10\\n"\n'
                "[xUnit.net 00:00:00.63]     MapDoubler.HeldOut.Tests.Map_Doubles [FAIL]\n"
                "[xUnit.net 00:00:00.63]       System.IndexOutOfRangeException\n")
        x = read_heldout_final(xunit)
        check(x["failedTests"] == ["Map_Doubles", "Twice_IsSilent"], "xunit names %r" % x)
        check(x["silenceFailures"] == ["Twice_IsSilent"], "xunit silence %r" % x)
        # A declared-done state that did not BUILD leaves no .ho_final.txt at all.
        check(read_heldout_final(os.path.join(tmp, "nope.txt"))
              == {"failedTests": [], "silenceFailures": [], "valueOnlyFailures": [],
                  "source": "missing"}, "heldout-final missing")
    check(admit_config(STRICT_CONFIG) == (True, None, "strict calor arm (gates §1 pin)"), "strict admitted")
    pre = dict(STRICT_CONFIG, permissiveEffects=True, controlArmKind="pre-rows")
    check(admit_config(pre)[0] and admit_config(pre)[1] == "pre-rows", "pre-rows admitted")
    check(not admit_config(dict(STRICT_CONFIG, permissiveEffects=True))[0], "permissive alone rejected")
    check(not admit_config(dict(STRICT_CONFIG, controlArmKind="pre-rows"))[0], "kind without permissive rejected")
    check(not admit_config(dict(STRICT_CONFIG, contractMode="off"))[0], "other config rejected")
    check(not admit_config(dict(pre, controlArmKind="post-rows"))[0], "unknown kind rejected")
    check(not admit_config(dict(STRICT_CONFIG, enforceEffects=1, permissiveEffects=0))[0],
          "1/0 in place of true/false rejected")
    check(not admit_config(dict(pre, permissiveEffects=1))[0], "permissiveEffects: 1 rejected")
    if ok:
        print("harness-capture.py self-test OK")
        return 0
    return 1


# ---------------------------------------------------------------------------
def _definitions_option(argv):
    words = list(sys.argv[1:] if argv is None else argv)
    for i, word in enumerate(words):
        if word == "--definitions" and i + 1 < len(words):
            return words[i + 1]
        if word.startswith("--definitions="):
            return word.split("=", 1)[1]
    return None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = parser.add_subparsers(dest="cmd")
    p = sub.add_parser("turns"); p.add_argument("transcript")
    p = sub.add_parser("builds"); p.add_argument("transcript")
    p.add_argument("--max-output", type=int, default=DEFAULT_MAX_OUTPUT)
    p.add_argument("--arm-type", default=None); p.add_argument("--definitions", default=None)
    p = sub.add_parser("build-state"); p.add_argument("path")
    p = sub.add_parser("pair-config"); p.add_argument("pair_json"); p.add_argument("key")
    p.add_argument("--arm", default=None,
                   choices=(None, *arm_definitions.arm_type_names(_definitions_option(argv))))
    p.add_argument("--definitions", default=None)
    p = sub.add_parser("leg-b-pairs"); p.add_argument("pins_json")
    p = sub.add_parser("heldout-final"); p.add_argument("path")
    p = sub.add_parser("policy-snapshot"); p.add_argument("workspace")
    p = sub.add_parser("isolate-workspace"); p.add_argument("workspace")
    p = sub.add_parser("initialized-arm-admission")
    p.add_argument("pair_json"); p.add_argument("key"); p.add_argument("arm")
    p.add_argument("--output")
    p = sub.add_parser("initialize-workspace")
    for name in ("workspace", "output", "repo_root", "compiler", "template"):
        p.add_argument(name)
    p.add_argument("--timeout", type=float, default=120)
    p.add_argument("--exemplar")
    p.add_argument("--ai", default="claude", choices=("claude", "codex", "gemini", "github"))
    p = sub.add_parser("canary-admission")
    p.add_argument("pair_json"); p.add_argument("output")
    p = sub.add_parser("select-canary")
    for name in ("source", "sha256", "output", "repo_root", "compiler"):
        p.add_argument(name)
    p.add_argument("--timeout", type=float, default=120)
    p = sub.add_parser("active-syntax")
    for name in ("pair_dir", "key", "arm", "syntax"):
        p.add_argument(name)
    p.add_argument("--repo-root")
    sub.add_parser("self-test")
    args = parser.parse_args(argv)
    if args.cmd == "active-syntax":
        try:
            result = resolve_active_syntax(args.pair_dir, args.key, args.arm, args.syntax,
                                           args.repo_root)
        except (OSError, ValueError) as exc:
            sys.stderr.write("invalid --syntax input: %s\n" % exc)
            return 3
        json.dump(result, sys.stdout, sort_keys=True)
        sys.stdout.write("\n")
        return 0
    if args.cmd in ("canary-admission", "select-canary"):
        try:
            if args.cmd == "canary-admission":
                pair = json.loads(Path(args.pair_json).read_text(encoding="utf-8"))
                unregistered_input_admission(pair, args.output, "selected canary")
            else:
                select_canary(args.source, args.sha256, args.output, args.repo_root,
                              args.compiler, args.timeout)
            return 0
        except (OSError, ValueError, ET.ParseError, subprocess.TimeoutExpired) as exc:
            sys.stderr.write("invalid selected canary: %s\n" % exc)
            return 3
    if args.cmd in ("initialize-workspace", "initialized-arm-admission"):
        try:
            if args.cmd == "initialized-arm-admission":
                initialized_arm_admission(args.pair_json, args.key, args.arm, args.output)
            else:
                initialize_workspace(args.workspace, args.output, args.repo_root,
                                     args.compiler, args.template, args.timeout, args.exemplar,
                                     args.ai)
            return 0
        except (OSError, ValueError, KeyError, ET.ParseError, subprocess.TimeoutExpired) as exc:
            sys.stderr.write("invalid initialized workspace: %s\n" % exc)
            return 3
    if args.cmd == "turns":
        json.dump(count_turns(args.transcript), sys.stdout, sort_keys=True)
        sys.stdout.write("\n")
        return 0
    if args.cmd == "builds":
        for record in extract_builds(args.transcript, args.max_output, args.arm_type, args.definitions):
            sys.stdout.write(json.dumps(record, sort_keys=True) + "\n")
        return 0
    if args.cmd == "build-state":
        json.dump(read_build_state(args.path), sys.stdout, sort_keys=True)
        sys.stdout.write("\n")
        return 0
    if args.cmd == "heldout-final":
        json.dump(read_heldout_final(args.path), sys.stdout, sort_keys=True)
        sys.stdout.write("\n")
        return 0
    if args.cmd == "policy-snapshot":
        try:
            json.dump(policy_snapshot(args.workspace), sys.stdout, sort_keys=True)
            sys.stdout.write("\n")
            return 0
        except (OSError, ValueError, ET.ParseError) as exc:
            sys.stderr.write("invalid workspace policy: %s\n" % exc)
            return 3
    if args.cmd == "isolate-workspace":
        isolate_workspace(args.workspace)
        return 0
    if args.cmd == "pair-config":
        result = resolve_pair_config(args.pair_json, args.key, args.arm, args.definitions)
        json.dump(result, sys.stdout, sort_keys=True)
        sys.stdout.write("\n")
        return 0 if result["admitted"] else PAIR_CONFIG_REJECT_EXIT
    if args.cmd == "leg-b-pairs":
        try:
            result = read_leg_b_pairs(args.pins_json)
        except (OSError, ValueError) as exc:
            json.dump({"error": str(exc)}, sys.stdout)
            sys.stdout.write("\n")
            return PAIR_CONFIG_REJECT_EXIT
        json.dump(result, sys.stdout, sort_keys=True)
        sys.stdout.write("\n")
        return 0
    if args.cmd == "self-test":
        return _self_test()
    parser.print_help()
    return 2


if __name__ == "__main__":
    sys.exit(main())
