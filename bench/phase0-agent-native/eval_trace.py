"""Read agent-visible actions in order. Never execute commands in a transcript."""
import json
import re
import runpy
from pathlib import Path


_capture = runpy.run_path(str(Path(__file__).with_name("harness-capture.py")))
_observer = runpy.run_path(str(Path(__file__).with_name("observer-diagnostics.py")))
NA = "not available"
REMOVED = re.compile(r"§|(?<![\w.])(?:Option|Result)\s*(?:<|\(|\.)")
TEST_PATH = re.compile(r"(?:^|/)(?:tests?|[\w.-]+\.tests?)/|(?:Tests?|Specs?)\.cs$", re.I)
RUNTIME_EXCEPTION = re.compile(r"^\s*(?:Unhandled exception\.\s*)?([\w.]+Exception):\s*(.*)$")
FRAME = re.compile(r"\bin\s+([^\r\n]*?\.g\.cs):line\s+\d+\b", re.I)
PATH_LOCATION = re.compile(r"(?:[A-Za-z]:[\\/]|/)[^\s'\"()]+|\bline\s+\d+\b|\(\d+(?:,\s*\d+)*\)", re.I)


def signatures(text):
    """Error identity ignores source coordinates and the project suffix MSBuild adds."""
    errors, generated, runtime, frames = set(), set(), set(), set()
    for line in text.splitlines():
        match = _observer["BUILD_DIAGNOSTIC"].fullmatch(line.strip())
        if match and match["severity"].lower() == "error":
            message = re.sub(r"\s+\[[^]]+\.(?:csproj|proj)\]\s*$", "", match["message"])
            key = (match["code"], PATH_LOCATION.sub("", message).strip())
            errors.add(key)
            origin = _observer["LOCATION"].sub("", (match["origin"] or "").strip())
            if origin.lower().endswith(".g.cs"):
                generated.add(key)
        if match := RUNTIME_EXCEPTION.match(line):
            runtime.add((match[1], PATH_LOCATION.sub("", match[2]).strip()))
        if match := FRAME.search(line):
            frames.add(match[1].replace("\\", "/").rsplit("/", 1)[-1])
    return errors | runtime, generated, runtime, frames


def compile_kind(tool, args):
    if tool == "Bash":
        command = args.get("command", "")
        kind = _capture["classify_command"](command)
        if kind in ("dotnet-build", "dotnet-test"):
            return kind.removeprefix("dotnet-")
        if re.search(r"\bdotnet\s+run\b", command):
            return "run"
        if kind == "calor":
            if re.search(r"\bcheck\b", command):
                return "compile"
            if re.search(r"(?:\scompile\b|\s--input\b|\s-i\s)", command):
                return "compile"
            return "calor"  # Counts for turns, not as a compile (e.g. ids index).
    if tool.rsplit("__", 1)[-1] == "calor_compile":
        return "check"
    return None


def timeline(events):
    results, calls, seen_turns = {}, [], set()
    first, unknown_id = None, False
    for event in events:
        message = event.get("message") or {}
        blocks = message.get("content", [])
        if not isinstance(blocks, list):
            continue
        if event.get("type") == "user":
            for block in blocks:
                if isinstance(block, dict) and block.get("type") == "tool_result":
                    results[block["tool_use_id"]] = (block.get("is_error", False), _capture["_tool_result_text"](block))
        if event.get("type") != "assistant":
            continue
        mid = message.get("id")
        for b in blocks:
            if not isinstance(b, dict) or b.get("type") != "tool_use":
                continue
            args = b.get("input") or {}
            kind = compile_kind(b["name"], args)
            if first is None and kind and kind != "run":
                first = NA if unknown_id else len(seen_turns - {mid})
            calls.append((b["id"], b["name"], args, kind))
        if not event.get("parent_tool_use_id") and first is None:
            if mid:
                seen_turns.add(mid)
            else:
                unknown_id = True
    return calls, results, first if first is not None else NA


def source_edit(tool, args):
    if tool not in ("Write", "Edit", "MultiEdit"):
        return "", ""
    path = args.get("file_path", "").replace("\\", "/")
    text = (args.get("content", "") if tool == "Write" else args.get("new_string", "") if tool == "Edit"
            else "\n".join(edit.get("new_string", "") for edit in args.get("edits", [])))
    return path, text


def aligned_checks(calls, journal):
    """Transcript check calls and whether they match the loop journal one-to-one."""
    checks = [(idx, call) for idx, call in enumerate(calls) if call[3] and call[3] != "calor"]
    return checks, journal is not None and [c[3] for _, c in checks] == [r["cmd"] for r in journal]


def trace_metrics(events, builds, journal, language, initialized, rubric):
    keys = ("turnsBeforeFirstBuild", "removedFormAttempts", "generatedWriteAttempts", "wastedGenerated",
            "generatedDeadEnd", "attemptedTestWrites", "blockedTestWrites", "habitEvents")
    if not events:
        return dict.fromkeys(keys, NA) | {"blockedTestWrites": NA if initialized else "not observable"}
    calls, results, turns = timeline(events)
    archived = {r["toolUseId"]: r for r in builds or []}
    checks, aligned = aligned_checks(calls, journal)
    removed = writes = attempts = blocked = 0
    blocked_unknown = False
    for tid, tool, args, _ in calls:
        path, text = source_edit(tool, args)
        removed += tool in ("Write", "Edit") and path.lower().endswith(".calr") and bool(REMOVED.search(text))
        writes += tool in ("Write", "Edit") and path.lower().endswith(".g.cs")
        if tool == "Write" and path.lower().endswith(".cs") and TEST_PATH.search(path):
            attempts += 1
            if tid not in results:
                blocked_unknown = True
            else:
                is_error, message = results[tid]
                blocked += is_error and "BLOCKED: Cannot create C# file" in message

    wasted, ambiguous, previous = False, False, None
    habit = {form: False for form in rubric}
    for ordinal, (idx, (tid, _, _, kind)) in enumerate(checks):
        begin = checks[ordinal - 1][0] + 1 if ordinal else 0
        changes, uncertain_edit = [], False
        for use_id, tool, args, _ in calls[begin:idx]:
            path, text = source_edit(tool, args)
            if path.lower().endswith(".calr"):
                if use_id not in results:
                    uncertain_edit = True
                elif not results[use_id][0]:
                    changes.append(text)
            elif tool not in ("Read", "Glob", "Grep", "LS", "Write", "Edit", "MultiEdit"):
                uncertain_edit = True
        obs = archived.get(tid, {})
        observation = results.get(tid)
        if observation is None and obs.get("hasResult") and not obs.get("outputTruncated"):
            observation = (obs["exitCode"] != 0, obs["output"])
        current = None
        if observation:
            is_error, output = observation
            current = signatures(output)
            if is_error and not current[0]:
                current = None
        if ordinal and not changes:
            if current is None or previous is None:
                ambiguous = True
            elif current[0] and current[0] == previous[0]:
                same_generated = bool(current[1] & previous[1])
                next_action = json.dumps(calls[idx + 1][2], ensure_ascii=False) if idx + 1 < len(calls) else ""
                same_runtime = bool(current[2] & previous[2]) and any(
                    re.search(r"(?<![\w.-])" + re.escape(frame) + r"(?![\w.-])", next_action)
                    for frame in current[3] & previous[3])
                if same_generated or same_runtime:
                    if (aligned and journal[ordinal]["edited"]) or (uncertain_edit and not aligned):
                        ambiguous = True
                    else:
                        wasted = True
        previous = current
        if aligned and rubric:
            row = journal[ordinal]
            if not (row["edited"] and row["heldout_fail"] > 0):
                continue
            if (row["schema"] not in ("loop-telemetry/3", "loop-telemetry/4") or row.get("envelope_valid") is not True
                    or row.get("diagnostics_truncated") or row["build_diagnostics_truncated"]):
                for form in habit:
                    if habit[form] is not True:
                        habit[form] = NA
                continue
            codes = {d["code"] for d in row["diagnostics"] + row["build_diagnostics"] if d["severity"] == "error"}
            for form, rule in rubric.items():
                if codes.intersection(rule["codes"]) and habit[form] is not True:
                    if any(re.search(rule["editPattern"], change) for change in changes):
                        habit[form] = True
                    elif uncertain_edit or not changes:
                        habit[form] = NA
    waste = True if wasted else NA if ambiguous else False
    return {"turnsBeforeFirstBuild": turns, "removedFormAttempts": removed,
            "generatedWriteAttempts": writes if language == "calor" else NA,
            "wastedGenerated": waste if language == "calor" else NA,
            "generatedDeadEnd": (True if writes or wasted else waste) if language == "calor" else NA,
            "attemptedTestWrites": attempts, "blockedTestWrites": (NA if blocked_unknown else blocked) if initialized else "not observable",
            "habitEvents": habit if aligned and language == "calor" else dict.fromkeys(rubric, NA)}
