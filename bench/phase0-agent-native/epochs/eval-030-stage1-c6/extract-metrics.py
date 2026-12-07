"""Export numeric fields only from the frozen Stage 1 epoch."""
import csv
import json
import sys
from decimal import Decimal
from pathlib import Path


def read(path):
    return json.loads(path.read_bytes(), parse_float=Decimal)


epoch, registration, destination = map(Path, sys.argv[1:])
design = read(registration)["design"]
model = design["modelId"]
guard = read(epoch / "cost-guard.json")
costs = {(r["label"], r["pair"], r["run"]): Decimal(r["estimatedUsd"]) for r in guard["records"]}
expected = {(a["label"], p, n) for a in design["arms"] for p in design["pairs"]
            for n in range(1, design["validRunsPerCell"] + 1)}
assert set(costs) == expected and len(costs) == len(guard["records"]) == 200
assert guard["costComplete"] and not guard["stopped"] and not guard["reason"]
rows, sessions = {}, set()
for file in sorted(epoch.glob("arms/*/*/run-*/*/*/run-*/result.json")):
    result = read(file)
    arm, pair, outer_run, inner_pair, _, inner_run, _ = file.relative_to(epoch / "arms").parts
    key = arm, pair, result["run"]
    assert key in expected and key not in rows
    assert pair == result["pair"] == inner_pair and outer_run == inner_run == f"run-{key[-1]}"
    terminal = read(file.with_name("agent.json"))
    billing = read(file.with_name("billing-check.json"))
    isolation = read(file.with_name("isolation.json"))
    assert not result["invalid"] and result["nullAgent"] is False
    assert terminal["session_id"] and terminal["session_id"] not in sessions
    sessions.add(terminal["session_id"])
    assert billing["ok"] and billing["model"] == model and set(terminal["modelUsage"]) == {model}
    assert terminal["is_error"] is False and isolation["mode"] == "seatbelt"
    assert isolation["canary"]["ok"] and isolation["invalidReason"] is None
    assert not isolation["pathScrub"]["hits"]
    assert all(e["failed"] or e["exists"] is False for e in isolation["outsideAttempts"])
    assert result["taskSuccess"] and not result["censored"] and result["escapedBugs"] == 0
    assert result["tokenUsage"]["source"] == "modelUsage"
    usage = terminal["modelUsage"][model]
    counts = {}
    for name, archived in (("inputTokens", "input"), ("cacheCreationInputTokens", "cache_creation_input"),
                           ("cacheReadInputTokens", "cache_read_input"), ("outputTokens", "output")):
        value = usage[name]
        assert type(value) is int and value == result["tokenUsage"][archived + "_tokens_corrected"]
        counts[name] = value
    assert terminal["num_turns"] == result["turns"]["numTurns"] == result["tokenUsage"]["num_turns"]
    assert costs[key] == terminal["total_cost_usd"] and costs[key] > 0
    rows[key] = dict(arm=arm, pair=pair, run=key[-1], valid=1, censored=0,
                     taskSuccess=1, escapedBugs=result["escapedBugs"], iterations=result["iterations"],
                     iterationsToGreen=result["iterationsToGreen"], costUsd=str(costs[key]),
                     **counts, turns=terminal["num_turns"])
assert set(rows) == expected and len(sessions) == len(rows) == 200
assert sum(costs.values()) == Decimal(guard["estimatedTotalUsd"])
with destination.open("x", newline="") as out:
    writer = csv.DictWriter(out, fieldnames=next(iter(rows.values())), lineterminator="\n")
    writer.writeheader()
    writer.writerows(rows[key] for key in sorted(rows))
