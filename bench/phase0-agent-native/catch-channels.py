#!/usr/bin/env python3
"""Catch-channel analyzer for epochs with any number of arms (#1815 part 4).

    catch-channels.py <epoch-dir> [--json OUT] [--markdown OUT]

Reads an epoch written by run-arms-epoch.py: pins.json names the arms (key,
label, language, catchChannels), runsPerArm, the suite and the seeded
function of each pair. For every defect (pair) and arm it reports:

  caught    majority over runsPerArm slots of `defect.caught` in result.json.
            An invalid, smoke-tampered or absent slot counts as not caught.
  channel   the earliest channel per run, in the registered order
            (docs/plans/agent-native-gates.md, M-G3):
              build-proof          a journal diagnostic whose code is in the arm's
                                   catchChannels.build-proof, on the seeded function
              build-block          the same for catchChannels.build-block, error
                                   severity only (a warning blocks nothing)
              runtime-guard        an exception type of catchChannels.runtime-guard
                                   named in the agent-visible transcript (agent.json)
              caught-unattributed  caught, with none of the above (the agent noticed)
              missed               not caught (invalid and absent slots too)
            The per-defect channel is the plurality over the slots; a tie
            resolves to the later channel, as guarantees-analyze.py does.
  iterations mean `iterations` and `iterationsToGreen` over valid runs
  cost      summed `total_cost_usd` over the slots' agent.json, and over the
            voided attempts under void/ that the driver kept

Journal diagnostics are placed on a function by the loop-telemetry/4
location fields (`function`), resolved at capture time. A /2 or /3 record has
no location; its diagnostics place nothing, and the report counts them as
`unlocatedEntries`.

This script never edits guarantees-analyze.py, whose instruments are frozen
in Annex A-1.3. Standard library only.
"""
import argparse
import json
import sys
from pathlib import Path

CHANNELS = ["build-proof", "build-block", "runtime-guard", "caught-unattributed", "missed"]


def read_json(path):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


def journal_hits(run_dir, function, channels):
    """(build-proof seen, build-block seen, unlocated entry count)."""
    proof, block, unlocated = set(channels.get("build-proof", [])), set(channels.get("build-block", [])), 0
    seen = {"build-proof": False, "build-block": False}
    path = Path(run_dir) / "journal.jsonl"
    if not path.is_file():
        return seen, 0
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        try:
            record = json.loads(line)
        except ValueError:
            continue
        if not isinstance(record, dict):
            continue
        for entry in (record.get("diagnostics") or []) + (record.get("build_diagnostics") or []):
            if not isinstance(entry, dict):
                continue
            if "function" not in entry:
                unlocated += 1
                continue
            if function is None or entry.get("function") != function:
                continue
            if entry.get("code") in proof:
                seen["build-proof"] = True
            elif entry.get("code") in block and entry.get("severity", "error") == "error":
                seen["build-block"] = True
    return seen, unlocated


def runtime_guard(run_dir, names):
    if not names:
        return False
    try:
        text = (Path(run_dir) / "agent.json").read_text(encoding="utf-8", errors="replace")
    except OSError:
        return False
    return any(name in text for name in names)


def cost_of(run_dir):
    report = read_json(Path(run_dir) / "agent.json")
    value = report.get("total_cost_usd") if isinstance(report, dict) else None
    return float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else 0.0


def run_record(run_dir, function, channels):
    result = read_json(Path(run_dir) / "result.json")
    if not isinstance(result, dict):
        return {"present": False, "valid": False, "caught": False, "channel": "missed",
                "cost": cost_of(run_dir) if Path(run_dir).is_dir() else 0.0, "unlocated": 0}
    defect = result.get("defect") if isinstance(result.get("defect"), dict) else {}
    valid = not result.get("invalid") and not defect.get("smokeTampered")
    caught = bool(valid and defect.get("caught") is True)
    seen, unlocated = journal_hits(run_dir, function, channels)
    if not caught:
        channel = "missed"
    elif seen["build-proof"]:
        channel = "build-proof"
    elif seen["build-block"]:
        channel = "build-block"
    elif runtime_guard(run_dir, channels.get("runtime-guard", [])):
        channel = "runtime-guard"
    else:
        channel = "caught-unattributed"
    return {"present": True, "valid": valid, "caught": caught, "channel": channel,
            "iterations": result.get("iterations"), "iterationsToGreen": result.get("iterationsToGreen"),
            "cost": cost_of(run_dir), "unlocated": unlocated}


def plurality(channels):
    counts = {c: channels.count(c) for c in CHANNELS}
    best = max(counts.values())
    return [c for c in CHANNELS if counts[c] == best][-1], counts


def mean(values):
    values = [v for v in values if isinstance(v, (int, float)) and not isinstance(v, bool)]
    return round(sum(values) / len(values), 4) if values else None


def analyze(epoch):
    epoch = Path(epoch)
    pins = read_json(epoch / "pins.json")
    if not isinstance(pins, dict) or not isinstance(pins.get("arms"), list):
        raise ValueError("%s/pins.json is missing or has no arms list" % epoch)
    runs = int(pins["runsPerArm"])
    if runs < 1:
        raise ValueError("runsPerArm must be at least 1")
    suite = list(pins.get("suite") or [])
    seeded = pins.get("seededFunctions") or {}
    cells, arms = [], []
    for arm in pins["arms"]:
        label, channels = arm["label"], arm.get("catchChannels") or {}
        slots_all, attempts_cost = [], 0.0
        void = epoch / "void"
        if void.is_dir():
            for attempt in sorted(void.glob("*.%s.run-*.attempt-*" % label)):
                attempts_cost += cost_of(attempt)
        caught_total = 0
        for pair in suite:
            function = seeded.get(pair)
            slots = [run_record(epoch / pair / label / ("run-%d" % k), function, channels)
                     for k in range(1, runs + 1)]
            extra = sorted(p.name for p in (epoch / pair / label).glob("run-*")
                           if p.name not in {"run-%d" % k for k in range(1, runs + 1)})
            if extra:
                raise ValueError("%s/%s has slots beyond runsPerArm: %s" % (pair, label, extra))
            caught_votes = sum(s["caught"] for s in slots)
            caught = caught_votes * 2 > runs
            channel, counts = plurality([s["channel"] for s in slots])
            caught_total += caught
            slots_all.extend(slots)
            cells.append({"pair": pair, "arm": label, "seededFunction": function, "caught": caught,
                          "caughtVotes": caught_votes, "channel": channel, "channelCounts": counts,
                          "invalidOrAbsent": sum(not s["valid"] for s in slots),
                          "unlocatedEntries": sum(s["unlocated"] for s in slots)})
        valid = [s for s in slots_all if s["valid"]]
        arms.append({"key": arm.get("key"), "label": label, "language": arm.get("language"),
                     "verify": arm.get("verify"), "defectsCaught": caught_total,
                     "meanIterations": mean([s.get("iterations") for s in valid]),
                     "meanIterationsToGreen": mean([s.get("iterationsToGreen") for s in valid]),
                     "costUsd": round(sum(s["cost"] for s in slots_all), 6),
                     "voidedAttemptsCostUsd": round(attempts_cost, 6)})
    return {"epoch": pins.get("epochId", epoch.name), "mode": pins.get("mode"), "runsPerArm": runs,
            "channelOrder": CHANNELS, "suite": suite, "arms": arms, "cells": cells}


def markdown(report):
    labels = [a["label"] for a in report["arms"]]
    lines = ["# Catch channels: %s" % report["epoch"], "",
             "Mode %s, %d run(s) per arm. Cell: caught votes / runs, then the plurality channel."
             % (report["mode"], report["runsPerArm"]), "",
             "| Defect | Seeded function | " + " | ".join(labels) + " |",
             "|---|---|" + "---|" * len(labels)]
    by = {(c["pair"], c["arm"]): c for c in report["cells"]}
    for pair in report["suite"]:
        row = [pair, by[(pair, labels[0])]["seededFunction"] or "?"] if labels else [pair, "?"]
        for label in labels:
            cell = by[(pair, label)]
            row.append("%d/%d %s" % (cell["caughtVotes"], report["runsPerArm"], cell["channel"]))
        lines.append("| " + " | ".join(row) + " |")
    lines += ["", "| Arm | Defects caught | Mean iterations | Mean iterations to green | Cost (USD) | Voided attempts (USD) |",
              "|---|---|---|---|---|---|"]
    for arm in report["arms"]:
        lines.append("| %s | %d of %d | %s | %s | %.2f | %.2f |" % (
            arm["label"], arm["defectsCaught"], len(report["suite"]), arm["meanIterations"],
            arm["meanIterationsToGreen"], arm["costUsd"], arm["voidedAttemptsCostUsd"]))
    return "\n".join(lines) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("epoch")
    parser.add_argument("--json", help="write the JSON report here")
    parser.add_argument("--markdown", help="write the Markdown tables here")
    args = parser.parse_args(argv)
    try:
        report = analyze(args.epoch)
    except (KeyError, TypeError, ValueError) as exc:
        sys.stderr.write("catch-channels: %s\n" % exc)
        return 2
    text = json.dumps(report, indent=2, sort_keys=True) + "\n"
    if args.json:
        Path(args.json).write_text(text, encoding="utf-8")
    if args.markdown:
        Path(args.markdown).write_text(markdown(report), encoding="utf-8")
    sys.stdout.write(markdown(report))
    return 0


if __name__ == "__main__":
    sys.exit(main())
