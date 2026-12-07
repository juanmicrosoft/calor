"""Recompute registration items 5-7: python3 compare.py runs.csv > comparisons.json."""
import csv
import itertools
import json
import math
import random
import statistics
import sys


SEED = 1605  # The evaluation's issue number.
RESAMPLES = 10_000
PAIRS = ("N1-003-csv-row", "W3-003-kv-journal", "W1-002-usage-billing",
         "W2-003-window-stats", "W2-004-interval-clip")
ARMS = ("A", "B-prime", "B", "csharp")
METRICS = ("iterations", "iterationsToGreen", "costUsd", "inputTokens",
           "cacheCreationInputTokens", "cacheReadInputTokens", "outputTokens", "turns")
SCOPES = {**{p: (p,) for p in PAIRS}, "penalised": PAIRS[:2], "allFive": PAIRS}


def quantile(values, fraction):
    """Linearly interpolated empirical percentile (type 7); values are sorted."""
    i = fraction * (len(values) - 1)
    low, high = math.floor(i), math.ceil(i)
    return values[low] + (i - low) * (values[high] - values[low])


def calculate(filename):
    cells = {(p, a): {} for p in PAIRS for a in ARMS}
    with open(filename, newline="") as stream:
        for row in csv.DictReader(stream):
            cell = cells[row["pair"], row["arm"]]
            n = int(row["run"])
            if n in cell or not 1 <= n <= 10 or row["valid"] != "1":
                raise ValueError(f"Unexpected or duplicate slot: {row['pair']}/{row['arm']}/{n}")
            values = tuple(float(row[k]) for k in METRICS)
            if any(not math.isfinite(v) or v < 0 for v in values):
                raise ValueError("Invalid observation")
            cell[n] = values
    if any(len(c) != 10 for c in cells.values()):
        raise ValueError("Expected ten runs in each registered cell")
    rng = random.Random(SEED)
    means, samples = {}, {}
    for key, cell in cells.items():
        by_metric = list(zip(*(cell[n] for n in range(1, 11))))
        means[key] = tuple(statistics.fmean(v) for v in by_metric)
        # One draw per cell per replica; reuse it across metrics and comparisons.
        samples[key] = [tuple(sum(v[i] for i in indices) / 10 for v in by_metric)
                        for indices in ([rng.randrange(10) for _ in range(10)] for _ in range(RESAMPLES))]
    ratios = []
    for a, b in [*((a, "csharp") for a in ARMS), ("B", "A"), ("B-prime", "A"), ("B", "B-prime")]:
        selected = METRICS if b == "csharp" else ("iterationsToGreen", "costUsd")
        for metric in selected:
            k = METRICS.index(metric)
            pair_ratios = {p: means[p, a][k] / means[p, b][k] for p in PAIRS}
            replicas = {p: [x[k]/y[k] for x, y in zip(samples[p, a], samples[p, b])] for p in PAIRS}
            for scope, pairs in SCOPES.items():
                point = statistics.median(pair_ratios[p] for p in pairs)
                vals = (replicas[pairs[0]] if len(pairs) == 1 else
                        [statistics.median(v) for v in zip(*(replicas[p] for p in pairs))])
                ordered = sorted(vals)
                lo, hi = quantile(ordered, 0.05), quantile(ordered, 0.95)
                entry = dict(numerator=a, denominator=b, metric=metric, scope=scope,
                             ratio=point, lower90=lo, upper90=hi)
                if b != "csharp":
                    entry["reading"] = ("regression" if lo > 1 else "improvement" if hi < 1
                                        else "no difference resolved")
                ratios.append(entry)
    close = {r["metric"]: r for r in ratios if r["numerator"] == "B" and r["denominator"] == "csharp"
             and r["scope"] == "penalised" and r["metric"] in ("iterationsToGreen", "costUsd")}
    bounds = {"iterationsToGreen": 1.30, "costUsd": 1.50}
    verdict = ("closed" if all(close[k]["upper90"] < v for k, v in bounds.items())
               else "open" if any(close[k]["lower90"] > v for k, v in bounds.items()) else "not resolved")
    return {"method": {"seed": SEED, "resamples": RESAMPLES, "interval": 0.90,
                       "percentile": "type 7", "pool": "median of within-pair ratios of arm means"},
            "means": [dict(pair=p, arm=a, valid=10, **dict(zip(METRICS, means[p, a])))
                      for p, a in itertools.product(PAIRS, ARMS)],
            "comparisons": ratios, "closeRule": {"thresholds": bounds, "reading": verdict, "measures": close}}


if __name__ == "__main__":
    print(json.dumps(calculate(sys.argv[1]), indent=2, allow_nan=False))
