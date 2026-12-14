#!/usr/bin/env python3
"""Describe one archived evaluation epoch; never run an agent or hidden test.

Nothing is built unless --unknown-effects-root is given. That option builds each valid Calor
run's archived final-src/ once with the compiler's unknown-effect recorder (eval_unknown.py,
#1802) and adds the share of callables declaring `! unknown` and of call sites charged
`unknown`, per arm and pair.

An iteration is an edited journal record. A failed iteration (heldout_fail > 0)
gets every distinct class of error from its compiler and silent-build arrays.
A completed build with failing hidden tests and no error is logic. An unmapped
code is unclassified. Named final hidden-test failures default to logic unless
the pair maps them; a missing final test log is not an empty set of failures.

First-build pass is exit == 0 on the first *edited* invocation, divided by all
valid runs (including those with no edited invocation). First-try green is
iterationsToGreen == 1, which uses the held-out tests, not the visible exit.
Calor0006 hits count iterations, not entries. Repeat rate is the fraction of
runs hitting a code that hit it in at least two edited iterations; its mean
uses the same hit-run denominator. Fix coverage is the share of observed
compiler diagnostic entries with hasFix and with isSafeToApply. A fix whose
safety is null (v0.29 has no flag) counts in hasFix and safetyUnknown, never as
unsafe; any unknown makes the safe share 'not available'. Missing inputs
are 'not available'; the collector did not measure zero by omitting a field.

Removed-form attempts are Write/Edit calls adding a section marker or Option/
Result construction to .calr. Count distinct top-level messages strictly before
the first build/test/Calor call. Count test-like .cs Writes and, in initialized
workspaces only, refusals by the product hook. A generated-code dead end is a
.g.cs Write/Edit attempt (blocked or not), or consecutive compiles with identical
normalized errors, a repeated generated error and no intervening .calr edit.
A runtime exception additionally requires the next action to reference its frame.

Example uses (#1835) count calor_help calls whose result carries an example-bank
program (a bank id beside its source) plus Read calls of the calor init starter
file; a transcript with no tool calls is 'not available', not zero.

Static opportunities are reviewed nullable values, non-bool matches/switches
and disposable locals/using sites in the pair's references, separate by language.
Among valid runs on eligible pairs, a class event is a failed iteration or
named escape of that class; a habit event is a failed iteration with both the
registered wrong-form edit and diagnostic on a pair using the reference form.
A registration carrying item 9's attributionContract uses eval_habit.py
instead: source snapshots, changed ranges, lexical/scope sites and diagnostic
spans decide true/false/unknown, and readings stay 'not available' until the
registration records review and verification. A var event also needs its
native repair to compile under --habit-compiler, the calor.dll whose sha256
the observer recorded with that check; without it var is never true.
Only registered rules select above, below, held or not measurable (habit:
admissible, not admissible or not measurable). No registered rule means
'threshold not registered', not below threshold.
"""
import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import re
import subprocess
import sys

from eval_habit import PinnedCompiler, classify_run, contract_supported, gate
from eval_reference import inventory
from eval_trace import trace_metrics
import eval_unknown

HERE = Path(__file__).resolve().parent
NA = "not available"
# Journals carrying severity, fix flags and build diagnostics (/4 adds locations).
ENRICHED = ("loop-telemetry/3", "loop-telemetry/4")
NO_THRESHOLD = "threshold not registered"
EXAMPLE_BANK = HERE.parents[1] / "src/Calor.Compiler/Resources/Teaching/Generated/example-bank.json"
STARTER_FILE = "Branching.calr"  # the file `calor init --starter` writes (InitCommand.WriteStarterAsync)
LABELS = {"exampleUsesPerRun": "example uses per run"}
CLASSES = ("unknown or removed syntax", "type error", "null", "missing case",
           "resource leak", "effect", "contract", "logic", "unclassified")


def unique_keys(items):
    result = {}
    for key, value in items:
        if key in result:
            raise ValueError(f"duplicate JSON key {key!r}")
        result[key] = value
    return result


def read_json(path):
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique_keys)
    except ValueError as error:
        raise ValueError(f"{path}: {error}") from error


def records(path):
    if not path.is_file():
        return None
    result = []
    with path.open(encoding="utf-8-sig") as source:
        for line_num, line in enumerate(source, 1):
            if line.strip():
                try:
                    row = json.loads(line, object_pairs_hook=unique_keys)
                    if not isinstance(row, dict):
                        raise ValueError("expected an object")
                except ValueError as error:
                    raise ValueError(f"{path}:{line_num}: {error}") from error
                result.append(row)
    return result


def ratio(numerator, denominator):
    return {"numerator": numerator, "denominator": denominator,
            "share": numerator / denominator if denominator else NA}


def class_map(path):
    entries = read_json(path)
    if not isinstance(entries, dict) or any(v not in CLASSES for v in entries.values()):
        raise ValueError(f"{path}: expected a mapping to a diagnostic class")
    return entries


def arm_identity(epoch, path, result, pins):
    parts = path.relative_to(epoch).parts
    if parts[0] == "arms":
        if len(parts) != 8:
            raise ValueError(f"{path}: not an arm-list run archive")
        _, label, outer_pair, outer_run, pair, arm, run, _ = parts
        if (outer_pair, outer_run) != (pair, run):
            raise ValueError(f"{path}: inconsistent nested pair/run identifiers")
        entries = [e for e in pins.get("armList", []) if e["label"] == label]
        if len(entries) != 1:
            raise ValueError(f"{path}: missing or ambiguous arm-list pin")
        language = entries[0]["arm"]
        actual = (result.get("activeSyntax") or {}).get("arm", result.get("armConfigKey"))
        if actual in ("calor", "csharp") and language != actual:
            raise ValueError(f"{path}: pinned arm language differs from result")
    else:
        pair, arm, run, _ = parts
        label = arm
        language = (result.get("activeSyntax") or {}).get("arm", arm)
        if language not in ("calor", "csharp"):
            language = result.get("armConfigKey", NA)
    if (result["pair"], result["arm"], f"run-{result['run']}") != (pair, arm, run):
        raise ValueError(f"{path}: result identity does not match directory")
    return pair, label, language if language in ("calor", "csharp") else NA


def iteration_metrics(journal, language, mapping, schema, directory):
    data = dict.fromkeys(("firstBuildPassed", "failedIterations", "codeIterations",
                          "calor0006Hits", "fixEntries"), NA)
    if journal is None:
        return data
    versions = {r["schema"] for r in journal}
    if not versions <= {"loop-telemetry/2", "loop-telemetry/3", "loop-telemetry/4"} or len(versions) > 1:
        raise ValueError(f"unsupported or mixed schemas in one journal: {versions}")
    version = next(iter(versions), schema)
    edited = [r for r in journal if r["edited"]]
    first_observation = {}
    for row in journal:
        first_observation.setdefault(row["src_tree_hash"], row)
    data["firstBuildPassed"] = bool(edited and edited[0]["exit"] == 0)
    failures, hits, fixes = [], Counter(), Counter(total=0, hasFix=0, safe=0, safetyUnknown=0)
    unknown, complete_codes, complete_compiler = set(), version in ENRICHED, True
    calor_hits = 0
    for i, row in enumerate(edited, 1):
        enriched = version in ENRICHED
        compiler = row.get("diagnostics")
        compiler_ok = (language == "csharp" or (language == "calor" and isinstance(compiler, list)
                       and row.get("envelope_valid") is True and not row.get("diagnostics_truncated")))
        if enriched:
            build = row["build_diagnostics"]
            compiler = row["diagnostics"]
        else:
            build = []
        complete = compiler_ok and enriched and not row["build_diagnostics_truncated"]
        complete_compiler &= compiler_ok
        complete_codes &= complete
        entries = (compiler or []) + build
        codes = {entry["code"] for entry in entries}
        hits.update(codes)
        calor_hits += "Calor0006" in codes
        unknown.update(codes - mapping.keys())
        if enriched:
            for entry in compiler:
                has_fix, safe = entry["hasFix"], entry["isSafeToApply"]
                # v0.29 fixes carry no safety flag: null means unknown, never unsafe.
                if (not isinstance(has_fix, bool) or not (safe is None or isinstance(safe, bool))
                        or (safe is not False and not has_fix)):
                    raise ValueError(f"{directory}: invalid hasFix/isSafeToApply {has_fix!r}/{safe!r}")
                fixes.update(total=1, hasFix=int(has_fix), safe=int(safe is True), safetyUnknown=int(safe is None))
        if row["heldout_fail"] > 0:
            errors = {e["code"] for e in entries if e.get("severity") == "error"}
            classes = sorted({mapping.get(code, "unclassified") for code in errors})
            if not classes and complete:
                # A non-diagnostic failure (e.g. killed build) is not evidence
                # of a logic defect. Prefer the actual silent rebuild log.
                snapshot = row["src_tree_hash"]
                if not re.fullmatch(r"[a-zA-Z0-9_-]+", snapshot):
                    raise ValueError(f"{directory}: invalid source snapshot key")
                log = directory / "build-logs" / (snapshot + ".txt")
                built = row["heldout_pass"] > 0
                if first_observation[snapshot] is row:
                    built = (bool(re.search(r"(?m)^\s*Build succeeded\.\s*$", log.read_text(encoding="utf-8-sig")))
                             if log.is_file() else built or row["cmd"] == "build" and row["exit"] == 0)
                classes = ["logic"] if built else NA
            failure = {"iteration": i, "codes": sorted(errors), "classes": classes if complete else NA}
            if not complete:
                failure["observedClasses"] = classes
            failures.append(failure)
    data.update(failedIterations=failures, codeIterations=dict(sorted(hits.items())) if complete_codes else NA,
                calor0006Hits=calor_hits if complete_compiler and language == "calor" else NA,
                fixEntries=dict(fixes) if version in ENRICHED and complete_compiler and language == "calor" else NA,
                unclassifiedCodes=sorted(unknown))
    return data


def example_uses(events, bank_ids):
    """calor_help results carrying a bank program, plus reads of the starter file."""
    calls, results = [], {}
    for event in events or []:
        for block in (event.get("message") or {}).get("content") or []:
            if not isinstance(block, dict):
                continue
            if block.get("type") == "tool_use":
                calls.append((block.get("id"), block.get("name", ""), block.get("input") or {}))
            elif block.get("type") == "tool_result":
                content = block.get("content")
                if isinstance(content, list):
                    content = "".join(part.get("text", "") for part in content if isinstance(part, dict))
                results[block.get("tool_use_id")] = content if isinstance(content, str) else ""
    if not calls:
        return NA
    uses = 0
    for use_id, name, args in calls:
        if name.rsplit("__", 1)[-1] == "calor_help":
            text = results.get(use_id, "")
            ids = set(re.findall(r'"(?:programId|id)"\s*:\s*"([A-Za-z0-9_]+)"', text))
            uses += bool(ids & bank_ids) and '"calor"' in text
        elif name == "Read":
            uses += args.get("file_path", "").replace("\\", "/").rsplit("/", 1)[-1] == STARTER_FILE
    return uses


def bank_program_ids():
    if not EXAMPLE_BANK.is_file():
        return set()
    return {entry["id"] for entry in read_json(EXAMPLE_BANK)["entries"]}


def run_metrics(path, result, language, mapping, escape_map, schema, rubric, attribution=False, compiler=None):
    run = path.parent
    journal = records(run / "journal.jsonl")
    if journal is not None and any((r["pair"], r["arm"], r["run"]) !=
                                   (result["pair"], result["arm"], result["run"]) for r in journal):
        raise ValueError(f"{run}: journal identity does not match result")
    data = iteration_metrics(journal, language, mapping, schema, run)
    init_path = run / "initialization.json"
    initialized = bool(read_json(init_path) if init_path.is_file() else result.get("initialization"))
    events = records(run / "transcript.jsonl")
    data.update(trace_metrics(events, records(run / "agent-builds.jsonl"),
                              journal, language, initialized, {} if attribution else rubric))
    data["exampleUses"] = example_uses(events, bank_program_ids())
    if attribution:
        data["habitEvents"], data["habitAttribution"] = classify_run(events, journal, run, list(rubric), language,
                                                                     compiler)
    final = result.get("heldoutFinal") or {}
    names = final.get("failedTests")
    # A non-building source state has no named held-out outcomes. Do not
    # reconstruct names (or zero escapes) from the aggregate escapedBugs.
    escapes = NA
    if final.get("source") == "log" and isinstance(names, list) and result.get("finalBuild", {}).get("ok") is True:
        if len(names) == result.get("escapedBugs", len(names)):
            escapes = [{"test": name, "class": escape_map.get(name, "unclassified") if escape_map is not None else "logic"}
                       for name in names]
    data.update(pair=result["pair"], run=result["run"], nullAgent=result.get("nullAgent"), escapedDefects=escapes,
                firstTryGreen=result["iterationsToGreen"] == 1 if result.get("iterationsToGreen") is not None else NA)
    return data


def summarize(runs):
    def run_rate(field):
        values = [r[field] for r in runs]
        return NA if NA in values else ratio(sum(values), len(values))

    codes = [r["codeIterations"] for r in runs]
    repeats = NA
    if runs and NA not in codes:
        repeats = {}
        for code in sorted(set().union(*codes)):
            counts = [c[code] for c in codes if code in c]
            repeats[code] = {**ratio(sum(n >= 2 for n in counts), len(counts)),
                             "meanIterations": sum(counts) / len(counts)}
    fixes = [r["fixEntries"] for r in runs]
    coverage = NA
    if runs and NA not in fixes:
        total = sum(v["total"] for v in fixes)
        coverage = {k: ratio(sum(v[k] for v in fixes), total) for k in ("hasFix", "safe", "safetyUnknown")}
        if coverage["safetyUnknown"]["numerator"]:
            coverage["safe"] = NA
    unmapped = sorted({c for r in runs for c in r.get("unclassifiedCodes", [])})
    complete = bool(runs) and NA not in codes
    return {"validRuns": len(runs), "firstBuildPassRate": run_rate("firstBuildPassed"),
            "firstTryGreenRate": run_rate("firstTryGreen"), "repeatRate": repeats,
            "fixCoverage": coverage, "generatedDeadEndRate": run_rate("generatedDeadEnd"),
            "wastedGeneratedRate": run_rate("wastedGenerated"),
            "exampleUsesPerRun": (NA if not runs or any(r["exampleUses"] == NA for r in runs)
                                  else sum(r["exampleUses"] for r in runs) / len(runs)),
            "generatedWriteAttemptRate": (NA if any(r["generatedWriteAttempts"] == NA for r in runs)
                                          else ratio(sum(r["generatedWriteAttempts"] > 0 for r in runs), len(runs))),
            "unclassifiedCodes": unmapped if unmapped or complete else NA, "diagnosticCodesComplete": complete}


def policies(path, pins):
    if path is None:
        return None
    registration = read_json(path)
    if registration["schema"] == "calor-eval-fixture/1":
        if pins.get("mode") != "synthetic":
            raise ValueError("fixture thresholds may only be used on synthetic archives")
    elif registration["schema"] == "calor-eval-registration/1":
        decision = registration["decision"]
        if decision["inForce"] is False or decision.get("selectedOption") == "D":
            return None
        if (decision["inForce"] is not True or not decision.get("maintainerSignature")
                or not registration["governingEntry"].get("entry") or decision.get("selectedOption") not in ("A", "B", "C")):
            raise ValueError("in-force registration lacks its decision, signature or governing entry")
    else:
        raise ValueError("unrecognized evaluation registration")
    items = registration["items"]
    if "attributionContract" in items["9"]:
        contract = items["9"]["attributionContract"]
        if not contract_supported(contract, items["9"].get("rubric")):
            raise ValueError("unsupported item 9 attributionContract: edit text and error codes "
                             "do not establish the diagnostic's location in the changed source")
        # Supported does not mean active: review and verification flags gate readings.
        items["9"]["_attribution"] = gate(contract, registration.get("activationRequirements"),
                                          items["9"].get("controls"))
    for item in ("8", "9"):
        if not isinstance(items[item].get("armLabel"), str) or not items[item]["armLabel"]:
            raise ValueError(f"item {item} needs the exact registered armLabel")
    if set(items["9"]["rubric"]) != set(items["9"]["forms"]):
        raise ValueError("registered forms differ from the habit rubric")
    for form, spelling in items["9"]["rubric"].items():
        if (not isinstance(spelling["codes"], list) or not spelling["codes"]
                or not all(isinstance(code, str) for code in spelling["codes"])):
            raise ValueError(f"{form}: missing rubric diagnostic codes")
        for field in ("referencePattern", "editPattern"):
            try:
                re.compile(spelling[field])
            except re.error as error:
                raise ValueError(f"{form}.{field}: {error}") from error
    bounds = items["8"]["outcomes"]
    for values, names in ((bounds["notMeasurable"], ("minStaticOpportunities", "minValidRunsOnPairsWithOpportunity")),
                          (bounds["aboveThreshold"], ("minDistinctRuns",)), (bounds["belowThreshold"], ("minRuns", "maxRunsWithEvents")),
                          (items["9"], ("notMeasurableBelowRuns",)), (items["9"]["admissible"], ("minRuns", "minPairs"))):
        if any(type(values[k]) is not int or values[k] < 0 for k in names):
            raise ValueError("registered opportunity/run/pair bounds must be nonnegative integers")
    for values in (bounds["aboveThreshold"], items["9"]["admissible"]):
        if type(values["minRunShare"]) not in (int, float) or not 0 <= values["minRunShare"] <= 1:
            raise ValueError("registered run shares must be in [0,1]")
    return items


def class_event(run, cls):
    failed, escaped = run["failedIterations"], run["escapedDefects"]
    if ((escaped != NA and any(e["class"] == cls for e in escaped))
            or (failed != NA and any(cls in f.get("observedClasses", []) or
                                     (f["classes"] != NA and cls in f["classes"]) for f in failed))):
        return True
    if failed == NA or escaped == NA or any(f["classes"] == NA for f in failed):
        return NA
    return False


def readings(runs, label, groups, reference, items):
    outcomes = dict.fromkeys(CLASSES, NO_THRESHOLD)
    habits = NO_THRESHOLD
    if items is None:
        return outcomes, habits
    rule, habit = items["8"], items["9"]
    # Invalid slots never enter runs. A null/reference solution is not an
    # agent observation, even if its hidden tests pass.
    evaluable = [r for r in runs if r["nullAgent"] is False]
    if label == rule["armLabel"]:
        limits = rule["outcomes"]
        for cls in rule["classes"]:
            if cls not in CLASSES:
                raise ValueError(f"unrecognized registered class {cls!r}")
            if any(not group["referenceMatched"] or cls not in reference[p]["calor"]["opportunities"]
                   for p, group in groups.items()):
                outcomes[cls] = NA
                continue
            counts = {p: reference[p]["calor"]["opportunities"][cls] for p in groups}
            eligible = [r for r in evaluable if counts[r["pair"]] > 0]
            events = [class_event(r, cls) for r in eligible]
            n, sites, hits = len(events), sum(counts.values()), events.count(True)
            minimum, above, below = (limits[k] for k in ("notMeasurable", "aboveThreshold", "belowThreshold"))
            if not n or sites < minimum["minStaticOpportunities"] or n < minimum["minValidRunsOnPairsWithOpportunity"]:
                outcome = "not measurable"
            elif NA in events:
                outcome = NA
            elif hits >= above["minDistinctRuns"] and hits / n >= above["minRunShare"]:
                outcome = "above threshold"
            elif n >= below["minRuns"] and hits <= below["maxRunsWithEvents"]:
                outcome = "below threshold"
            else:
                outcome = "held"
            outcomes[cls] = {"outcome": outcome, "staticOpportunities": sites, "eligibleRuns": n,
                             "eventRuns": hits if NA not in events else NA}
    if label == habit["armLabel"]:
        habits = {}
        for form in habit["forms"]:
            if any(not group["referenceMatched"] for group in groups.values()):
                habits[form] = NA
                continue
            eligible = [r for r in evaluable if form in reference[r["pair"]]["calor"]["forms"]]
            attribution = habit.get("_attribution")
            if attribution is not None and not attribution["active"]:
                habits[form] = {"outcome": NA, "reason": attribution["reason"], "eligibleRuns": len(eligible),
                                "eligiblePairs": len({r["pair"] for r in eligible})}
                continue
            events = [r["habitEvents"].get(form, NA) if isinstance(r["habitEvents"], dict) else NA for r in eligible]
            hits, n = events.count(True), len(events)
            pairs_hit = {r["pair"] for r, event in zip(eligible, events) if event is True}
            a = habit["admissible"]
            if n < habit["notMeasurableBelowRuns"] or not n:
                outcome = "not measurable"
            elif NA in events:
                outcome = NA
            elif hits >= a["minRuns"] and hits/n >= a["minRunShare"] and len(pairs_hit) >= a["minPairs"]:
                outcome = "admissible"
            else:
                outcome = "not admissible"
            habits[form] = {"outcome": outcome, "eligibleRuns": n, "eligiblePairs": len({r["pair"] for r in eligible}),
                            "eventRuns": hits if NA not in events else NA, "eventPairs": len(pairs_hit) if NA not in events else NA}
            if attribution is not None:
                habits[form].update(trueRuns=hits, falseRuns=events.count(False), unclassifiedRuns=events.count(NA))
    return outcomes, habits


def report(epoch, thresholds=None, habit_compiler=None, unknown_root=None):
    mapping = class_map(HERE / "diagnostic-classes.json")
    if any(not re.fullmatch(r"[A-Z][A-Za-z]*\d{3,5}", code) for code in mapping):
        raise ValueError("invalid code in diagnostic class table")
    pins = read_json(epoch / "pins.json") if (epoch / "pins.json").is_file() else {}
    items = policies(thresholds, pins)
    rubric = items["9"]["rubric"] if items else {}
    attribution = bool(items) and "attributionContract" in items["9"]
    refs = inventory(epoch, rubric, read_json, structural=attribution)
    paths = sorted([*epoch.glob("*/*/run-*/result.json"),
                    *epoch.glob("arms/*/*/run-*/*/*/run-*/result.json")])
    if not paths:
        raise ValueError(f"{epoch}: no raw run results (a rollup alone is not an archive)")
    arms, by_arm = {}, defaultdict(list)
    invalid, seen = [], set()
    unknown = defaultdict(lambda: defaultdict(list))
    for path in paths:
        result = read_json(path)
        pair, label, language = arm_identity(epoch, path, result, pins)
        slot = (label, pair, result["run"])
        if slot in seen:
            raise ValueError(f"{path}: duplicate evaluation slot {slot}")
        seen.add(slot)
        if result["invalid"]:
            invalid.append({"pair": pair, "arm": label, "run": result["run"]})
            continue
        arm = arms.setdefault(label, {"language": language, "pairs": {}})
        if language != arm["language"]:
            raise ValueError(f"{label}: one label identifies two languages")
        group = arm["pairs"].setdefault(pair, {"runs": [], "referenceMatched": True})
        ref = refs.get(pair, {}).get(language)
        archived_hashes = (result.get("activeSyntax") or {}).get("referenceSha256")
        if ref and archived_hashes is not None and ref["fileHashes"] != archived_hashes:
            raise ValueError(f"{path}: archived reference hash mismatch")
        group["referenceMatched"] &= bool(ref and (archived_hashes or (epoch / "reference-audit.json").is_file()))
        map_path = epoch / "test-classes" / (pair + ".json")
        escape_map = class_map(map_path) if map_path.is_file() else None
        metrics = run_metrics(path, result, language, mapping, escape_map, pins.get("telemetrySchema"), rubric,
                              attribution, habit_compiler)
        if unknown_root is not None and language == "calor":
            measured = eval_unknown.measure_run(path.parent / "final-src", unknown_root)
            unknown[label][pair].append((result["run"], measured))
            metrics["unknownEffects"] = eval_unknown.summarize([(result["run"], measured)])
        group["runs"].append(metrics)
        by_arm[label].append(metrics)
    for label, arm in arms.items():
        arm["summary"] = summarize(by_arm[label])
        if items and label in (items["8"]["armLabel"], items["9"]["armLabel"]) and arm["language"] != "calor":
            raise ValueError(f"{label}: class/habit thresholds require a Calor arm")
        arm["classOutcomes"], arm["habitOutcomes"] = readings(by_arm[label], label, arm["pairs"], refs, items)
        for pair, group in arm["pairs"].items():
            group["summary"] = summarize(group["runs"])
            matched = group["referenceMatched"]
            group["opportunities"] = refs[pair][arm["language"]]["opportunities"] if matched else NA
    described = {"epoch": epoch.name, "mode": pins.get("mode", NA), "arms": arms, "invalidRuns": invalid,
                 "referenceInventory": {p: {lang: info["opportunities"] for lang, info in data.items()}
                                        for p, data in refs.items()}}
    if unknown_root is not None:
        described["unknownEffects"] = {
            label: {"summary": eval_unknown.summarize([run for runs in pairs.values() for run in runs]),
                    "pairs": {pair: eval_unknown.summarize(runs) for pair, runs in sorted(pairs.items())}}
            for label, pairs in sorted(unknown.items())}
    return described


def markdown(report_data):
    if report_data["invalidRuns"]:
        yield "## Invalid slots (excluded)"
        yield "| Arm | Pair | Run |"
        yield "|---|---|---:|"
        for slot in report_data["invalidRuns"]:
            yield "| {} | {} | {} |".format(*(str(slot[k]).replace("|", "&#124;") for k in ("arm", "pair", "run")))
        yield ""
    for label, arm in report_data["arms"].items():
        yield f"## {label}"
        yield "| Arm metric | Value |"
        yield "|---|---|"
        for key, value in {**arm["summary"], "classOutcomes": arm["classOutcomes"], "habitOutcomes": arm["habitOutcomes"]}.items():
            yield f"| {LABELS.get(key, key)} | {json.dumps(value, ensure_ascii=False).replace('|', '&#124;')} |"
        for pair, group in arm["pairs"].items():
            yield f"### {label} / {pair}"
            yield "| Metric | Value |"
            yield "|---|---|"
            fields = {**group["summary"], "opportunities": group["opportunities"]}
            for run in group["runs"]:
                for key in ("failedIterations", "escapedDefects", "turnsBeforeFirstBuild", "removedFormAttempts",
                            "generatedWriteAttempts", "wastedGenerated", "exampleUses", "calor0006Hits", "attemptedTestWrites", "blockedTestWrites"):
                    fields[f"run {run['run']} {key}"] = run[key]
            for key, value in fields.items():
                yield f"| {LABELS.get(key, key)} | {json.dumps(value, ensure_ascii=False).replace('|', '&#124;')} |"
            yield ""
    if "unknownEffects" in report_data:
        yield from eval_unknown.markdown(report_data["unknownEffects"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("epoch", type=Path)
    parser.add_argument("--thresholds", type=Path, help="explicit registration; unsigned drafts have no active readings")
    parser.add_argument("--habit-compiler", type=Path,
                        help="the pinned calor.dll that verifies item-9 var repairs; checks archived under a "
                             "different hash, or without this option, never count var")
    parser.add_argument("--unknown-effects-root", type=Path,
                        help="repository root whose Release Calor.Tasks measures each Calor run's final-src/ "
                             "with the unknown-effect recorder (#1802); builds, never runs tests")
    args = parser.parse_args()
    try:
        compiler = PinnedCompiler(args.habit_compiler) if args.habit_compiler else None
        data = report(args.epoch, args.thresholds, compiler, args.unknown_effects_root)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        parser.exit(1, f"invalid evaluation archive: {error}\n")
    print(json.dumps(data, indent=2, allow_nan=False))
    print("\n".join(markdown(data)), file=sys.stderr)


if __name__ == "__main__":
    main()
