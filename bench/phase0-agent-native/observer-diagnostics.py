#!/usr/bin/env python3
"""Project a compiler envelope or silent MSBuild log into loop-telemetry/4 fields.

loop-telemetry/4 (#1815) adds a location to every `diagnostics` and
`build_diagnostics` entry: `file` (relative to the compiled source root, or
the bare file name outside it), `line`, and `function`, the enclosing Calor
`func` or C# method, resolved at capture time from that line of the exact
source copy that was compiled. Each is null when the diagnostic carries no
location or the line has no enclosing function.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

LIMIT = 50
SNAPSHOT_SCHEMA = "source-snapshot/1"
BUILD_DIAGNOSTIC = re.compile(
    r"^\s*(?:\d+>\s*)?(?:(?P<origin>.*?)\s*:\s+)?"
    r"(?:(?P<subcategory>[\w .-]+?)\s+)?(?P<severity>error|warning)\s+"
    r"(?P<code>[^\s:]+)\s*:\s*(?P<message>.*)$", re.IGNORECASE)
LOCATION = re.compile(r"\(\d+(?:\s*[,-]\s*\d+)*\)$")
LINE = re.compile(r"\((?P<line>\d+)(?:\s*[,-]\s*\d+)*\)$")
CALOR_FUNCTION = re.compile(r"^(?P<indent>[ \t]*)func\s+(?P<name>[A-Za-z_][A-Za-z0-9_]*)\b")
CS_MEMBER = re.compile(r"^(?P<indent>[ \t]*)(?:[\w<>\[\],.?]+[ \t]+)+(?P<name>[A-Za-z_][A-Za-z0-9_]*)"
                       r"[ \t]*(?:<[^>()]*>)?[ \t]*\(")
CS_NOT_MEMBER = {"if", "else", "while", "for", "foreach", "switch", "catch", "using", "return",
                 "lock", "fixed", "new", "throw", "await", "yield", "case", "do", "when", "in",
                 "is", "as", "nameof", "typeof", "sizeof", "default", "checked", "unchecked"}


def _indent(text):
    return len(text) - len(text.lstrip(" \t"))


def _cs_member(text):
    stripped = text.strip()
    match = CS_MEMBER.match(text)
    if not match or stripped.split()[0] in CS_NOT_MEMBER:
        return None
    head = text[:match.end()]
    if "=" in head or (stripped.endswith(";") and "=>" not in stripped):
        return None
    return match


def enclosing_function(path, line):
    """Name of the Calor func or C# method that encloses 1-based `line`, else None."""
    try:
        lines = Path(path).read_text(encoding="utf-8-sig").splitlines()
    except (OSError, UnicodeError):
        return None
    if not isinstance(line, int) or not 1 <= line <= len(lines):
        return None
    calor = str(path).endswith(".calr")
    limit = _indent(lines[line - 1])
    if lines[line - 1].strip() in ("{", "}", "};"):
        limit += 1  # a body brace sits at its member's own indent
    for index in range(line - 1, -1, -1):
        text = lines[index]
        match = CALOR_FUNCTION.match(text) if calor else _cs_member(text)
        if match and (index == line - 1 or _indent(text) < limit):
            return match.group("name")
    return None


def locate(file, line, root=None):
    """The loop-telemetry/4 location fields for one diagnostic site."""
    if not isinstance(line, int) or isinstance(line, bool) or line < 1:
        line = None
    if not isinstance(file, str) or not file:
        return {"file": None, "line": line, "function": None}
    path = Path(file)
    if root is not None and not path.is_absolute():
        path = Path(root) / path
    name = file.replace("\\", "/").rsplit("/", 1)[-1]
    if root is not None:
        try:
            name = Path(os.path.realpath(path)).relative_to(os.path.realpath(root)).as_posix()
        except ValueError:
            pass
    return {"file": name, "line": line,
            "function": enclosing_function(path, line) if line is not None else None}


def envelope(stream, root=None):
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
        # v0.29's fix object has no isSafeToApply flag: its absence is unknown
        # (null), not unsafe. A present flag must still be a boolean.
        if (not isinstance(code, str) or not re.fullmatch(r"[A-Z][A-Za-z]*[0-9]{3,5}", code)
                or severity not in ("error", "warning", "info")
                or (fix is not None and (not isinstance(fix, dict)
                                         or ("isSafeToApply" in fix and not isinstance(fix["isSafeToApply"], bool))))
                or (identity is not None and (not isinstance(identity, str) or not identity))):
            return invalid
        if len(projected) < LIMIT:
            location = diagnostic.get("location") if isinstance(diagnostic.get("location"), dict) else {}
            entry = {"code": code, "severity": severity, "hasFix": fix is not None,
                     "isSafeToApply": fix.get("isSafeToApply") if fix is not None else False,
                     **locate(location.get("file"), location.get("line"), root)}
            if identity is not None:
                entry["declarationId"] = identity
            projected.append(entry)
    return {"envelope_valid": True, "diagnostics": projected, "diagnostics_truncated": len(doc["diagnostics"]) > LIMIT}


def build_log(stream, root=None):
    entries, seen = [], set()
    for line in stream:
        match = BUILD_DIAGNOSTIC.fullmatch(line.strip())
        if not match or re.fullmatch(r"Calor\d+", match["code"], re.IGNORECASE):
            continue
        # MSBuild repeats its diagnostics in the summary. Two sites with the
        # same projected values are still distinct.
        key = match.groups()
        if key in seen:
            continue
        if len(entries) == LIMIT:
            return {"build_diagnostics": entries, "build_diagnostics_truncated": True}
        seen.add(key)
        origin = (match["origin"] or "").strip()
        site = LINE.search(origin)
        path = LOCATION.sub("", origin).lower()
        entries.append({"code": match["code"], "severity": match["severity"].lower(),
                        "generated": path.endswith(".g.cs"), "originKind": origin_kind(path),
                        **locate(LOCATION.sub("", origin) or None,
                                 int(site["line"]) if site else None, root)})
    return {"build_diagnostics": entries, "build_diagnostics_truncated": False}


def origin_kind(path):
    # Generated C# carries #line directives, so csc reports diagnostics in
    # mapped code against the .calr source; only unmapped lines name .g.cs.
    for suffix, kind in ((".calr", "calr"), (".g.cs", "g.cs"), (".cs", "cs")):
        if path.endswith(suffix):
            return kind
    return "other"


def sources(directory):
    for root, dirs, files in os.walk(directory):
        dirs[:] = sorted(d for d in dirs if d not in ("bin", "obj", ".calor") and not (Path(root) / d).is_symlink())
        for name in sorted(files):
            path = Path(root) / name
            if name.endswith(".calr") and not path.is_symlink():
                yield path.relative_to(directory)


def write_snapshot(output, name, files, extra):
    """Archive exact .calr bytes as content-addressed blobs plus one manifest.

    Habit attribution (eval_habit.py) rebuilds before/after source from these
    manifests; an absent or partial manifest makes attribution unknown, never
    zero. Manifests are write-once: a later observation of the same tree hash
    must not replace the source that produced the archived envelope.
    """
    manifest = output / "source-snapshots" / (name + ".json")
    if manifest.exists():
        return
    blobs = output / "sources"
    blobs.mkdir(exist_ok=True)
    digests = {}
    for rel, path in sorted(files.items(), key=lambda item: item[0].as_posix()):
        data = path.read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        blob = blobs / digest
        if not blob.exists():
            partial = blobs / (".tmp-" + digest)
            partial.write_bytes(data)
            partial.replace(blob)
        digests[rel.as_posix()] = digest
    manifest.parent.mkdir(exist_ok=True)
    partial = manifest.with_name(".tmp-" + manifest.name)
    partial.write_text(json.dumps({"schema": SNAPSHOT_SCHEMA, **extra, "files": digests}, sort_keys=True) + "\n",
                       encoding="utf-8")
    partial.replace(manifest)


def snapshot_baseline(args):
    files = {rel: args.source / rel for rel in sources(args.source)}
    write_snapshot(args.output, "baseline", files, {"root": None, "realRoot": None, "envelopeSha256": None,
                                                    "compilerSha256": None, "compilerOptions": None})
    return {"baseline_files": len(files)}


def observe_calor(args):
    # Both CLI operations use the same persistent, observer-owned source paths.
    # Independent temporary copies can assign different IDs to the same declaration.
    work = args.output / ".envelope-src"
    previous = args.output / ".prev-src"
    work.mkdir(exist_ok=True)
    if not (work / "Directory.Build.props").exists():
        # A run archive can be inside another Calor project. Its sidecar must
        # never enroll our copies, even when the first input is in a subfolder.
        (work / "Directory.Build.props").write_text("<Project />\n", encoding="utf-8")
    if args.assembled:
        assembled = args.source / "obj/ppw-source/Program.calr"
        inputs = {Path("Program.calr"): assembled} if assembled.is_file() else {}
    else:
        inputs = {rel: args.source / rel for rel in sources(args.source)}
    for directory in (work, previous):
        for stale in set(sources(directory)) - inputs.keys():
            (directory / stale).unlink()
    for rel, source in inputs.items():
        (work / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, work / rel)

    dest = args.output / "envelopes" / (args.snapshot + ".json")
    dest.parent.mkdir(exist_ok=True)
    cli = [args.dotnet, args.compiler]
    current = args.output / ".last-envelope.json"
    # eval_habit.py recompiles native repairs with exactly these options, and
    # only under a compiler whose bytes match the recorded hash.
    compile_options = ["--enforce-effects", "--contract-mode", "debug"]
    if args.permissive:
        compile_options.append("--permissive-effects")
    if args.verify:
        compile_options.append("--verify")
    if args.edited or not dest.exists() or not current.exists():
        with current.open("w", encoding="utf-8") as raw, (args.output / ".envelope.err").open("w") as err:
            if inputs:
                options = [opt for rel in inputs for opt in ("--input", str(work / rel))]
                options += ["--enforce-effects", "--contract-mode", "debug", "--no-telemetry", "--format", "json"]
                options += compile_options[3:]
                # A nonzero compiler exit can carry a valid diagnostic envelope.
                subprocess.run([*cli, *options], cwd=work, stdout=raw, stderr=err, check=False)
        if not dest.exists():
            shutil.copyfile(current, dest)
            if not args.assembled:
                # Exactly the inputs that produced this envelope, keyed by the
                # same tree hash; compiler locations name these work paths.
                write_snapshot(args.output, args.snapshot, {rel: work / rel for rel in inputs},
                               {"root": str(work), "realRoot": os.path.realpath(work),
                                "envelopeSha256": hashlib.sha256(dest.read_bytes()).hexdigest(),
                                "compilerSha256": hashlib.sha256(Path(args.compiler).read_bytes()).hexdigest(),
                                "compilerOptions": compile_options})
    with current.open(encoding="utf-8-sig") as raw:
        fields = envelope(raw, work)
    ids = set()
    for rel in inputs:
        cur, prev = work / rel, previous / rel
        if args.edited and not args.assembled and (not prev.is_file() or prev.read_bytes() != cur.read_bytes()):
            index = args.output / ".ids-index.json"
            with (args.output / ".ids-index.log").open("w") as log:
                result = subprocess.run([*cli, "ids", "index", str(cur), "-o", str(index)],
                                        cwd=work, stdout=log, stderr=subprocess.STDOUT, check=False)
            # Invalid syntax can prevent indexing; it cannot provide attribution.
            if result.returncode == 0:
                targets = subprocess.check_output([sys.executable, str(Path(__file__).with_name("telemetry-helpers.py")),
                                                   "edit-targets", str(prev) if prev.exists() else "-", str(cur), str(index)])
                ids.update(json.loads(targets))
        prev.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(cur, prev)
    return {**fields, "edit_target_ids": sorted(ids)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="format", required=True)
    for name in ("envelope", "build-log"):
        command = commands.add_parser(name)
        command.add_argument("path")
        command.add_argument("--source-root", type=Path,
                             help="compiled source root: relative file names and function lookup")
    capture = commands.add_parser("observe-calor")
    capture.add_argument("source", type=Path)
    capture.add_argument("output", type=Path)
    capture.add_argument("snapshot")
    capture.add_argument("dotnet")
    capture.add_argument("compiler")
    for name in ("edited", "assembled", "permissive", "verify"):
        capture.add_argument("--" + name, action="store_true")
    baseline = commands.add_parser("snapshot-baseline")
    baseline.add_argument("source", type=Path)
    baseline.add_argument("output", type=Path)
    args = parser.parse_args()
    try:
        if args.format == "observe-calor":
            if not re.fullmatch(r"[a-f0-9]{40}", args.snapshot):
                parser.error("invalid source tree hash")
            result = observe_calor(args)
        elif args.format == "snapshot-baseline":
            result = snapshot_baseline(args)
        else:
            with open(args.path, encoding="utf-8-sig") as stream:
                result = (envelope if args.format == "envelope" else build_log)(stream, args.source_root)
    except (OSError, UnicodeError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"{args.format}: {error}\n")
    json.dump(result, sys.stdout)
    print()


if __name__ == "__main__":
    main()
