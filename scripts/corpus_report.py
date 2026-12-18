#!/usr/bin/env python3
"""Measure default project-mode migration on restored copies of the pinned libraries.

To add a column, register a function in COLUMNS. It receives (working_copy,
per_file) while the migrated sources still exist and returns a JSON object.
Adding a key does not change schema_version. Raise or return {"error": message}
on failure; the report retains the error and the job fails after all columns run.

The effects-default build also sets CalorUnknownEffectReport, so the Calor build task
writes one unknown-effect record per .calr into UNKNOWN_EFFECTS inside the copy (#1802).
The build forces effect checking on with the strict unknown-call policy and uses the
project's own references; its status does not affect the records. They are archived under
unknown-effects/<project>/ with the full unknown-callee list.

The code_density column (#1746) counts every written .calr and the C# file it replaces with
the offline o200k_base counter of #1799 (an o200k proxy, not a Claude count), on these
buildable default-migrated copies. Files with contracts are those `calor index build` lists
in its Contracts section. The release-time Anthropic figure is a separate maintainer dispatch.

The guards column (#1848) uses the original library build before rewiring. Each report
lists external rows separately. Only a successful three-project run writes guards.json
with the pooled reading and splits; no agent observations enter that file.
"""

import argparse
from collections import Counter
from fractions import Fraction
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
PROJECTS = {
    # Submodule directory, framework, whether the library is multi-targeted.
    "MediatR": ("MediatR", "net6.0", True),
    "Serilog": ("serilog", "net10.0", True),
    "FluentValidation": ("FluentValidation", "net8.0", False),
}
CLASSES = ("native", "partly_preserved", "whole_file_preserved", "unwritten")
# #1782 after rows at 32a0d1f64, in the same order as the Markdown table.
BASELINE = {
    "MediatR": (33, 20, 12, 0, 1, 32, "failed", "failed"),
    "Serilog": (110, 66, 31, 13, 0, 110, "failed", "failed"),
    "FluentValidation": (140, 61, 77, 1, 1, 139, "passed", "passed"),
}
UNKNOWN_EFFECTS = ".calor-unknown-effects"
TOP_CALLEES = 20
DIAGNOSTIC = re.compile(r"CS8669|\b(?:CS|Calor|MSB|NU|NETSDK)\d{4,}\b")


def git(directory, *args):
    return subprocess.check_output(["git", "-C", directory, *args], text=True).strip()


def classify(envelope, copy, library):
    data = envelope["data"]
    rows = data["fileResults"]
    if (envelope.get("command") != "migrate" or not rows
            or len(rows) != data["summary"]["totalFiles"]):
        raise ValueError("Missing or incomplete per-file migrate report")
    seen = set()
    pairs = {}
    per_file = []
    counts = Counter()
    for row in rows:
        source = (copy / row["sourcePath"]).resolve()
        if source in seen:
            raise ValueError(f"Duplicate source: {source}")
        seen.add(source)
        path = str(source.relative_to(copy)) if source.is_relative_to(copy) else str(source)
        output = (copy / row["outputPath"]).resolve() if row["outputPath"] else None
        written = output is not None and output.is_file()
        if not written and (row["status"] in (0, 1) or row.get("outputWritten")):
            raise ValueError(f"Claimed output does not exist: {path}")
        losses = row["losses"]
        paths = row.get("conversionPaths")
        if written:
            if (not source.is_relative_to(library.parent) or not source.is_file()
                    or not output.is_relative_to(library.parent) or output.suffix != ".calr"
                    or output in pairs):
                raise ValueError(f"Invalid source/output pair: {source} -> {output}")
            pairs[output] = source
            kind = ("whole_file_preserved" if any(
                loss["feature"] == "whole-file-preservation" for loss in losses)
                else "partly_preserved" if losses else "native")
        else:
            kind = "unwritten"
        round_trip = paths["roundTrip"] if paths else "not-run"
        counts[kind] += 1
        counts["verified"] += int(written and round_trip == "verified")
        per_file.append({
            "path": path, "class": kind, "round_trip": round_trip,
            "output": str(output.relative_to(copy)) if written and output.is_relative_to(copy) else None,
            "trigger": sorted({loss["trigger"] for loss in losses if loss.get("trigger")}),
            "diagnostic_ids": sorted({code for issue in row["issues"]
                                      for code in DIAGNOSTIC.findall(issue["message"])}),
        })
    if set(library.parent.rglob("*.calr")) != set(pairs):
        raise ValueError("Written .calr inventory disagrees with migration results")
    return ({"total": len(rows), **{k: counts[k] for k in (*CLASSES, "verified")}},
            sorted(per_file, key=lambda row: row["path"]), pairs)


def share(part, whole):
    return round(part / whole, 4) if whole else None


def unknown_effect_share(copy, per_file):
    """#1802: unknown-declared callables and unknown-charged sites over every measured file."""
    directory = copy / UNKNOWN_EFFECTS
    records = sorted(directory.rglob("*.unknown-effects.json")) if directory.is_dir() else []
    if not records:
        return {"error": "the effects-default build wrote no unknown-effect records"}
    totals = Counter()
    callees = Counter()
    not_measured = []
    for path in records:
        record = json.loads(path.read_text(encoding="utf-8"))
        if not record["measured"]:
            not_measured.append({"path": record["source"], "reason": record["reason"]})
            continue
        totals["measured_files"] += 1
        for key in ("total", "declares_unknown", "effects_assumed", "body_charged_unknown"):
            totals[f"callables_{key}"] += record["callables"][key]
        totals["sites"] += record["sites"]["total"]
        totals["charged_unknown_sites"] += record["sites"]["charged_unknown"]
        callees.update({row["callee"]: row["sites"] for row in record["unknown_callees"]})
    ranked = sorted(callees.items(), key=lambda pair: (-pair[1], pair[0]))
    (directory / "unknown-callees.json").write_text(json.dumps(
        [{"callee": callee, "sites": count} for callee, count in ranked], indent=2) + "\n",
        encoding="utf-8")
    return {
        "unknown_declared_share": share(totals["callables_declares_unknown"], totals["callables_total"]),
        "unknown_charged_site_share": share(totals["charged_unknown_sites"], totals["sites"]),
        "measured_files": totals["measured_files"],
        "not_measured_files": sorted(not_measured, key=lambda row: row["path"]),
        "callables": totals["callables_total"],
        "unknown_declared_callables": totals["callables_declares_unknown"],
        "effects_assumed_callables": totals["callables_effects_assumed"],
        "unknown_charged_body_callables": totals["callables_body_charged_unknown"],
        "sites": totals["sites"],
        "unknown_charged_sites": totals["charged_unknown_sites"],
        "distinct_unknown_callees": len(ranked),
        "top_unknown_callees": [{"callee": callee, "sites": count}
                                for callee, count in ranked[:TOP_CALLEES]],
    }


DENSITY_CLASSES = ("native", "partly_preserved", "whole_file_preserved")
PROXY = "o200k proxy"


def count_o200k(paths):
    """#1799's offline counter (tools/calor-o200k-count, built with the solution): {path: tokens}."""
    counter = ROOT / "tools/calor-o200k-count/bin/Release/net10.0/calor-o200k-count.dll"
    if not counter.is_file():
        raise ValueError(f"o200k counter not built: {counter.relative_to(ROOT)}")
    with tempfile.NamedTemporaryFile("w", suffix=".list", delete=False, encoding="utf-8") as listing:
        listing.write("".join(f"{path}\n" for path in paths))
    try:
        out = subprocess.run(["dotnet", str(counter), "--list", listing.name], capture_output=True,
                             text=True, encoding="utf-8", check=True).stdout.splitlines()
    finally:
        Path(listing.name).unlink()
    if not out or out[0] != "encoding\to200k_base" or len(out) != len(paths) + 1:
        raise ValueError("o200k counter output is malformed")
    counts = {}
    for line, path in zip(out[1:], paths):
        count, _, name = line.partition("\t")
        if name != str(path) or not count.isdigit():
            raise ValueError("o200k counter output is malformed")
        counts[path] = int(count)
    return counts


def index_contracts(directory):
    """`calor index build` over the migrated sources: (files with a refinement or postcondition,
    files the index could not read). The index's Contracts list records parameter refinements as
    `precondition` and `=>` clauses as `postcondition`, with the file they sit in."""
    compiler = ROOT / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
    subprocess.run(["dotnet", str(compiler), "index", "build", str(directory)], capture_output=True,
                   check=True)
    index = json.loads((directory / "obj/calor/.calor-index.json").read_text(encoding="utf-8"))
    with_contracts = {row["File"] for row in index["Contracts"]
                      if row["Kind"] in ("precondition", "postcondition")}
    unread = {row if isinstance(row, str) else row.get("File", str(row))
              for row in index["Residual"]["UnreadableFiles"]}
    return with_contracts, unread


def nullable_oblivious(copy, per_file):
    """#1834: probe only the outer module header, never text inside a preserved payload."""
    project = f"src/{copy.name}/{copy.name}.csproj"
    framework = PROJECTS[copy.name][1]
    nullable = subprocess.check_output(
        ["dotnet", "msbuild", project, f"-p:TargetFramework={framework}", "-getProperty:Nullable"],
        cwd=copy, text=True).strip()
    classes = {kind: {"modules": 0, "oblivious": 0} for kind in ("native", "partly_preserved")}
    excluded = Counter()
    headers = {}
    suffix = b" nullable oblivious"
    for row in per_file:
        kind = row["class"]
        if kind not in classes:
            excluded[kind] += 1
            continue
        path = row["output"]
        source = (copy / path).read_bytes()
        header = re.search(rb"^(?:\xef\xbb\xbf)?module [^\r\n]+", source, re.MULTILINE)
        if not header:
            raise ValueError(f"Missing module header: {path}")
        classes[kind]["modules"] += 1
        if header.group().endswith(suffix):
            classes[kind]["oblivious"] += 1
            headers[path] = header.end()

    column = {"project_nullable": nullable or None, **classes,
              "unwritten": excluded["unwritten"], "whole_file_preserved": excluded["whole_file_preserved"],
              "probe": {}}
    # Stay under the same global.json, but force fresh compilation and fresh per-file records.
    with tempfile.TemporaryDirectory(dir=copy.parent) as temp:
        scratch = Path(temp) / copy.name
        shutil.copytree(copy, scratch, ignore=shutil.ignore_patterns("bin", "obj", UNKNOWN_EFFECTS))
        for path, end in headers.items():
            source = (scratch / path).read_bytes()
            (scratch / path).write_bytes(source[:end - len(suffix)] + source[end:])
        log = Path(temp) / "probe.log"
        result = build(scratch, project, framework, False, log)
        column["probe_build"] = result["status"]
        library = (scratch / project).parent
        diagnostics = {path: Counter() for path in headers}
        # build.errors stops at 20 and omits warnings. MSBuild replays lines in its summary.
        lines = log.read_text(encoding="utf-8", errors="replace").splitlines()
        for line in dict.fromkeys(line.strip() for line in lines):
            match = re.match(r"^\s*(.+?\.calr)(?:\([\d,]+\))?: (?:Calor )?(?:error|warning) (\w+\d+):", line)
            if match:
                file, code = match.groups()
                path = (library / file).relative_to(scratch).as_posix()
                if path in diagnostics:
                    diagnostics[path][code] += 1
        for path, counts in diagnostics.items():
            relative = (scratch / path).relative_to(library)
            record = scratch / UNKNOWN_EFFECTS / f"{relative}.unknown-effects.json"
            if not record.is_file():
                raise ValueError(f"No scratch compile record for {path}: {result['errors'][:1]}")
            data = json.loads(record.read_text(encoding="utf-8"))
            if not data["measured"] and (not counts or data["reason"].startswith("exception:")):
                raise ValueError(f"Incomplete scratch compile for {path}: {data['reason']}")
            column["probe"][path] = dict(sorted(counts.items())) or "compiles clean"
    return column


def code_density(copy, per_file):
    """#1746: migrated .calr tokens over the tokens of the C# file each replaces, o200k proxy."""
    written = [row for row in per_file if row["class"] in DENSITY_CLASSES]
    if not written:
        raise ValueError("no written .calr files to measure")
    paths = sorted({copy / row["path"] for row in written} | {copy / row["output"] for row in written})
    tokens = count_o200k(paths)
    library = Path(os.path.commonpath([str((copy / row["output"]).parent) for row in written]))
    with_contracts, unread = index_contracts(library)
    relative = lambda row: (copy / row["output"]).relative_to(library).as_posix()

    def ratio(rows):
        calor = sum(tokens[copy / row["output"]] for row in rows)
        csharp = sum(tokens[copy / row["path"]] for row in rows)
        return {"files": len(rows), "calor_tokens": calor, "csharp_tokens": csharp,
                "ratio": round(calor / csharp, 4) if rows and csharp else None}

    native = [row for row in written if row["class"] == "native"]
    contracts = [row for row in native if relative(row) in with_contracts]
    return {
        "tokenizer": f"o200k_base ({PROXY})",
        "native_file_fraction": share(len(native), len(per_file)),
        "files_total": len(per_file),
        "overall": ratio(written),
        "native": ratio(native),
        "preserved": ratio([row for row in written if row["class"] != "native"]),
        "partly_preserved": ratio([row for row in written if row["class"] == "partly_preserved"]),
        "whole_file_preserved": ratio([row for row in written if row["class"] == "whole_file_preserved"]),
        "with_contracts": {**ratio(contracts),
                           "detection": "calor index build: Contracts entries of kind precondition "
                                        "(parameter refinement) or postcondition",
                           "native_files_unread_by_index": sorted(
                               relative(row) for row in native if relative(row) in unread)},
    }


def guards(copy, per_file, pin):
    harness = ROOT / "tools/Calor.RoundTrip.Harness/bin/Release/net10.0/Calor.RoundTrip.Harness.dll"
    project = f"src/{copy.name}/{copy.name}.csproj"
    result = subprocess.run(["dotnet", harness, "guard-census", project, PROJECTS[copy.name][1], pin],
                            cwd=copy, text=True, input=json.dumps(per_file), capture_output=True)
    if result.returncode:
        raise ValueError(result.stderr.strip() or f"guard-census exited {result.returncode}")
    column = json.loads(result.stdout)
    if (not isinstance(column, dict) or not isinstance(column.get("records"), list)
            or column.get("total") != len(column["records"])
            or column.get("liftable") != sum(g["liftable"] for g in column["records"])
            or column.get("liftable_wide") != sum(g["liftable_wide"] for g in column["records"])):
        raise ValueError("Incomplete guard census")
    return column


def guard_summary(columns):
    records = [record for column in columns for record in column["records"]]
    native = sum(g["file_status"] == "native" for g in records)
    liftable = sum(g["liftable"] for g in records)
    projects = sum(column["liftable"] > 0 for column in columns)
    wide = [g for g in records if g["liftable_wide"]]
    if native < 100:
        reading = "not measurable"
    elif liftable >= 25 and projects >= 2 and 10 * liftable >= native:
        reading = "go"
    elif liftable < 10:
        reading = "drop"
    else:
        reading = "hold"
    dominating = Counter((g["exception"], t) for g in records if g["dominating"]
                         for t in set(g["param_types"]))
    nulls = [g for g in records if g["null_guard"]]
    return {"reading": reading, "native": native, "liftable": liftable, "projects_with_liftable": projects,
            "liftable_wide": len(wide), "wide_splits": {
                key: Counter(str(g[key]).lower() for g in wide)
                for key in ("dispatch", "shape", "custom_message")},
            "total": len(records), "null_guards": len(nulls),
            "null_share": len(nulls) / len(records) if records else None,
            "dominating_native_null": sum(g["dominating"] and g["file_status"] == "native" for g in nulls),
            "dominating": [{"exception": e, "param_type": t, "sites": n}
                           for (e, t), n in sorted(dominating.items())]}


def run_inventory(copy, per_file):
    counter = ROOT / "tools/Calor.ProofInventory/bin/Release/net10.0/Calor.ProofInventory.dll"
    project = f"src/{copy.name}/{copy.name}.csproj"
    process = subprocess.run(["dotnet", str(counter), "--project", project,
                              "--framework", PROJECTS[copy.name][1], "--corpus"],
                             cwd=copy, text=True, input=json.dumps(per_file), capture_output=True)
    if process.returncode not in (0, 1) or not process.stdout:
        raise ValueError(f"Proof inventory failed ({process.returncode}): {process.stderr}")
    result = json.loads(process.stdout)
    if process.returncode or not result["complete"] or result["counts"]["status"]["unavailable"]:
        result["error"] = "Incomplete proof inventory; see errors and per-file observationErrors"
    return result


def proof_status(copy, per_file):
    result = run_inventory(copy, per_file)
    expected = {row["output"]: row["class"] for row in per_file
                if row["class"] in ("native", "partly_preserved")}
    actual = {f["input"]["logicalPath"]: f["input"]["layer"] for f in result["files"]}
    if actual != expected or len(actual) != len(result["files"]):
        raise ValueError("Proof inventory does not match migration classes")
    return result


COLUMNS = {"unknown_effect_share": unknown_effect_share, "code_density": code_density,
           "proof_status": proof_status,
           "nullable_oblivious": nullable_oblivious}
# #1647 decision 2 (b): native files each project must keep, at the counts measured when #1647
# closes. A fall fails the scheduled job. Only a reviewed pull request may lower a floor, naming
# the files and the reason, as `_update_workflow.lowering` in eng/roundtrip-baselines.json says.
NATIVE_FLOORS = {"MediatR": 20, "Serilog": 66, "FluentValidation": 61}


def wire_build(project, pairs, tasks):
    tree = ET.parse(project)
    root = tree.getroot()
    properties = ET.SubElement(root, "PropertyGroup")
    ET.SubElement(properties, "CalorTasksAssembly").text = str(tasks)
    ET.SubElement(properties, "CalorSdkImportRuntime").text = "false"
    items = ET.SubElement(root, "ItemGroup")
    for output, source in sorted(pairs.items()):
        ET.SubElement(items, "Compile", Remove=source.relative_to(project.parent).as_posix())
        ET.SubElement(items, "CalorCompile", Include=output.relative_to(project.parent).as_posix())
    ET.SubElement(root, "Import", Project=str(ROOT / "src/Calor.Sdk/Sdk/Sdk.targets"))
    tree.write(project, encoding="utf-8", xml_declaration=True)


def run_logged(command, cwd, log):
    with log.open("w", encoding="utf-8") as stream:
        return subprocess.run(command, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT).returncode


def build(copy, project, framework, effects_off, log):
    command = ["dotnet", "build", project, "-f", framework, "-p:NuGetAudit=false",
               "-nodeReuse:false", "-p:UseSharedCompilation=false"]
    if effects_off:
        command.append("-p:CalorEnforceEffects=false")
    else:
        command.append(f"-p:CalorUnknownEffectReport={copy / UNKNOWN_EFFECTS}")
    code = run_logged(command, copy, log)
    errors = []
    with log.open(encoding="utf-8", errors="replace") as stream:
        for line in stream:
            if re.search(r"\berror(?:\s+\w+\d+)?\s*:", line, re.IGNORECASE):
                line = line.strip().replace(str(copy) + "/", "")
                if line not in errors:
                    errors.append(line)
                if len(errors) == 20:
                    break
    return {"status": "passed" if code == 0 else "failed", "exit_code": code, "errors": errors}


def measure(name, compiler, tasks, output, commit):
    folder, framework, multi = PROJECTS[name]
    source = ROOT / "bench/corpus" / folder
    pin = git(ROOT, "rev-parse", f"HEAD:bench/corpus/{folder}")
    if (git(source, "rev-parse", "HEAD") != pin or
            git(source, "status", "--porcelain", "--untracked-files=all", "--ignored=matching")):
        raise ValueError(f"{name}: corpus must be clean at its committed pin")
    project = f"src/{name}/{name}.csproj"
    raw = output / f"{name}-migrate.json"
    with tempfile.TemporaryDirectory(prefix=f"calor-corpus-{name}-") as temp:
        # Select Calor's SDK, not a subject's historical one or the host's newest major.
        shutil.copyfile(ROOT / "global.json", Path(temp) / "global.json")
        copy = Path(temp).resolve() / name
        shutil.copytree(source, copy, ignore=shutil.ignore_patterns(".git", "global.json"))
        if run_logged(["dotnet", "restore", project, "-p:NuGetAudit=false"],
                      copy, output / f"{name}-restore.log"):
            raise ValueError(f"{name}: restore failed; see restore log")
        args = ["migrate", project, "--report", str(raw)]
        if multi:
            args.extend(["--framework", framework])
        code = run_logged(["dotnet", compiler, *args], copy, output / f"{name}-migrate.log")
        if code not in (0, 1):
            raise ValueError(f"{name}: migrate crashed with exit {code}")
        envelope = json.loads(raw.read_text(encoding="utf-8"))
        library = copy / project
        counts, per_file, pairs = classify(envelope, copy, library)
        for calr in pairs:
            archived = output / "migrated" / name / calr.relative_to(copy)
            archived.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(calr, archived)
        # Capture the original project's compiler inputs before wire_build removes Compile items.
        try:
            census = guards(copy, per_file, pin)
        except (OSError, ValueError, subprocess.SubprocessError) as error:
            census = {"error": f"{type(error).__name__}: {error}"}
        wire_build(library, pairs, tasks)
        result = {
            "schema_version": 1, "project": name, "source_commit": pin, "calor_commit": commit,
            "library_project": project, "target_framework": framework, "command": ["calor", *args],
            "migrate_exit_code": code, "files": counts, "per_file": per_file,
            "build": build(copy, project, framework, True, output / f"{name}-effects-off.log"),
            "build_effects_default": build(copy, project, framework, False,
                                           output / f"{name}-effects-default.log"),
            "tests": {"status": "not-run"}, "columns": {"guards": census},
        }
        for key, function in COLUMNS.items():
            try:
                value = function(copy, per_file)
                if not isinstance(value, dict):
                    raise ValueError("column must return a JSON object")
                json.dumps(value, allow_nan=False)
            except Exception as error:  # Isolate each opt-in measurement, not the core report.
                value = {"error": f"{type(error).__name__}: {error}"}
            result["columns"][key] = value
        if (copy / UNKNOWN_EFFECTS).is_dir():
            shutil.copytree(copy / UNKNOWN_EFFECTS, output / "unknown-effects" / name)
        return result


def density_ratio(counts):
    if not isinstance(counts, dict) or any(
            type(counts.get(key)) is not int or counts[key] <= 0
            for key in ("calor_tokens", "csharp_tokens")):
        raise ValueError("expected positive integer calor_tokens and csharp_tokens")
    return Fraction(counts["calor_tokens"], counts["csharp_tokens"])


def check_density(name, columns, references):
    density = columns.get("code_density")
    if isinstance(density, dict) and "error" in density:
        return  # Column errors already fail the job.
    try:
        current = density_ratio(density.get("overall") if isinstance(density, dict) else None)
    except ValueError as error:
        columns["code_density"] = {"error": f"Invalid overall density: {error}"}
        return
    try:
        ceiling = density_ratio(references.get(name))
    except ValueError as error:
        density["error"] = f"Invalid density reference for {name}: {error}"
        return
    # Subtract before converting to float: even a change hidden by display rounding counts.
    delta = current - ceiling
    density["reference"] = references[name]
    density["delta"] = float(delta)
    if delta > 0:
        return (f"{name}: overall proxy density {float(current):.9g} exceeds ceiling "
                f"{float(ceiling):.9g} ({float(delta):+.9g})")


def markdown(results):
    lines = ["## Default project-mode migration", "",
             "| Project | Measurement | Total | Native | Partly preserved | Whole-file preserved "
             "| Unwritten | Verified | Build (effects off) | Build (default) |",
             "|---|---|---:|---:|---:|---:|---:|---:|---|---|"]
    for result in results:
        name, counts = result["project"], result["files"]
        current = [counts[k] for k in ("total", *CLASSES, "verified")]
        current.extend([result["build"]["status"], result["build_effects_default"]["status"]])
        for label, values in ((result["calor_commit"][:9], current),
                              ("#1782 (32a0d1f64)", BASELINE[name])):
            lines.append("| " + " | ".join(map(str, (name, label, *values))) + " |")
    lines += ["", "Native floors (#1647): " + ", ".join(
        f"{name} {floor}" for name, floor in NATIVE_FLOORS.items())
        + ". The job fails when a project writes fewer native files."]
    lines += ["", "## Unknown-effect share (#1802)", "",
              "| Project | Unknown-declared callables | Unknown-charged sites | Files not measured "
              "| Most frequent unknown callee |", "|---|---:|---:|---:|---|"]
    for result in results:
        column = result["columns"].get("unknown_effect_share", {})
        if "error" in column or not column:
            lines.append(f"| {result['project']} | error | error | | {column.get('error', 'missing')} |")
            continue
        top = column["top_unknown_callees"]
        lines.append("| " + " | ".join(map(str, (
            result["project"],
            f"{column['unknown_declared_callables']} / {column['callables']} "
            f"({column['unknown_declared_share']})",
            f"{column['unknown_charged_sites']} / {column['sites']} "
            f"({column['unknown_charged_site_share']})",
            len(column["not_measured_files"]),
            f"`{top[0]['callee']}` ({top[0]['sites']})" if top else "none"))) + " |")
    lines += ["", f"## Code density (#1746, {PROXY})", "",
              "Migrated `.calr` tokens over the tokens of the C# file each replaces, counted offline with "
              f"`o200k_base` ({PROXY}, not a Claude count). Unwritten files are excluded from ratios.", "",
              "The job fails above the per-project overall ceiling (#1844). Delta is current minus "
              "ceiling, calculated before rounding.", "",
              "| Project | Native file fraction | Overall | Ceiling | Delta | Native | Preserved | With contracts |",
              "|---|---:|---:|---:|---:|---:|---:|---:|"]
    for result in results:
        column = result["columns"].get("code_density", {})
        if "error" in column or not column:
            lines.append(f"| {result['project']} | error | {column.get('error', 'missing')} | | | | | |")
            continue
        cell = lambda part: (f"{part['ratio']} ({part['files']} files)" if part["files"]
                             else "n/a (0 files)")
        lines.append("| " + " | ".join(map(str, (
            result["project"],
            f"{column['native_file_fraction']} ({result['files']['native']} / {column['files_total']})",
            f"{float(density_ratio(column['overall'])):.9g} ({column['overall']['files']} files)",
            f"{float(density_ratio(column['reference'])):.9g}", f"{column['delta']:+.9g}",
            cell(column["native"]), cell(column["preserved"]),
            cell(column["with_contracts"])))) + " |")
    return "\n".join(lines) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args(argv)
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        parser.error("--output must be empty (a previous report is not evidence)")
    reference_path = ROOT / "bench/corpus/density-references.json"
    try:
        references = json.loads(reference_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        parser.error(f"{reference_path}: {error}")
    if not isinstance(references, dict):
        parser.error(f"{reference_path}: expected an object keyed by project")
    compiler = ROOT / "src/Calor.Compiler/bin/Release/net10.0/calor.dll"
    tasks = ROOT / "src/Calor.Tasks/bin/Release/net10.0/Calor.Tasks.dll"
    for binary in (compiler, tasks):
        if not binary.is_file():
            parser.error(f"Build Calor in Release before measuring: missing {binary}")
    commit = git(ROOT, "rev-parse", "HEAD")
    results = []
    failures = []
    for name in PROJECTS:
        try:
            result = measure(name, compiler, tasks, output, commit)
            violation = check_density(name, result["columns"], references)
            if violation:
                failures.append(violation)
            (output / f"{name}.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
            results.append(result)
            failures.extend(f"{name}/{row['path']}: CS8669" for row in result["per_file"]
                            if "CS8669" in row["diagnostic_ids"])
            failures.extend(f"{name}/{key}: {value['error']}" for key, value in result["columns"].items()
                            if "error" in value)
            if result["files"]["native"] < NATIVE_FLOORS[name]:
                failures.append(f"{name}: {result['files']['native']} native files, below the floor "
                                f"of {NATIVE_FLOORS[name]} (NATIVE_FLOORS in scripts/corpus_report.py)")
        except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
            failures.append(f"{name}: {error}")
    if not failures and len(results) == 3:
        pooled = guard_summary([result["columns"]["guards"] for result in results])
        (output / "guards.json").write_text(json.dumps(pooled, indent=2) + "\n", encoding="utf-8")
    (output / "summary.md").write_text(markdown(results), encoding="utf-8")
    for failure in failures:
        print(failure, file=sys.stderr)
    return int(bool(failures))


if __name__ == "__main__":
    sys.exit(main())
