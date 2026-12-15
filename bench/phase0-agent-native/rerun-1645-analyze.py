#!/usr/bin/env python3
"""Readings of the #1645 re-run (A-1.14 Part B) from a run-arms-epoch.py epoch.

    rerun-1645-analyze.py extract EPOCH_DIR RUNS_CSV --converted-pairs "ID ID"
    rerun-1645-analyze.py compare RUNS_CSV --converted-pairs "ID ID" > readings.json

This is the #1605 procedure (`epochs/eval-030-stage1-c6/extract-metrics.py` and
`compare.py`) adapted to the driver's layout, `EPOCH/<pair>/<label>/run-<k>/`, and
to the Part B design. Nothing else changes:

- Item 5: per pair and arm, the mean over valid runs of iterations-to-green
  (a censored run counts as the budget plus one, as `run-pair.sh` writes it),
  `total_cost_usd`, the four token counts and turns; ratios to this epoch's
  `csharp` arm. Pools are the median of per-pair ratios.
- Item 6 close rule on the penalised pool (`calor` / `csharp`; 1.3 iterations,
  1.5 cost): both upper bounds below their margins is closed, either lower
  bound above its margin is open, otherwise not resolved.
- Item 7 regression rule (`calor` / `A`, per regressed pair and pooled) for
  iterations-to-green and cost: lower bound above 1.0 is a regression, upper
  bound below 1.0 an improvement, otherwise no difference resolved.
- Per regressed pair: "too few valid runs to decide" when any of its arms has
  fewer than 8 valid runs; otherwise "not recovered" when item 7 reads a
  regression on either measure, else "recovered". Registered text: A-1.13
  "Item 7 compares `B / A`, ... per pair and pooled, for iterations and cost:
  lower bound above 1.0 is regression"; A-1.14 "Not recovered: the item-7
  regression rule fires" and "Recovered: the item-7 regression rule no longer
  fires against this epoch's arm `A`". The rule covers both measures, so a
  regression on either one fires it.
- #1789 pairs: ratios to `csharp` with no threshold. The item 8 base-rate
  reading needs the failure classes of `eval-report.py` and the #1789
  opportunity counts and is not computed here.

Intervals: 90% percentile bootstrap (type 7), 10,000 resamples of the valid
runs within each pair and arm, seed 1645. Costs are the client's
API-price-equivalent `total_cost_usd`, not charges. Standard library only.
"""
import argparse
import csv
import json
import math
import random
import statistics
import sys
from pathlib import Path

MODEL = "claude-opus-5-5"
SEED = 1645
RESAMPLES = 10_000
REGRESSED = ("N1-003-csv-row", "W3-003-kv-journal", "W2-003-window-stats")
PENALISED = REGRESSED[:2]
REGRESSED_ARMS = ("calor", "csharp", "A")
CONVERTED_ARMS = ("calor", "csharp")
REGRESSED_RUNS = 10
CONVERTED_RUNS = 15
VALID_FLOOR = 8
METRICS = ("iterationsToGreen", "costUsd", "inputTokens", "cacheCreationInputTokens",
           "cacheReadInputTokens", "outputTokens", "turns")
RULE_METRICS = ("iterationsToGreen", "costUsd")
CLOSE_MARGINS = {"iterationsToGreen": 1.30, "costUsd": 1.50}
TOKEN_FIELDS = (("inputTokens", "input"), ("cacheCreationInputTokens", "cache_creation_input"),
                ("cacheReadInputTokens", "cache_read_input"), ("outputTokens", "output"))
FIELDS = ("pair", "arm", "run", "valid", "censored", "taskSuccess", *METRICS)


class AnalysisError(Exception):
    pass


def design(converted):
    converted = tuple(converted)
    if len(converted) != 2 or len(set(converted)) != 2 or set(converted) & set(REGRESSED):
        raise AnalysisError("--converted-pairs must name the two #1789 pair ids")
    cells = {(p, a): REGRESSED_RUNS for p in REGRESSED for a in REGRESSED_ARMS}
    cells.update({(p, a): CONVERTED_RUNS for p in converted for a in CONVERTED_ARMS})
    return converted, cells


def read_json(path):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise AnalysisError("unreadable %s: %s" % (path, error)) from None


def number(value, what):
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value) or value < 0:
        raise AnalysisError("%s is not a non-negative number" % what)
    return value


def extract(epoch, destination, converted):
    epoch = Path(epoch)
    converted, cells = design(converted)
    pins = read_json(epoch / "pins.json")
    if pins.get("mode") != "live" or pins.get("modelPin") != MODEL:
        raise AnalysisError("pins.json is not a live epoch pinned to %s" % MODEL)
    rows = []
    for (pair, arm), runs in sorted(cells.items()):
        for k in range(1, runs + 1):
            slot = epoch / pair / arm / ("run-%d" % k)
            row = {"pair": pair, "arm": arm, "run": k, "valid": 0, "censored": "",
                   "taskSuccess": "", **{m: "" for m in METRICS}}
            if not (slot / "result.json").is_file():
                rows.append(row)  # absent slot: recorded, never valid
                continue
            result = read_json(slot / "result.json")
            if result.get("nullAgent") is not False:
                raise AnalysisError("%s is not a live run" % slot)
            if result.get("invalid"):
                rows.append(row)
                continue
            agent = read_json(slot / "agent.json")
            usage = agent.get("modelUsage")
            if not isinstance(usage, dict) or set(usage) != {MODEL}:
                raise AnalysisError("%s reports a model other than %s: abort trigger" % (slot, MODEL))
            tokens = result.get("tokenUsage") or {}
            row.update(valid=1, censored=int(bool(result.get("censored"))),
                       taskSuccess=int(bool(result.get("taskSuccess"))),
                       iterationsToGreen=number(result.get("iterationsToGreen"), "%s iterationsToGreen" % slot),
                       costUsd=number(agent.get("total_cost_usd"), "%s total_cost_usd" % slot),
                       turns=number(agent.get("num_turns"), "%s num_turns" % slot))
            for name, archived in TOKEN_FIELDS:
                row[name] = number(usage[MODEL].get(name, tokens.get(archived + "_tokens_corrected")),
                                   "%s %s" % (slot, name))
            rows.append(row)
    with open(destination, "x", newline="") as out:
        writer = csv.DictWriter(out, fieldnames=FIELDS, lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
    return rows


def quantile(values, fraction):
    """Linearly interpolated empirical percentile (type 7); values are sorted."""
    i = fraction * (len(values) - 1)
    low, high = math.floor(i), math.ceil(i)
    return values[low] + (i - low) * (values[high] - values[low])


def load(filename, cells):
    observed = {key: {} for key in cells}
    with open(filename, newline="") as stream:
        for row in csv.DictReader(stream):
            key = row["pair"], row["arm"]
            n = int(row["run"])
            if key not in cells or not 1 <= n <= cells[key] or n in observed[key]:
                raise AnalysisError("unexpected or duplicate slot %s/%s/%d" % (key + (n,)))
            observed[key][n] = (tuple(float(row[m]) for m in METRICS) if row["valid"] == "1" else None,
                                row["censored"] == "1")
    for key, runs in cells.items():
        if len(observed[key]) != runs:
            raise AnalysisError("cell %s/%s has %d of %d slots" % (key + (len(observed[key]), runs)))
    return observed


def compare(filename, converted):
    converted, cells = design(converted)
    observed = load(filename, cells)
    rng = random.Random(SEED)
    valid, means, samples, censored = {}, {}, {}, {}
    for key in sorted(cells):
        values = [v for v, _ in observed[key].values() if v is not None]
        valid[key] = len(values)
        censored[key] = sum(c for v, c in observed[key].values() if v is not None)
        if not values:
            means[key] = samples[key] = None
            continue
        columns = list(zip(*values))
        n = len(values)
        means[key] = tuple(statistics.fmean(c) for c in columns)
        # One draw per cell per replica, reused across metrics and comparisons.
        samples[key] = [tuple(sum(c[i] for i in idx) / n for c in columns)
                        for idx in ([rng.randrange(n) for _ in range(n)] for _ in range(RESAMPLES))]

    def ratio(pairs, num, den, metric):
        k = METRICS.index(metric)
        if any(means[p, a] is None for p in pairs for a in (num, den)) \
                or any(means[p, den][k] == 0 for p in pairs):
            return None
        point = statistics.median(means[p, num][k] / means[p, den][k] for p in pairs)
        replicas = []
        for draw in zip(*(zip(samples[p, num], samples[p, den]) for p in pairs)):
            if any(y[k] == 0 for _, y in draw):
                return None  # a resample with a zero denominator: no interval
            replicas.append(statistics.median(x[k] / y[k] for x, y in draw))
        ordered = sorted(replicas)
        return {"numerator": num, "denominator": den, "metric": metric, "pairs": list(pairs),
                "ratio": point, "lower90": quantile(ordered, 0.05), "upper90": quantile(ordered, 0.95)}

    def rule(entry):
        if entry is None:
            return "not measurable"
        return ("regression" if entry["lower90"] > 1 else "improvement" if entry["upper90"] < 1
                else "no difference resolved")

    to_csharp = []
    scopes = [*((p,) for p in REGRESSED), PENALISED, REGRESSED, *((p,) for p in converted)]
    for scope in scopes:
        arms = REGRESSED_ARMS if scope[0] in REGRESSED else CONVERTED_ARMS
        for arm in arms:
            if arm != "csharp":
                to_csharp.extend(r for r in (ratio(scope, arm, "csharp", m) for m in METRICS) if r)

    item7 = []
    for scope in [*((p,) for p in REGRESSED), PENALISED, REGRESSED]:
        for metric in RULE_METRICS:
            entry = ratio(scope, "calor", "A", metric) or {
                "numerator": "calor", "denominator": "A", "metric": metric, "pairs": list(scope)}
            entry["reading"] = rule(entry if "ratio" in entry else None)
            item7.append(entry)

    close = {m: ratio(PENALISED, "calor", "csharp", m) for m in RULE_METRICS}
    if any(v is None for v in close.values()):
        close_reading = "not measurable"
    elif all(close[m]["upper90"] < b for m, b in CLOSE_MARGINS.items()):
        close_reading = "closed"
    elif any(close[m]["lower90"] > b for m, b in CLOSE_MARGINS.items()):
        close_reading = "open"
    else:
        close_reading = "not resolved"

    readings = {}
    for pair in REGRESSED:
        if any(valid[pair, a] < VALID_FLOOR for a in REGRESSED_ARMS):
            readings[pair] = "too few valid runs to decide (fixed, not confirmed)"
        elif any(e["reading"] == "regression" for e in item7 if e["pairs"] == [pair]):
            readings[pair] = "not recovered"
        else:
            readings[pair] = "recovered"

    over = [key for key in cells if valid[key] and censored[key] / valid[key] > 0.40]
    return {
        "method": {"seed": SEED, "resamples": RESAMPLES, "interval": 0.90, "percentile": "type 7",
                   "pool": "median of within-pair ratios of arm means", "model": MODEL,
                   "regressedPairs": list(REGRESSED), "penalisedPool": list(PENALISED),
                   "convertedPairs": list(converted)},
        "cells": [dict(pair=p, arm=a, slots=cells[p, a], valid=valid[p, a], censored=censored[p, a],
                       **(dict(zip(METRICS, means[p, a])) if means[p, a] else {}))
                  for p, a in sorted(cells)],
        "cellsOver40PercentCensored": ["%s/%s" % key for key in sorted(over)],
        "ratiosToCsharp": to_csharp,
        "item7RegressionRule": item7,
        "item6CloseRule": {"margins": CLOSE_MARGINS, "measures": close, "reading": close_reading},
        "regressedPairReadings": readings,
        "item8BaseRate": "not computed here: eval-report.py failure classes and #1789 opportunity counts",
    }


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = parser.add_subparsers(dest="command", required=True)
    ex = sub.add_parser("extract")
    ex.add_argument("epoch")
    ex.add_argument("runs_csv")
    co = sub.add_parser("compare")
    co.add_argument("runs_csv")
    for p in (ex, co):
        p.add_argument("--converted-pairs", required=True)
    args = parser.parse_args(argv)
    try:
        if args.command == "extract":
            extract(args.epoch, args.runs_csv, args.converted_pairs.split())
        else:
            print(json.dumps(compare(args.runs_csv, args.converted_pairs.split()), indent=2, allow_nan=False))
    except AnalysisError as error:
        sys.stderr.write("rerun-1645-analyze: %s\n" % error)
        return 3
    return 0


if __name__ == "__main__":
    sys.exit(main())
