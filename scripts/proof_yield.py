"""Run the existing proof inventory on each frozen stratum and print it beside E."""

import argparse
import html
import json
from pathlib import Path
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / "tools/Calor.ProofInventory/bin/Release/net10.0/Calor.ProofInventory.dll"
STATUSES = ("proven", "assumed", "refuted", "unknown", "timeout",
            "unsupported", "unavailable", "runtime-only")


def identity(row):
    return tuple(row[key] for key in ("stratum", "layer", "project", "logicalPath"))


def measure(manifest_path, counter):
    manifest = json.loads(manifest_path.read_text())
    if manifest["schemaVersion"] != 1 or not manifest["files"]:
        raise ValueError("Expected a nonempty schemaVersion 1 manifest")
    rows = manifest["files"]
    if len({identity(row) for row in rows}) != len(rows):
        raise ValueError("Duplicate frozen input identity")
    result = {}
    with tempfile.TemporaryDirectory(prefix="calor-proof-yield-") as directory:
        for stratum in sorted({row["stratum"] for row in rows}):
            selected = [dict(row, path=str((manifest_path.parent / row["path"]).resolve()))
                        for row in rows if row["stratum"] == stratum]
            path = Path(directory) / f"{stratum}.json"
            path.write_text(json.dumps(dict(schemaVersion=1, files=selected)) + "\n")
            run = subprocess.run(["dotnet", str(counter), "--manifest", str(path)],
                                 text=True, capture_output=True, timeout=1200)
            if run.returncode:
                raise RuntimeError(f"{stratum}: counter exited {run.returncode}: {run.stderr}")
            report = json.loads(run.stdout)
            if not report["complete"] or report["errors"] or report["missingSourceCensuses"]:
                raise ValueError(f"{stratum}: incomplete counter observation")
            options = report["options"]
            if not options["verifyContracts"] or not options["verifyRefinements"] or options["cacheEnabled"]:
                raise ValueError(f"{stratum}: wrong verification channels/cache configuration")
            expected = {identity(row): row for row in selected}
            actual = {identity(file["input"]): file for file in report["files"]}
            if set(expected) != set(actual) or len(actual) != len(report["files"]):
                raise ValueError(f"{stratum}: counter changed the frozen source scope")
            for key, file in actual.items():
                if (not file["verified"] or not file["contractsReached"] or
                        not file["obligationsReached"] or file["observationErrors"] or
                        file["input"]["sha256"] != expected[key]["sha256"]):
                    raise ValueError(f"{key}: unverified source or missing/mismatched observation")
                file["input"]["path"] = next(row["path"] for row in rows if identity(row) == key)
            result[stratum] = report
    return result


def markdown(before, current):
    lines = ["## Frozen proof yield", "",
             f"Entry commit: `{before['entryCommit']}`. Baseline counter commit: `{before['counterCommit']}`.",
             f"Input freeze: `{before['inputFreezeCommit']}`.", "",
             "Goal counts from the common counter; SAT is separate, not Proven. "
             "Source-clause denominators/projections remain in before.json.", "",
             "| Stratum/layer | Compiler | " + " | ".join(STATUSES) + " | SAT / UNSAT / undecided |",
             "|---|---|" + "---:|" * (len(STATUSES) + 1)]
    runs = ["", "### Run identities", ""]
    details = ["", "### Assumptions and actual unsupported reasons", "",
               "A dash means the counter did not list that key."]
    for stratum, report in current.items():
        old = before["strata"][stratum]["inventory"]
        def sources(value):
            return {identity(file["input"]): file["input"]["sha256"] for file in value["files"]}
        if sources(old) != sources(report):
            raise ValueError(f"{stratum}: sources differ from the frozen baseline")
        if set(old["byLayer"]) != set(report["byLayer"]):
            raise ValueError(f"{stratum}: layers differ from the frozen baseline")
        arms = (("entry", old), ("current", report))
        for label, source in arms:
            trust = source["trustRoots"]
            reasons = ", ".join(trust["reasonCodes"])
            state = trust["state"] + (f" ({reasons})" if reasons else "")
            runs.extend([f"- **{stratum} / {label}**: trustRoots: {state}",
                         f"  - Compiler SHA-256: `{source['compilerSha256']}`",
                         f"  - Adapter SHA-256: `{source['adapterSha256']}`"])
        for layer in old["byLayer"]:
            for label, source in arms:
                counts = source["byLayer"][layer]
                sat = counts["refinementSatisfiability"]
                lines.append(f"| {stratum}/{layer} | {label} | " +
                             " | ".join(str(counts["status"][key]) for key in STATUSES) +
                             f" | {sat['satisfiable']} / {sat['unsatisfiable']} / {sat['undecided']} |")
            details.extend(["", f"#### {stratum}/{layer}", ""])
            for key in ("assumedByAssumption", "unsupportedByReason"):
                entry, now = (source["byLayer"][layer][key] for _, source in arms)
                if not entry and not now:
                    details.extend([f"`{key}`: none in either run.", ""])
                    continue
                details.extend([f"| {key} | entry | current |", "|---|---:|---:|"])
                for reason in sorted(entry.keys() | now.keys()):
                    text = html.escape(reason, quote=False).replace("|", "&#124;").replace("\n", "<br>")
                    details.append(f"| {text} | {entry.get(reason, '-')} | {now.get(reason, '-')} |")
                details.append("")
    return "\n".join(lines + runs + details)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--manifest", type=Path, default=ROOT / "bench/proof-yield/manifest.json")
    parser.add_argument("--before", type=Path, default=ROOT / "bench/proof-yield/before.json")
    parser.add_argument("--counter", type=Path, default=HOST)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--summary", type=Path)
    args = parser.parse_args()
    if args.summary and args.summary.resolve() == args.output.resolve():
        parser.error("--summary and --output must be different files")
    for path in filter(None, (args.output, args.summary)):
        if path.exists():
            raise FileExistsError(f"Refusing a stale measurement output: {path}")
    before = json.loads(args.before.read_text())
    current = measure(args.manifest.resolve(), args.counter.resolve())
    if set(current) != set(before["strata"]):
        raise ValueError("Strata differ from the frozen baseline")
    table = markdown(before, current)
    output = dict(schemaVersion=1, inputFreezeCommit=before["inputFreezeCommit"],
                  entryCommit=before["entryCommit"], counterCommit=before["counterCommit"],
                  strata=current)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(output, indent=2) + "\n")
    if args.summary:
        args.summary.parent.mkdir(parents=True, exist_ok=True)
        args.summary.write_text(table)
    print(table)


if __name__ == "__main__":
    main()
