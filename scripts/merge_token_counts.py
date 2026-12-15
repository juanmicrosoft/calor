#!/usr/bin/env python3
"""Merge tokenizer results files into one payload-by-tokenizer table (#1799).

Each input is a results file written by scripts/count_tokens.py (Anthropic),
scripts/count_tokens_o200k.py (offline) or scripts/count_tokens_gemini.py, all
for the same manifest. The merge refuses inputs whose manifest_sha256 or
inputs_sha256 differ, two results for the same tokenizer, and any payload that
one file counted and another did not. It counts nothing and opens no network
connection; it applies no spelling rule.

  python3 scripts/merge_token_counts.py anthropic.json o200k.json gemini.json \
      --output merged.json --table merged.md

Per-payload deltas are against the manifest baseline, per tokenizer. Absolute
counts of different tokenizers are not comparable: the API counters include
their own message framing and the offline counter has none.
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys

import count_tokens as base


def tokenizer_label(report: dict) -> str:
    tokenizer = report.get("tokenizer")
    if isinstance(tokenizer, dict):
        name = tokenizer.get("encoding") or tokenizer.get("model")
        return f"{tokenizer.get('member')} ({name})"
    return f"Anthropic count_tokens ({report['resolved_model']['id']})"


def load(path: Path) -> dict:
    report = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(report, dict) or report.get("status") != "measured":
        raise base.MeasurementError(f"{path.name}: not a complete measured results file")
    for key in ("manifest_sha256", "inputs_sha256", "baseline", "samples", "resolved_model"):
        if key not in report:
            raise base.MeasurementError(f"{path.name}: missing {key}")
    return report


def payload_counts(report: dict) -> dict[tuple[str, str], dict]:
    counts = {}
    for sample in report["samples"]:
        for variant, value in sample["variants"].items():
            counts[sample["id"], variant] = {
                "kind": sample["kind"], "population": sample["population"],
                "sha256": value["sha256"], "input_tokens": value["input_tokens"],
                "delta_tokens": value["delta_tokens"],
            }
    return counts


def merge(reports: list[dict]) -> dict:
    if len(reports) < 2:
        raise base.MeasurementError("Merging needs at least two results files")
    first = reports[0]
    for report in reports[1:]:
        for key in ("manifest_sha256", "inputs_sha256", "baseline"):
            if report[key] != first[key]:
                raise base.MeasurementError(f"Results differ in {key}; not the same manifest")
    labels = [tokenizer_label(report) for report in reports]
    if len(set(labels)) != len(labels):
        raise base.MeasurementError("Two results files are for the same tokenizer")
    counts = [payload_counts(report) for report in reports]
    keys = set(counts[0])
    if any(set(other) != keys for other in counts[1:]):
        raise base.MeasurementError("Results files do not cover the same payloads")
    rows = []
    for sample_id, variant in sorted(keys):
        reference = counts[0][sample_id, variant]
        if any(other[sample_id, variant]["sha256"] != reference["sha256"] for other in counts[1:]):
            raise base.MeasurementError(f"{sample_id}/{variant}: payload bytes differ between results")
        rows.append({
            "id": sample_id, "variant": variant, "kind": reference["kind"],
            "population": reference["population"],
            "tokenizers": {label: {"input_tokens": count[sample_id, variant]["input_tokens"],
                                   "delta_tokens": count[sample_id, variant]["delta_tokens"]}
                           for label, count in zip(labels, counts)},
        })
    return {
        "status": "merged", "manifest_sha256": first["manifest_sha256"],
        "inputs_sha256": first["inputs_sha256"], "baseline": first["baseline"],
        "tokenizers": [{"label": label, "count_scope": report.get("count_scope"),
                        "tool_sha256": report.get("tool_sha256"),
                        "attestation": report.get("attestation", {}),
                        "measured_at": report.get("measured_at")}
                       for label, report in zip(labels, reports)],
        "rows": rows,
    }


def markdown(merged: dict) -> str:
    labels = [tokenizer["label"] for tokenizer in merged["tokenizers"]]
    escape = lambda value: str(value).replace("|", "\\|").replace("\n", " ")
    lines = [f"Inputs SHA-256: `{merged['inputs_sha256']}`; baseline `{escape(merged['baseline'])}`. "
             "Each cell is tokens (delta against the baseline variant of the same payload). "
             "Absolute counts are not comparable across tokenizers.", "",
             "| Kind | Population | Payload | Variant | "
             + " | ".join(escape(label) for label in labels) + " |",
             "|---|---|---|---|" + "---:|" * len(labels)]
    for row in merged["rows"]:
        cells = [f"{row['tokenizers'][label]['input_tokens']} "
                 f"({row['tokenizers'][label]['delta_tokens']:+})" for label in labels]
        lines.append(f"| {escape(row['kind'])} | {escape(row['population'])} | {escape(row['id'])} | "
                     f"{escape(row['variant'])} | "
                     + " | ".join(cells) + " |")
    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("results", type=Path, nargs="+")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--table", type=Path)
    args = parser.parse_args(argv)
    try:
        inputs = {path.resolve() for path in args.results}
        outputs = [path.resolve() for path in (args.output, args.table) if path is not None]
        if len(set(outputs)) != len(outputs) or any(path in inputs for path in outputs):
            raise base.MeasurementError("Output paths must be distinct and cannot overwrite inputs")
        merged = merge([load(path) for path in args.results])
        base.write_atomic(args.output, json.dumps(merged, ensure_ascii=False, indent=2) + "\n")
        if args.table:
            base.write_atomic(args.table, markdown(merged))
        print(f"Merged {len(args.results)} tokenizers over {len(merged['rows'])} payloads; "
              f"wrote {args.output}")
        return 0
    except (base.MeasurementError, OSError, ValueError, KeyError, TypeError) as exc:
        print(f"merge_token_counts: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
