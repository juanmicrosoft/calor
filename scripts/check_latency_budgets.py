#!/usr/bin/env python3
"""#1818 item 5: compare latency measurements with eng/latency-budgets.json.

Each budgeted quantity has a budget, the status it had when it was registered
(`within` or `over`) and, when over, the issue that owns the overrun.

  registered within, measured within      pass
  registered within, measured over        FAIL
  registered within, not measurable       FAIL (fail closed: a lost figure is not a pass)
  registered over,   measured anything    reported; passes until the owner edits the entry

Usage:
  check_latency_budgets.py --results <dir with mcp.json, build.json, check.json> [--budgets FILE]
  check_latency_budgets.py --self-test
"""
import argparse
import json
import sys
import tempfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
DEFAULT_BUDGETS = REPO / "eng" / "latency-budgets.json"


def lookup(results_dir, source):
    """source = {"file", "row": [keys to a result row], "field": name}. A row
    whose `measurable` is false yields no value, with the row's cause."""
    path = Path(results_dir) / source["file"]
    if not path.exists():
        return None, f"{source['file']} missing"
    row = json.loads(path.read_text(encoding="utf-8"))
    for key in source["row"]:
        if not isinstance(row, dict) or key not in row:
            return None, f"{source['file']}: no row {'/'.join(source['row'])}"
        row = row[key]
    if not isinstance(row, dict):
        return None, f"{source['file']}: {'/'.join(source['row'])} is not a row"
    if row.get("measurable", True) is False:
        return None, f"not measurable: {row.get('cause', 'no cause recorded')}"
    value = row.get(source["field"])
    if not isinstance(value, (int, float)) or isinstance(value, bool):
        return None, f"{source['file']}: {'/'.join(source['row'])}.{source['field']} is {value!r}"
    return value, None


def evaluate(budgets, results_dir):
    rows, failures = [], []
    for q in budgets["quantities"]:
        value, problem = lookup(results_dir, q["source"])
        measured = "not measurable" if value is None else ("within" if value <= q["budgetMs"] else "over")
        row = {"id": q["id"], "budgetMs": q["budgetMs"], "registered": q["registered"],
               "measuredMs": value, "measured": measured, "owner": q.get("owner"), "problem": problem}
        if q["registered"] == "within" and measured != "within":
            failures.append(row)
            row["result"] = "FAIL"
        elif q["registered"] == "over":
            row["result"] = "reported"
        else:
            row["result"] = "pass"
        rows.append(row)
    return rows, failures


def render(rows):
    lines = ["| Quantity | Budget | Registered | Measured | Status | Owner |", "|---|---|---|---|---|---|"]
    for r in rows:
        value = "n/a" if r["measuredMs"] is None else f"{r['measuredMs']} ms"
        lines.append(f"| {r['id']} | {r['budgetMs']} ms | {r['registered']} | {value} ({r['measured']}) "
                     f"| {r['result']} | {r['owner'] or ''} |")
    return "\n".join(lines)


def self_test():
    budgets = {"quantities": [
        {"id": "w", "budgetMs": 100, "registered": "within",
         "source": {"file": "m.json", "row": ["w"], "field": "ms"}},
        {"id": "o", "budgetMs": 100, "registered": "over", "owner": "#1",
         "source": {"file": "m.json", "row": ["o"], "field": "ms"}},
    ]}
    cases = [
        ({"w": {"ms": 50}, "o": {"ms": 500}}, 0, "within stays within, over stays over"),
        ({"w": {"ms": 150}, "o": {"ms": 500}}, 1, "a quantity registered within that measures over fails"),
        ({"o": {"ms": 50}}, 1, "a quantity registered within whose figure is missing fails"),
        ({"w": {"ms": 50, "measurable": False, "cause": "x"}, "o": {"ms": 1}}, 1,
         "a quantity registered within whose row is not measurable fails"),
        ({"w": {"ms": 100}, "o": {"ms": 50}}, 0, "equal to the budget is within; an improved over entry passes"),
    ]
    with tempfile.TemporaryDirectory() as tmp:
        for measured, expected, label in cases:
            Path(tmp, "m.json").write_text(json.dumps(measured), encoding="utf-8")
            _, failures = evaluate(budgets, tmp)
            if len(failures) != expected:
                print(f"self-test FAILED: {label}: {len(failures)} failures, expected {expected}")
                return 1
            print(f"self-test ok: {label}")
        Path(tmp, "m.json").write_text(json.dumps({"w": {"ms": 150}, "o": {"ms": 1}}), encoding="utf-8")
        if main_with(["--results", tmp, "--budgets", str(Path(tmp, "b.json"))],
                     write_budgets=(Path(tmp, "b.json"), budgets)) == 0:
            print("self-test FAILED: the command exited 0 for a within quantity measured over")
            return 1
        print("self-test ok: the command exits non-zero for a within quantity measured over")
    return 0


def main_with(argv, write_budgets=None):
    if write_budgets:
        write_budgets[0].write_text(json.dumps(write_budgets[1]), encoding="utf-8")
    ap = argparse.ArgumentParser()
    ap.add_argument("--results", type=Path)
    ap.add_argument("--budgets", type=Path, default=DEFAULT_BUDGETS)
    ap.add_argument("--self-test", action="store_true")
    ap.add_argument("--summary", type=Path, help="append the markdown table to this file")
    args = ap.parse_args(argv)
    if args.self_test:
        return self_test()
    if args.results is None:
        ap.error("--results is required")
    budgets = json.loads(args.budgets.read_text(encoding="utf-8"))
    rows, failures = evaluate(budgets, args.results)
    table = render(rows)
    print(table)
    if args.summary:
        with args.summary.open("a", encoding="utf-8") as handle:
            handle.write("## Latency budgets (#1818)\n\n" + table + "\n")
    for f in failures:
        print(f"FAIL {f['id']}: registered within {f['budgetMs']} ms, measured "
              f"{f['measuredMs'] if f['measuredMs'] is not None else 'not measurable'}"
              + (f" ({f['problem']})" if f["problem"] else ""))
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main_with(sys.argv[1:]))
