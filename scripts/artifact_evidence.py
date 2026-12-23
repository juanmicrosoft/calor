#!/usr/bin/env python3
"""Capture #1703 artifact identity; recheck it and require #1704 before release."""

import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys


SCHEMA = "calor/artifact-evidence/1"
ROLES = {"source", "spec", "dependency", "toolchain", "build", "generated",
         "artifact", "validation-input", "build-state"}
COMMITTED = {"source", "spec", "build", "validation-input"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode()


def digest(data):
    return hashlib.sha256(data).hexdigest()


def read_json(path):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, f"{path}: duplicate JSON key {key}")
            result[key] = value
        return result
    return json.loads(path.read_bytes(), object_pairs_hook=unique)


def local(root, name):
    require(isinstance(name, str) and name and "\\" not in name,
            f"Expected a relative POSIX path: {name!r}")
    path = Path(name)
    require(not path.is_absolute() and all(p not in ("", ".", "..") for p in name.split("/")),
            f"Unsafe path: {name}")
    current = root
    for part in path.parts:
        current = current / part
        require(not current.is_symlink(), f"Symlink evidence is not supported: {name}")
    require(current.resolve().is_relative_to(root.resolve()), f"Path escapes root: {name}")
    return current


def git(root, *args):
    return subprocess.check_output(["git", "-C", str(root), *args], stderr=subprocess.PIPE)


def snapshot(root, config):
    require(config.get("schemaVersion") == 1, "Expected capture schemaVersion 1")
    revision = config["sourceRevision"]
    require(isinstance(revision, str) and re.fullmatch(r"[0-9a-f]{40}|[0-9a-f]{64}", revision),
            "sourceRevision must be a full lowercase Git commit")
    require(git(root, "rev-parse", "HEAD").decode().strip() == revision,
            "Checkout HEAD differs from sourceRevision")
    for field in ("buildOptions", "target", "assumptions"):
        require(bool(config[field]), f"Missing explicit {field}")
    rows = []
    selections = config["inputs"]
    require({item["role"] for item in selections} == ROLES,
            f"Declare every input role, exactly from {sorted(ROLES)}")
    for item in selections:
        path = local(root, item["path"])
        require(path.exists(), f"Missing {item['role']} input: {path}")
        files = sorted(path.rglob("*")) if path.is_dir() else [path]
        if item["role"] in COMMITTED and path.is_dir():
            committed = git(root, "ls-tree", "-r", "--name-only", "-z", f"{revision}:{item['path']}")
            expected = {f"{item['path']}/{name.decode()}" for name in committed.split(b"\0") if name}
            actual = {file.relative_to(root).as_posix() for file in files if not file.is_dir()}
            require(actual == expected,
                    f"Committed {item['role']} directory membership differs: {item['path']}; "
                    f"missing={sorted(expected - actual)}, unexpected={sorted(actual - expected)}")
        require(files, f"Empty evidence input: {path}")
        found = False
        for file in files:
            relative = file.relative_to(root).as_posix()
            local(root, relative)
            if file.is_dir():
                continue
            require(file.is_file(), f"Not a regular evidence file: {file}")
            raw = file.read_bytes()
            if item["role"] in COMMITTED:
                require(git(root, "show", f"{revision}:{relative}") == raw,
                        f"Uncommitted/stale {item['role']} bytes: {relative}")
            rows.append(dict(role=item["role"], path=relative, sha256=digest(raw)))
            found = True
        require(found, f"Empty evidence input: {path}")
    require(len({(r["role"], r["path"]) for r in rows}) == len(rows),
            "Duplicate/overlapping input selections within a role")
    return sorted(rows, key=lambda row: (row["role"], row["path"]))


def members(rows, role):
    return {row["path"]: row["sha256"] for row in rows if row["role"] == role}


def check_build_state(root, config, rows):
    sources, generated = members(rows, "source"), members(rows, "generated")
    states = members(rows, "build-state")
    links = config["outputs"]
    require(len(links) == len(sources) == len(generated)
            and {link["source"] for link in links} == sources.keys()
            and {link["generated"] for link in links} == generated.keys(),
            "Build-state links must cover each source and generated file exactly once")
    for link in links:
        require(link["state"] in states, "Uncaptured build-state file")
        state = read_json(local(root, link["state"]))
        require(state.get("formatVersion") == "4.1", "Unsupported build-state format (expected 4.1)")
        for field in ("compilerHash", "compilerSemanticsVersion", "optionsHash", "manifestHash"):
            require(bool(state.get(field)), f"Build-state missing {field}")
        entry = state["files"].get(link["key"])
        validated = state.get("validatedOutputs", {}).get(link["key"])
        require(entry is not None or validated is not None,
                f"Build-state has no output observation: {link['key']}")
        require((entry is None or entry["contentHash"] == sources[link["source"]])
                and (entry or validated)["outputContentHash"] == generated[link["generated"]],
                f"Stale source/generated build-state pair: {link['source']}")


def run_existing(command, root, output, label):
    """Keep raw stdout/stderr even when generation fails or times out."""
    stdout, stderr = output / f"{label}.json", output / f"{label}.stderr"
    with stdout.open("xb") as out, stderr.open("xb") as err:
        try:
            run = subprocess.run(command, cwd=root, stdout=out, stderr=err, timeout=1200)
        except subprocess.TimeoutExpired as error:
            (output / f"{label}.process.json").write_bytes(
                canonical(dict(command=command, timedOut=True)) + b"\n")
            raise ValueError(f"{label} timed out; retain {output}") from error
    process = dict(command=command, exitCode=run.returncode, timedOut=False)
    (output / f"{label}.process.json").write_bytes(canonical(process) + b"\n")
    require(run.returncode == 0, f"{label} exited {run.returncode}; inspect retained {stderr}")
    return read_json(stdout)


def check_inventory(root, config, rows, report, *, observed_root=None):
    observed_root = observed_root or root
    require(report.get("schemaVersion") == 1 and report.get("complete") is True
            and report.get("errors") == [] and report.get("missingSourceCensuses") == 0
            and bool(report.get("z3Version")), "Incomplete inventory or unavailable solver")
    options = report["options"]
    require(options.get("verifyContracts") is True and options.get("verifyRefinements") is True
            and options.get("cacheEnabled") is False,
            "Inventory must observe both channels without cache")
    tools = members(rows, "toolchain")
    tool_directory = Path(config["compiler"]).parent
    require(tool_directory == Path(config["counter"]).parent
            and (tool_directory / "Calor.Runtime.dll").as_posix() in tools,
            "Capture a colocated compiler, counter and Calor.Runtime.dll")
    require(report["compilerSha256"] == tools[config["compiler"]]
            and report["adapterSha256"] == tools[config["counter"]],
            "Inventory used a different compiler/counter binary")
    require(all(options.get(field) in tools.values() for field in ("z3NativeSha256", "z3ManagedSha256")),
            "Inventory solver binaries are absent from captured toolchain")
    dependencies = members(rows, "dependency")
    require(all(reference["sha256"] in dependencies.values() for reference in options.get("references") or []),
            "Inventory references are absent from captured dependencies")
    sources = members(rows, "source")
    outputs = {link["source"]: link["generated"] for link in config["outputs"]}
    observed = {}
    for file in report["files"]:
        path = Path(file["input"]["path"])
        path = path if path.is_absolute() else observed_root / path
        require(path.is_relative_to(observed_root), "Inventory source outside captured root")
        name = path.relative_to(observed_root).as_posix()
        require(name not in observed, f"Duplicate inventory source: {name}")
        observed[name] = file["input"]["sha256"]
        require(file.get("verified") is True and file.get("contractsReached") is True
                and file.get("obligationsReached") is True and file.get("observationErrors") == [],
                f"Inventory did not verify both channels: {name}")
        require(name in outputs and file["generatedSha256"] == members(rows, "generated")[outputs[name]],
                f"Inventory/build generated C# differs: {name}")
        require(file.get("preservedBytes") == 0, f"Unchecked preserved C# boundary: {name}")
        for site in file["sites"]:
            require(site["status"] != "refuted", f"Refuted obligation: {name}/{site['id']}")
            require(site["status"] != "unavailable", f"Unavailable obligation: {name}/{site['id']}")
            if site["kind"] == "RefinementSatisfiability":
                continue
            require(site["guard"] in ("emitted", "elided")
                    and (site["guard"] != "elided" or
                         site["status"] == "proven" and not site["isVacuous"]),
                    f"Unchecked/vacuous obligation: {name}/{site['id']}")
    require(observed == sources, "Inventory source scope/digests differ from captured sources")
    require(report["trustRoots"]["state"] in ("locked", "unlocked"),
            "Violated or unknown trust-root state")


def check_packet(report):
    require(report.get("command") == "review-packet" and isinstance(report.get("data"), dict),
            "Missing review-packet envelope")
    require(not any(d.get("severity", "").lower() == "error" for d in report["diagnostics"]),
            "Review-packet compilation failed")
    require(report["data"].get("waivers") == [], "Review-packet discloses a waiver")


def capture(root, config_path, output):
    root = root.resolve()
    config = read_json(config_path)
    before = snapshot(root, config)
    check_build_state(root, config, before)
    tools = members(before, "toolchain")
    require(config["compiler"] in tools and config["counter"] in tools,
            "Capture actual compiler and counter under toolchain inputs")
    require(config["baselineRef"] == git(root, "rev-parse", config["baselineRef"]).decode().strip(),
            "baselineRef must be a full resolved Git revision")
    output.mkdir(parents=True, exist_ok=False)
    (output / "capture.json").write_bytes(canonical(config) + b"\n")
    sources = sorted(members(before, "source"))
    command = ["dotnet", str(local(root, config["counter"])), *sources]
    if config.get("project"):
        require(config["project"] in members(before, "build"), "Project must be a build input")
        command.extend(["--project", config["project"]])
        if config.get("framework"):
            command.extend(["--framework", config["framework"]])
    command.extend(["--policy", config["baselineRef"], config["sourceRevision"]])
    inventory = run_existing(command, root, output, "inventory")
    check_inventory(root, config, before, inventory)
    packet_command = ["dotnet", str(local(root, config["compiler"])), "review-packet",
                      *sources, "--baseline-ref", config["baselineRef"], "--json"]
    dependencies = members(before, "dependency")
    for reference in inventory["options"].get("references") or []:
        path = next(name for name, sha256 in dependencies.items() if sha256 == reference["sha256"])
        packet_command.extend(["--reference", str(local(root, path))])
    packet = run_existing(packet_command, root, output, "review-packet")
    check_packet(packet)
    require(snapshot(root, config) == before, "Inputs/artifact changed during evidence generation")
    reports = {file.name: digest(file.read_bytes()) for file in sorted(output.iterdir())}
    descriptor = dict(schema=SCHEMA, captureRoot=str(root), configuration=config, files=before, reports=reports)
    record = dict(descriptor=descriptor, candidate=digest(canonical(descriptor)))
    (output / "record.json").write_bytes(canonical(record) + b"\n")
    return record


def check_identity(root, output, expected_candidate):
    require(re.fullmatch(r"[0-9a-f]{64}", expected_candidate) is not None,
            "An independently pinned lowercase candidate SHA-256 is required")
    record = read_json(output / "record.json")
    descriptor = record["descriptor"]
    require(descriptor["schema"] == SCHEMA, "Unsupported artifact evidence schema")
    require(record["candidate"] == expected_candidate == digest(canonical(descriptor)),
            "Artifact evidence does not match expected candidate")
    config = descriptor["configuration"]
    rows = snapshot(root, config)
    require(rows == descriptor["files"], "Stale input, toolchain, build option or final artifact")
    check_build_state(root, config, rows)
    expected_reports = {"capture.json", "inventory.json", "inventory.stderr", "inventory.process.json",
                        "review-packet.json", "review-packet.stderr", "review-packet.process.json"}
    require(descriptor["reports"].keys() == expected_reports, "Missing evidence-generation record")
    for name, sha256 in descriptor["reports"].items():
        require(digest(local(output, name).read_bytes()) == sha256, f"Changed evidence report: {name}")
    require(read_json(output / "capture.json") == config, "Capture configuration mismatch")
    for label in ("inventory", "review-packet"):
        process = read_json(output / f"{label}.process.json")
        require(process.get("exitCode") == 0 and process.get("timedOut") is False,
                f"Failed evidence process: {label}")
    inventory = read_json(output / "inventory.json")
    observed_root = Path(descriptor["captureRoot"])
    require(observed_root.is_absolute(), "Missing absolute capture-root provenance")
    check_inventory(root, config, rows, inventory, observed_root=observed_root)
    check_packet(read_json(output / "review-packet.json"))
    return inventory


def release_check(root, output, candidate, plan):
    inventory = check_identity(root.resolve(), output, candidate)
    plan_bytes = plan.read_bytes()
    policy = read_json(plan)
    record = read_json(output / "record.json")
    config = record["descriptor"]["configuration"]
    tools = members(record["descriptor"]["files"], "toolchain")
    runtime = (Path(config["compiler"]).parent / "Calor.Runtime.dll").as_posix()
    require(policy["sourceRevision"] == config["sourceRevision"]
            and policy["compilerSha256"] == inventory["compilerSha256"],
            "Readiness plan source/compiler differs from artifact descriptor")
    require(policy["runtimeSha256"] == tools[runtime]
            and policy["managedZ3Sha256"] == inventory["options"]["z3ManagedSha256"]
            and policy["nativeZ3Sha256"] == inventory["options"]["z3NativeSha256"],
            "Readiness plan runtime/solver differs from artifact descriptor")
    # This is deliberately unavailable until the independently owned #1704 lands.
    try:
        from evidence_readiness import validate_readiness
    except ModuleNotFoundError as error:
        if error.name != "evidence_readiness":
            raise
        raise ValueError("#1704 readiness validator unavailable; release blocked") from error
    readiness = validate_readiness(plan.resolve(), candidate)
    result = dict(schemaVersion=1, candidate=candidate, ready=False, readiness=readiness,
                  effectContainment=False)
    try:
        require(readiness.get("schemaVersion") == 1 and readiness.get("candidate") == candidate,
                "Readiness reporting identity/schema failure")
        require(type(readiness.get("ready")) is bool and isinstance(readiness.get("failures"), list)
                and isinstance(readiness.get("inputs"), list) and isinstance(readiness.get("attempts"), list),
                "Incomplete readiness response")
        if readiness["ready"]:
            require(bool(readiness["attempts"]), "Readiness omitted attempt observations")
            observed = []
            for attempt in readiness["attempts"]:
                fields = ({"kind", "attempt", "directory", "runExit", "reportExit", "executed"}
                          if attempt.get("kind") == "sweep" else
                          {"kind", "attempt", "id", "exitCode", "total", "executed", "passed"})
                require(attempt.get("kind") in ("sweep", "validation") and fields <= attempt.keys(),
                        "Incomplete readiness attempt observation")
                observed.append((attempt["kind"], attempt.get("id", ""), attempt["attempt"]))
            expected = [("sweep", "", ordinal) for ordinal in range(1, policy["repetitions"] + 1)]
            expected.extend(("validation", group["id"], ordinal) for group in policy["validations"]
                            for ordinal in range(1, policy["repetitions"] + 1))
            require(Counter(observed) == Counter(expected), "Readiness omitted or duplicated attempt observations")
        require(bool(readiness.get("inputs")), "Readiness did not identify raw evidence")
        require(dict((item["path"], item["sha256"]) for item in readiness["inputs"]).get(str(plan.resolve()))
                == digest(plan_bytes), "Readiness plan is not the plan evaluated for this artifact")
        for item in readiness["inputs"]:
            require(digest(Path(item["path"]).read_bytes()) == item["sha256"],
                    f"Readiness input changed: {item['path']}")
        check_identity(root.resolve(), output, candidate)
        result.update(ready=readiness["ready"] and readiness["failures"] == [],
                      effectContainment=inventory["trustRoots"]["state"] == "locked")
    except (OSError, ValueError, KeyError, TypeError, AttributeError, subprocess.SubprocessError) as error:
        result["failures"] = [dict(kind="invalid-evidence", code="post-readiness-check", message=str(error))]
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="action", required=True)
    create = sub.add_parser("capture")
    create.add_argument("--config", type=Path, required=True)
    create.add_argument("--output", type=Path, required=True)
    check = sub.add_parser("check")
    check.add_argument("--record", type=Path, required=True, help="Record directory")
    check.add_argument("--candidate", required=True, help="Independently pinned candidate digest")
    check.add_argument("--plan", type=Path, required=True, help="Independent #1704 readiness plan")
    check.add_argument("--output", type=Path, required=True, help="New retained release-check report")
    for command in (create, check):
        command.add_argument("--root", type=Path, required=True, help="Built candidate checkout")
    args = parser.parse_args()
    if args.action == "check" and args.output.exists():
        parser.error("--output must be new; never overwrite a failed attempt")
    try:
        if args.action == "capture":
            result = capture(args.root, args.config, args.output)
        else:
            result = release_check(args.root, args.record, args.candidate, args.plan)
    except (OSError, ValueError, KeyError, TypeError, AttributeError, ImportError, subprocess.SubprocessError) as error:
        result = dict(schemaVersion=1, ready=False, failures=[str(error)])
        if args.action == "check":
            args.output.write_bytes(canonical(result) + b"\n")
        print(json.dumps(result), file=sys.stderr)
        return 1
    if args.action == "check":
        args.output.write_bytes(canonical(result) + b"\n")
    print(json.dumps(result))
    return 0 if args.action == "capture" or result["ready"] else 1


if __name__ == "__main__":
    sys.exit(main())
