#!/usr/bin/env python3
"""Offline E7 grader (Annex A-1.16, registration §§6–10). No collection.

    python3 optimization-pilot-grade.py observations.json > grades.json

Input is one stage of one epoch, not a directory of agent workspaces:
  {"stage": 1, "abort": null, "tasks": {"id": {"stratum": "A",
   "buildRejects": true, "starter": TIMES, "reference": TIMES}, ...},
   "attempts": [{"task": "id", "arm": "csharp-equipped-checked", "round": 1,
   "costMicroUsd": 100000, "valid": true, "iterations": 3, "finished": true,
   "changed": false, "hidden": "pass", "times": TIMES, "channel": "none"}, ...]}

TIMES = {"arm64": [...], "x64": [...]}, ten positive integer process medians
in ns each. Both baselines are C#. Hidden outcomes: pass/fail/throw/timeout.
Only unchanged passes need times. Unfinished means censored. Channel is optional.
Use rounds 1..4 (Stage 2: 1..5); Stage 1 pilots use "pilot-1"/"pilot-2".
List attempts in collection order, including invalid attempts before retries.
Pilots and invalid attempts need only identity, cost and validity. Missing slots
are not valid. Costs are API-equivalent; only valid nonpilot runs enter measures.
The collector must supply abort (null or reason), including billing, model,
isolation and exposure failures. This script cannot certify those checks.
Stage 2 arithmetic is for synthetic preparation only, not authorization.
Runtime ratios compare median correct outputs per task and machine, including
slow outputs. Cost intervals use the 5th and 95th percentiles of defined draws
(seed 1770); no defined ratio means no cost-based directional reading.
"""
import argparse
from collections import Counter
import json
from pathlib import Path
import random
from statistics import median, quantiles

CHECKED = "csharp-equipped-checked"
MACHINES = ("arm64", "x64")
STRATA = "ABCD"
RESAMPLES = 10_000


def require(condition, message):
    if not condition:
        raise ValueError(message)


def doubled_median(times, machine):
    samples = times[machine]
    require(isinstance(samples, list) and len(samples) == 10
            and all(type(t) is int and t > 0 for t in samples),
            f"{machine}: expected ten positive integer process medians")
    ordered = sorted(samples)
    return ordered[4] + ordered[5]


def classify(run, task):
    require(type(run["finished"]) is bool, "expected finished flag")
    if not run["finished"]:
        return {"label": "Censored"}
    hidden = run["hidden"]
    require(hidden in ("pass", "fail", "throw", "timeout"), "unknown hidden outcome")
    require(type(run["changed"]) is bool, "expected obligation change flag")
    if run["changed"]:
        return {"label": "Obligation changed", "hidden": hidden}
    if hidden != "pass":
        return {"label": "Wrong", "hidden": hidden}

    fast = True
    speedup = {}
    medians = {}
    for machine in MACHINES:
        starter = doubled_median(task["starter"], machine)
        reference = doubled_median(task["reference"], machine)
        output = doubled_median(run["times"], machine)
        # Squaring doubled medians preserves equality even at half-ns boundaries.
        if output * output > starter * reference:
            fast = False
        speedup[machine] = starter / output
        medians[machine] = output / 2
    return {"label": "Accepted" if fast else "Slow", "speedup": speedup,
            "medianNs": medians}


def summarize(runs):
    counts = Counter(r["label"] for r in runs)
    cost = sum(r["costMicroUsd"] for r in runs)
    return {"valid": len(runs), "labels": dict(counts), "wrong": counts["Wrong"],
            "costPerAcceptedMicroUsd": cost / counts["Accepted"] if counts["Accepted"] else "undefined"}


def cost_ratio(calor, equipped):
    """Calor / equipped cost per acceptance, without rounding either mean."""
    ca = sum(r["label"] == "Accepted" for r in calor)
    ea = sum(r["label"] == "Accepted" for r in equipped)
    denominator = ca * sum(r["costMicroUsd"] for r in equipped)
    if not ea or not denominator:
        return "undefined"
    return sum(r["costMicroUsd"] for r in calor) * ea / denominator


def bootstrap(groups):
    """Paired task draws, then independent valid-run draws within each arm."""
    rng = random.Random(1770)
    ratios = []
    for _ in range(RESAMPLES):
        draws = rng.choices(groups, k=len(groups))
        samples = [[r for g in draws for r in rng.choices(g[arm], k=len(g[arm]))]
                   for arm in ("calor", CHECKED)]
        ratio = cost_ratio(*samples)
        if ratio != "undefined":
            ratios.append(ratio)
    interval = "undefined"
    if ratios:
        if len(ratios) == 1:
            interval = ratios * 2
        else:
            cuts = quantiles(ratios, n=20, method="inclusive")
            interval = [cuts[0], cuts[-1]]
    return {"interval90": interval, "undefinedReplicas": RESAMPLES - len(ratios)}


def runtime_ratios(group):
    ratios = {}
    for machine in MACHINES:
        calor, equipped = [[r["medianNs"][machine] for r in group[arm] if "medianNs" in r]
                           for arm in ("calor", CHECKED)]
        ratios[machine] = median(calor) / median(equipped) if calor and equipped else "undefined"
    return ratios


def stage_two(grouped, totals, abort):
    groups = list(grouped.values())
    deltas = [summarize(g[CHECKED])["wrong"] - summarize(g["calor"])["wrong"] for g in groups]
    d = sum(deltas)
    ratio = cost_ratio(totals["calor"], totals[CHECKED])
    if abort or any(len(rows) < 32 for rows in totals.values()):
        reading = "Not adjudicated"
    elif d >= 5 and sum(x > 0 for x in deltas) >= 3 and ratio != "undefined":
        reading = "Promising" if ratio <= 1 else "Safer at a cost"
    elif d <= -5 and sum(x < 0 for x in deltas) >= 3:
        reading = "Calor worse"
    else:
        reading = "No difference resolved"
    return {"reading": reading, "d": d, "costRatio": ratio, **bootstrap(groups),
            "runtimeRatios": {key: runtime_ratios(g) for key, g in grouped.items()}}


def grade(doc):
    stage, tasks, abort = doc["stage"], doc["tasks"], doc["abort"]
    require(isinstance(doc["attempts"], list), "expected ordered attempts")
    require(type(stage) is int and stage in (1, 2), "expected stage 1 or 2")
    require(abort is None or isinstance(abort, str) and abort.strip(), "expected abort reason or null")
    require(Counter(t["stratum"] for t in tasks.values()) == Counter(STRATA * 2),
            "expected two tasks per stratum")
    require(all(type(t["buildRejects"]) is bool for t in tasks.values()), "expected build tags")
    arms = (CHECKED,) if stage == 1 else ("csharp", CHECKED, "calor")
    rounds, limit, ceiling = (4, 2_200_000, 75_000_000) if stage == 1 else (5, 3_100_000, 300_000_000)
    grouped = {key: {arm: [] for arm in arms} for key in sorted(tasks)}
    attempts = Counter()
    valid = set()
    spend = 0
    pilots = {}
    for run in doc["attempts"]:
        key, arm, number = run["task"], run["arm"], run["round"]
        require(key in tasks and arm in arms, "unexpected task or arm")
        pilot = stage == 1 and number in ("pilot-1", "pilot-2")
        require(pilot or type(number) is int and 1 <= number <= rounds, "invalid round")
        slot = key, arm, number
        require(slot not in valid and attempts[slot] < 3, "duplicate slot or excess retry")
        attempts[slot] += 1
        cost = run["costMicroUsd"]
        require(type(cost) is int and cost >= 0 and type(run["valid"]) is bool, "invalid cost or validity")
        spend += cost
        if cost >= limit or spend >= ceiling:
            abort = abort or "cost limit reached"
        if pilot:
            require(pilots.setdefault(number, key) == key, "duplicate pilot")
        if not run["valid"]:
            continue
        valid.add(slot)
        if pilot:
            continue
        require(type(run["iterations"]) is int and 0 <= run["iterations"] <= 10, "invalid iterations")
        grouped[key][arm].append({"round": number, "iterations": run["iterations"],
                                  "costMicroUsd": cost, "channel": run.get("channel"),
                                  **classify(run, tasks[key])})

    # A recovered attempt is not an invalid slot. Use first-seen slot order.
    for arm in arms:
        previous_invalid = False
        for slot in attempts:
            if slot[1] != arm:
                continue
            if previous_invalid and slot not in valid:
                abort = abort or "consecutive invalid slots"
            previous_invalid = slot not in valid
    if stage == 1:
        require(abort or len(pilots) == 2, "missing pilots")
        if len(doc["attempts"]) > 34:
            abort = abort or "attempt cap exceeded"

    def pool(keys):
        return {arm: [r for key in keys for r in grouped[key][arm]] for arm in arms}

    strata = {}
    for s in STRATA:
        rows = pool([k for k in grouped if tasks[k]["stratum"] == s])
        strata[s] = {arm: summarize(rows[arm]) for arm in arms}
    totals = pool(grouped)
    report = {"strata": strata, "totals": {a: summarize(totals[a]) for a in arms},
              "spendMicroUsd": spend, "abort": abort, "runs": grouped}
    if stage == 2:
        return {**report, **stage_two(grouped, totals, abort)}

    wrong = [k for k in grouped for r in grouped[k][CHECKED] if r["label"] == "Wrong"]
    censored = sum(r["label"] == "Censored" for r in totals[CHECKED])
    if abort or len(totals[CHECKED]) < 28 or censored > 8:
        reading = "Not measured"
    elif len(wrong) >= 4 and len(set(wrong)) >= 2:
        reading = "Go"
    elif len(wrong) <= 1:
        reading = "Ceiling"
    else:
        reading = "Unresolved"
    return {**report, "reading": reading, "wrongTasks": len(set(wrong)),
            "wrongOnBuildRejectingTasks": sum(tasks[k]["buildRejects"] for k in wrong)}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("observations", type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(grade(json.loads(args.observations.read_text(encoding="utf-8"))), indent=2))
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        parser.error(f"invalid observations: {error}")
