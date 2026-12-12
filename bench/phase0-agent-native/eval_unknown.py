"""Unknown-effect share of each Calor run's archived final-src/ (#1802 part 2).

The figures come from the compiler's own recorder (#1984): each final-src/ is copied into a
scratch project rendered from templates/calor-arm/CalorArm.csproj.template against
--unknown-effects-root, and built once with -p:CalorUnknownEffectReport. That build forces
effect checking on with the strict unknown-call policy and writes one record per .calr file.
The build's own exit status does not matter; only the records are read.

run-pair.sh archives .calr and .cs files only, so a .calor-effects.json the agent wrote is
not in final-src/ and the calls it covered are charged unknown here. A run without
final-src/, or whose files the measuring compiler stopped before the effect pass, is listed
as not measurable with its reason; it is never counted as zero.
"""
from collections import Counter
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

SUFFIX = ".unknown-effects.json"
TEMPLATE = Path(__file__).resolve().parent / "templates/calor-arm/CalorArm.csproj.template"
TOP_CALLEES = 20
BUILD_TIMEOUT = 900
NOT_MEASURABLE = "not measurable"


def dotnet_build(project, report_dir):
    command = ["dotnet", "build", str(project), "-nologo", "-v", "q", "-nodeReuse:false",
               "-p:UseSharedCompilation=false", f"-p:CalorUnknownEffectReport={report_dir}"]
    return subprocess.run(command, cwd=project.parent, capture_output=True, text=True,
                          timeout=BUILD_TIMEOUT).returncode


def read_records(report_dir):
    return [json.loads(path.read_text(encoding="utf-8"))
            for path in sorted(Path(report_dir).rglob("*" + SUFFIX))]


def measure_run(final_src, repo_root, build=dotnet_build):
    """Records for one archived final-src/, or a not-measurable reason string."""
    final_src = Path(final_src)
    if not final_src.is_dir():
        return "no final-src/ archived"
    if not any(final_src.rglob("*.calr")):
        return "final-src/ holds no .calr file"
    with tempfile.TemporaryDirectory(prefix="calor-unknown-") as scratch:
        project_dir = Path(scratch) / "src"
        shutil.copytree(final_src, project_dir)
        # Empty imports stop MSBuild from inheriting a Directory.Build.* above the scratch root.
        for name in ("Directory.Build.props", "Directory.Build.targets"):
            (project_dir / name).write_text("<Project />\n", encoding="utf-8")
        project = project_dir / "Src.csproj"
        project.write_text(TEMPLATE.read_text(encoding="utf-8")
                           .replace("__REPO_ROOT__", str(Path(repo_root).resolve()))
                           .replace("__CALOR_PERMISSIVE_EFFECTS__", "false"), encoding="utf-8")
        report_dir = Path(scratch) / "records"
        build(project, report_dir)
        records = read_records(report_dir)
    return records or "the measuring build wrote no unknown-effect record"


def share(part, whole):
    return {"numerator": part, "denominator": whole, "share": part / whole if whole else "not available"}


def summarize(runs):
    """Totals over runs whose value is a record list; other runs are listed by reason."""
    totals, callees, reasons = Counter(), Counter(), []
    measured = 0
    for run_id, value in runs:
        if isinstance(value, str):
            reasons.append({"run": run_id, "reason": value})
            continue
        skipped = [r for r in value if not r["measured"]]
        if skipped:
            # A partly measured run would understate its callables; it is not measurable.
            reasons.append({"run": run_id, "reason": "; ".join(sorted({r["reason"] for r in skipped}))})
            continue
        measured += 1
        for record in value:
            totals["files"] += 1
            for key in ("total", "declares_unknown", "effects_assumed", "body_charged_unknown"):
                totals["callables_" + key] += record["callables"][key]
            totals["sites"] += record["sites"]["total"]
            totals["charged"] += record["sites"]["charged_unknown"]
            callees.update({row["callee"]: row["sites"] for row in record["unknown_callees"]})
    ranked = sorted(callees.items(), key=lambda pair: (-pair[1], pair[0]))
    result = {"runs": len(runs), "measuredRuns": measured, "notMeasurable": reasons}
    if not measured:
        return {**result, "unknownDeclaredShare": NOT_MEASURABLE, "unknownChargedSiteShare": NOT_MEASURABLE}
    return {**result,
            "files": totals["files"],
            "unknownDeclaredShare": share(totals["callables_declares_unknown"], totals["callables_total"]),
            "unknownChargedSiteShare": share(totals["charged"], totals["sites"]),
            "effectsAssumedCallables": totals["callables_effects_assumed"],
            "unknownChargedBodyCallables": totals["callables_body_charged_unknown"],
            "topUnknownCallees": [{"callee": c, "sites": n} for c, n in ranked[:TOP_CALLEES]]}


def cell(value):
    if not isinstance(value, dict):
        return value
    share_text = "n/a" if isinstance(value["share"], str) else f"{value['share']:.1%}"
    return f"{value['numerator']} / {value['denominator']} ({share_text})"


def markdown(arms):
    """arms: {label: {"summary": summary, "pairs": {pair: summary}}} for Calor arms only."""
    yield "## Unknown-effect share of final sources (#1802)"
    yield ("Computed by the compiler's unknown-effect recorder (#1984) from each valid run's "
           "`final-src/`. `final-src/` holds no agent-written `.calor-effects.json` "
           "(run-pair.sh archives .calr and .cs only), so calls such a file covered are charged "
           "unknown here.")
    yield ""
    yield ("| Arm | Pair | Runs measured | Callables declaring `! unknown` | Call sites charged `unknown` "
           "| Effects assumed (Calor0419) | Most frequent unknown callee |")
    yield "|---|---|---:|---:|---:|---:|---|"
    for label, arm in arms.items():
        for pair, summary in [*arm["pairs"].items(), ("all pairs", arm["summary"])]:
            top = summary.get("topUnknownCallees") or []
            yield "| " + " | ".join(str(v).replace("|", "&#124;") for v in (
                label, pair, f"{summary['measuredRuns']} of {summary['runs']}",
                cell(summary["unknownDeclaredShare"]), cell(summary["unknownChargedSiteShare"]),
                summary.get("effectsAssumedCallables", NOT_MEASURABLE),
                f"`{top[0]['callee']}` ({top[0]['sites']})" if top else
                ("none" if summary["measuredRuns"] else NOT_MEASURABLE))) + " |"
    reasons = Counter((label, entry["reason"]) for label, arm in arms.items()
                      for entry in arm["summary"]["notMeasurable"])
    if reasons:
        yield ""
        yield "| Arm | Runs not measurable | Reason |"
        yield "|---|---:|---|"
        for (label, reason), count in sorted(reasons.items()):
            yield f"| {label} | {count} | {reason.replace('|', '&#124;')} |"
    yield ""
