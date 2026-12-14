#!/usr/bin/env python3
"""Readings of the Rust cost reading (#1831, 0.33 record Part B, Annex A-1.15).

    rust-cost-analyze.py EPOCH_DIR > readings.json

Written before any paid run and tested on a synthetic epoch. It reads a
run-arms-epoch.py epoch, EPOCH/<task>/<label>/run-<k>/, with the registered tasks
OR-001-csv-row and OR-002-kv-journal and the arms csharp, calor (the
initialized-workspace label calor+initialized) and rust, 10 runs each. Nothing else
is read, and no figure from another epoch is used.

Definitions, fixed in the record before any run:
- A run is valid unless the harness marked it invalid. An absent slot is not valid.
- Accepted: a valid run with taskSuccess (every held-out case passes).
- Cost per accepted task: the arm's total total_cost_usd over its valid runs, divided
  by its accepted runs.
- Tokens per accepted task: the same quotient on tokens, where tokens are the pinned
  model's uncached input + cache-creation input + cache-read input + output tokens.
- Interval: per task and primary measure, the ratio of two arms' values with a 90%
  percentile bootstrap interval (type 7). Each of 10,000 replicas resamples the valid
  runs within each arm with replacement (seed 1831). A replica in which an arm has no
  accepted run has no ratio; the number of such replicas is reported.

Readings per task, on the Rust-to-C# ratio of cost per accepted task:
- interval includes 1: "Rust equals C# at the floor on this task."
- wholly above 1:      "Rust costs more than C# here."
- wholly below 1:      "Rust costs less than C# here."
- a cell (task, arm) with fewer than 80% valid runs, or an arm with no accepted run:
  "not measurable", no ratio.
Calor against Rust is reported the same way, as a distance. When both tasks are
measurable and their readings differ: "mixed", with no pooled figure.

Descriptive only: mean iterations to green over valid runs, and the first-build pass
rate (the share of valid runs whose first edited build-or-test invocation exits 0, as
#1760 defines it). Costs are API-price-equivalent telemetry, not charges.
Standard library only.
"""
import argparse
import json
import math
import random
import statistics
import sys
from pathlib import Path

MODEL = "claude-opus-5-5"
SEED = 1831
RESAMPLES = 10_000
TASKS = ("OR-001-csv-row", "OR-002-kv-journal")
ARMS = ("csharp", "calor+initialized", "rust")
RUNS = 10
VALID_SHARE = 0.80
TOKEN_FIELDS = ("inputTokens", "cacheCreationInputTokens", "cacheReadInputTokens", "outputTokens")
COMPARISONS = (("rust", "csharp"), ("calor+initialized", "rust"), ("calor+initialized", "csharp"))
READINGS = {"equal": "Rust equals C# at the floor on this task.",
            "more": "Rust costs more than C# here.",
            "less": "Rust costs less than C# here."}


class AnalysisError(Exception):
    pass


def read_json(path):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise AnalysisError("unreadable %s: %s" % (path, error)) from None


def number(value, what):
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value) or value < 0:
        raise AnalysisError("%s is not a non-negative number" % what)
    return float(value)


def first_build_pass(journal):
    """exit == 0 on the first edited build-or-test record; False when there is none."""
    if not journal.is_file():
        return False
    for line in journal.read_text(encoding="utf-8").splitlines():
        if not line.strip():
            continue
        record = json.loads(line)
        if record.get("edited"):
            return record.get("exit") == 0
    return False


def collect(epoch):
    epoch = Path(epoch)
    pins = read_json(epoch / "pins.json")
    if pins.get("mode") != "live" or pins.get("modelPin") != MODEL:
        raise AnalysisError("pins.json is not a live epoch pinned to %s" % MODEL)
    cells = {}
    for task in TASKS:
        for arm in ARMS:
            runs = []
            for k in range(1, RUNS + 1):
                slot = epoch / task / arm / ("run-%d" % k)
                if not (slot / "result.json").is_file():
                    runs.append(None)
                    continue
                result = read_json(slot / "result.json")
                if result.get("invalid"):
                    runs.append(None)
                    continue
                agent = read_json(slot / "agent.json")
                usage = agent.get("modelUsage")
                if not isinstance(usage, dict) or set(usage) != {MODEL}:
                    raise AnalysisError("%s reports a model other than %s: abort trigger" % (slot, MODEL))
                tokens = sum(number(usage[MODEL].get(f, 0), "%s %s" % (slot, f)) for f in TOKEN_FIELDS)
                runs.append({"accepted": bool(result.get("taskSuccess")),
                             "cost": number(agent.get("total_cost_usd"), "%s total_cost_usd" % slot),
                             "tokens": tokens,
                             "iterationsToGreen": number(result.get("iterationsToGreen"), "%s iterationsToGreen" % slot),
                             "firstBuildPass": first_build_pass(slot / "journal.jsonl")})
            cells[task, arm] = runs
    return cells


def per_accepted(runs, measure):
    accepted = sum(r["accepted"] for r in runs)
    return sum(r[measure] for r in runs) / accepted if accepted else None


def quantile(values, fraction):
    i = fraction * (len(values) - 1)
    low, high = math.floor(i), math.ceil(i)
    return values[low] + (i - low) * (values[high] - values[low])


def analyse(cells):
    rng = random.Random(SEED)
    summary, measurable = {}, {}
    for (task, arm), runs in sorted(cells.items()):
        valid = [r for r in runs if r is not None]
        accepted = sum(r["accepted"] for r in valid)
        measurable[task, arm] = len(valid) >= VALID_SHARE * RUNS and accepted > 0
        summary[task, arm] = {
            "task": task, "arm": arm, "slots": len(runs), "valid": len(valid), "accepted": accepted,
            "costPerAccepted": per_accepted(valid, "cost") if valid else None,
            "tokensPerAccepted": per_accepted(valid, "tokens") if valid else None,
            "meanIterationsToGreen": statistics.fmean(r["iterationsToGreen"] for r in valid) if valid else None,
            "firstBuildPassRate": (sum(r["firstBuildPass"] for r in valid) / len(valid)) if valid else None,
            "totalCostUsd": sum(r["cost"] for r in valid), "measurable": measurable[task, arm]}
    # One resample per cell per replica, shared by every measure and comparison.
    replicas = {}
    for key, runs in sorted(cells.items()):
        valid = [r for r in runs if r is not None]
        replicas[key] = [[valid[rng.randrange(len(valid))] for _ in valid] for _ in range(RESAMPLES)] if valid else None
    ratios = []
    for task in TASKS:
        for num, den in COMPARISONS:
            for measure, field in (("costPerAccepted", "cost"), ("tokensPerAccepted", "tokens")):
                entry = {"task": task, "numerator": num, "denominator": den, "measure": measure}
                if not (measurable[task, num] and measurable[task, den]):
                    entry["reading"] = "not measurable"
                    ratios.append(entry)
                    continue
                point = summary[task, num][measure] / summary[task, den][measure]
                values, dropped = [], 0
                for a, b in zip(replicas[task, num], replicas[task, den]):
                    x, y = per_accepted(a, field), per_accepted(b, field)
                    if x is None or not y:
                        dropped += 1
                        continue
                    values.append(x / y)
                values.sort()
                entry.update(ratio=point, lower90=quantile(values, 0.05), upper90=quantile(values, 0.95),
                             replicasWithoutRatio=dropped)
                entry["reading"] = ("equal" if entry["lower90"] <= 1 <= entry["upper90"]
                                    else "more" if entry["lower90"] > 1 else "less")
                ratios.append(entry)
    readings = {}
    for num, den in (("rust", "csharp"), ("calor+initialized", "rust")):
        per_task = {e["task"]: e["reading"] for e in ratios
                    if (e["numerator"], e["denominator"], e["measure"]) == (num, den, "costPerAccepted")}
        if num == "rust":
            text = {t: (READINGS[r] if r in READINGS else r) for t, r in per_task.items()}
        else:
            text = {t: (r if r == "not measurable" else "Calor %s Rust here." % {
                "equal": "equals", "more": "costs more than", "less": "costs less than"}[r]) for t, r in per_task.items()}
        decided = [r for r in per_task.values() if r != "not measurable"]
        across = ("mixed" if len(decided) == len(TASKS) and len(set(decided)) > 1 else
                  decided[0] if len(decided) == len(TASKS) else "not pooled")
        readings["%s/%s" % (num, den)] = {"perTask": text, "acrossTasks": across}
    return {"method": {"model": MODEL, "seed": SEED, "resamples": RESAMPLES, "interval": 0.90,
                       "percentile": "type 7", "validShareFloor": VALID_SHARE, "tokens": list(TOKEN_FIELDS),
                       "statement": "This reading measures cost distance only: how far apart C#, Calor and Rust "
                                    "are in tokens and dollars per accepted task on two green-field tasks, with one "
                                    "agent and one model. It is not a benefit test. It is reported, not "
                                    "adjudicated, and no issue waits on its value."},
            "cells": list(summary.values()), "ratios": ratios, "readings": readings}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("epoch")
    args = parser.parse_args(argv)
    try:
        print(json.dumps(analyse(collect(args.epoch)), indent=2, allow_nan=False))
    except AnalysisError as error:
        sys.stderr.write("rust-cost-analyze: %s\n" % error)
        return 3
    return 0


if __name__ == "__main__":
    sys.exit(main())
