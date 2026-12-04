#!/usr/bin/env python3
"""Stage-1 API-price-equivalent telemetry stops; never an estimate of actual charges."""
import argparse
from decimal import Decimal, DecimalException
import json
from pathlib import Path
import sys

CEILING = Decimal("800")
STOP_FRACTION = Decimal("0.90")
SINGLE_RUN_LIMIT = Decimal("20")
# Machine labels of the registered Stage-1 arms (displayed as A, B′, B and C#).
STAGE1_ARMS = {"A": "calor", "B-prime": "calor", "B": "calor", "csharp": "csharp"}
# Registered Stage-1 pairs (registrations/eval-0.30.json design.pairs); order is free.
STAGE1_PAIRS = ("N1-003-csv-row", "W3-003-kv-journal", "W1-002-usage-billing",
                "W2-003-window-stats", "W2-004-interval-clip")


def unique_object(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError("duplicate JSON field")
        result[key] = value
    return result


def read_json(path):
    return json.loads(Path(path).read_text(), parse_float=Decimal, object_pairs_hook=unique_object)


def write_state(path, state):
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(state, indent=2) + "\n")
    temporary.replace(path)


def initialize(path, pins, runs, pairs):
    if path.exists() or runs < 2 or not pairs or len(set(pairs)) != len(pairs):
        raise ValueError("cost guards require a new state, at least two runs and distinct nonempty pairs")
    if set(pairs) != set(STAGE1_PAIRS):
        raise ValueError("cost guards require exactly the registered pairs " + ", ".join(STAGE1_PAIRS))
    entries = read_json(pins)["armList"]
    labels = [entry["label"] for entry in entries]
    if (len(labels) != len(STAGE1_ARMS) or set(labels) != set(STAGE1_ARMS)
            or any(entry.get("arm") != STAGE1_ARMS[entry["label"]] for entry in entries)):
        raise ValueError("cost guards require exactly the arm labels A, B-prime, B and csharp, "
                         "with csharp on arm csharp and A, B-prime and B on arm calor")
    write_state(path, {
        "measure": "API-price-equivalent USD, not actual charges",
        "ceilingUsd": str(CEILING), "stopFraction": str(STOP_FRACTION),
        "singleRunLimitUsd": str(SINGLE_RUN_LIMIT), "runsPerCell": runs,
        "cells": [{"pair": pair, "label": label} for pair in pairs for label in labels],
        "records": [], "estimatedTotalUsd": "0", "projectionUsd": None,
        "stopped": False, "reason": None, "costComplete": True,
    })


def observe(path, output, pair, label, run, runner_exit=0):
    state = read_json(path)
    if state["stopped"]:
        raise ValueError("cost guard is already stopped; a new authorised plan is required")
    position = len(state["records"])
    cells = state["cells"]
    expected = cells[position % len(cells)]
    if (expected != {"pair": pair, "label": label}
            or run != position // len(cells) + 1 or run > state["runsPerCell"]):
        raise ValueError("cost observations must follow the round-major plan exactly once")

    estimate = None
    reason = None
    try:
        results = list(output.rglob("result.json"))
        if len(results) != 1:
            raise ValueError("expected exactly one archived result")
        result = read_json(results[0])
        report = read_json(results[0].with_name("agent.json"))
        value = report.get("total_cost_usd") if isinstance(report, dict) else None
        if type(value) not in (int, Decimal):
            raise ValueError("missing or nonnumeric total_cost_usd")
        estimate = Decimal(value)
        if not estimate.is_finite() or estimate < 0:
            estimate = None
            raise ValueError("total_cost_usd must be finite and nonnegative")
        if result.get("pair") != pair or result.get("run") != run:
            reason = "result-identity-mismatch"
        elif result.get("invalid") is not False:
            reason = "invalid-or-unattested-run"
        if any(output.rglob("invalid.txt")):
            reason = "invalid-attempt-costs-not-complete"
    except (OSError, ValueError, AttributeError, DecimalException):
        reason = "missing-or-invalid-cost-data"

    state["records"].append({
        "pair": pair, "label": label, "run": run,
        "estimatedUsd": str(estimate) if estimate is not None else None,
    })
    if estimate is None or reason == "invalid-attempt-costs-not-complete":
        state["costComplete"] = False
    total = sum((Decimal(row["estimatedUsd"]) for row in state["records"]
                 if row["estimatedUsd"] is not None), Decimal(0))
    state["estimatedTotalUsd"] = str(total) if state["costComplete"] else None
    count = len(state["records"])
    if count == 2 * len(cells) and state["costComplete"] and reason is None and not runner_exit:
        state["projectionUsd"] = str(total * state["runsPerCell"] / 2)
    if runner_exit:
        reason = reason or "pair-runner-failed"
    if estimate is not None and estimate > SINGLE_RUN_LIMIT:
        reason = reason or "single-run-estimate-exceeds-20"
    if total >= CEILING * STOP_FRACTION and count < len(cells) * state["runsPerCell"]:
        reason = reason or "estimated-total-reached-90-percent"
    if state["projectionUsd"] is not None and Decimal(state["projectionUsd"]) > CEILING:
        reason = reason or "two-run-projection-exceeds-800"
    state["reason"] = reason
    state["stopped"] = reason is not None
    write_state(path, state)
    if reason:
        raise ValueError(reason)
    return state


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    init = commands.add_parser("init")
    init.add_argument("state", type=Path)
    init.add_argument("pins", type=Path)
    init.add_argument("runs", type=int)
    init.add_argument("pairs", nargs="+")
    record = commands.add_parser("record")
    record.add_argument("state", type=Path)
    record.add_argument("output", type=Path)
    record.add_argument("pair")
    record.add_argument("label")
    record.add_argument("run", type=int)
    record.add_argument("runner_exit", type=int)
    args = parser.parse_args()
    try:
        if args.command == "init":
            initialize(args.state, args.pins, args.runs, args.pairs)
        else:
            observe(args.state, args.output, args.pair, args.label, args.run, args.runner_exit)
    except (OSError, ValueError, KeyError, TypeError, DecimalException) as error:
        print("Stage-1 cost guard STOP (API-price-equivalent, not charges): " + str(error),
              file=sys.stderr)
        return 4
    return 0


if __name__ == "__main__":
    sys.exit(main())
