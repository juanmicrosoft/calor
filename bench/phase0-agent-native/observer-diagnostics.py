#!/usr/bin/env python3
"""Project a compiler envelope or silent MSBuild log into loop-telemetry/3 fields."""
import argparse
import json
import re
import sys

LIMIT = 50
BUILD_DIAGNOSTIC = re.compile(
    r"^\s*(?:\d+>\s*)?(?:(?P<origin>.*?)\s*:\s+)?"
    r"(?:(?P<subcategory>[\w .-]+?)\s+)?(?P<severity>error|warning)\s+"
    r"(?P<code>[^\s:]+)\s*:\s*(?P<message>.*)$", re.IGNORECASE)
LOCATION = re.compile(r"\(\d+(?:\s*[,-]\s*\d+)*\)$")


def envelope(stream):
    invalid = {"envelope_valid": False, "diagnostics": [], "diagnostics_truncated": False}
    try:
        doc = json.load(stream)
    except ValueError:
        return invalid
    if not isinstance(doc, dict) or not doc.get("version") or not isinstance(doc.get("diagnostics"), list):
        return invalid

    projected = []
    for diagnostic in doc["diagnostics"]:
        if not isinstance(diagnostic, dict):
            return invalid
        code = diagnostic.get("code")
        severity = diagnostic.get("severity")
        fix = diagnostic.get("fix")
        identity = diagnostic.get("declarationId")
        if (not isinstance(code, str) or not re.fullmatch(r"[A-Z][A-Za-z]*[0-9]{3,5}", code)
                or severity not in ("error", "warning", "info")
                or (fix is not None and (not isinstance(fix, dict) or not isinstance(fix.get("isSafeToApply"), bool)))
                or (identity is not None and (not isinstance(identity, str) or not identity))):
            return invalid
        if len(projected) < LIMIT:
            entry = {"code": code, "severity": severity, "hasFix": fix is not None,
                     "isSafeToApply": fix["isSafeToApply"] if fix is not None else False}
            if identity is not None:
                entry["declarationId"] = identity
            projected.append(entry)
    return {"envelope_valid": True, "diagnostics": projected, "diagnostics_truncated": len(doc["diagnostics"]) > LIMIT}


def build_log(stream):
    entries, seen = [], set()
    for line in stream:
        match = BUILD_DIAGNOSTIC.fullmatch(line.strip())
        if not match or re.fullmatch(r"Calor\d+", match["code"], re.IGNORECASE):
            continue
        # MSBuild repeats its diagnostics in the summary. Two sites with the
        # same projected code/severity/generated values are still distinct.
        key = match.groups()
        if key in seen:
            continue
        if len(entries) == LIMIT:
            return {"build_diagnostics": entries, "build_diagnostics_truncated": True}
        seen.add(key)
        path = LOCATION.sub("", (match["origin"] or "").strip())
        entries.append({"code": match["code"], "severity": match["severity"].lower(),
                        "generated": path.lower().endswith(".g.cs")})
    return {"build_diagnostics": entries, "build_diagnostics_truncated": False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("format", choices=("envelope", "build-log"))
    parser.add_argument("path")
    args = parser.parse_args()
    try:
        with open(args.path, encoding="utf-8-sig") as stream:
            result = envelope(stream) if args.format == "envelope" else build_log(stream)
    except (OSError, UnicodeError) as error:
        parser.exit(1, f"{args.path}: {error}\n")
    json.dump(result, sys.stdout)
    print()


if __name__ == "__main__":
    main()
