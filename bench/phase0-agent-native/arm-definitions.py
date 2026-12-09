#!/usr/bin/env python3
"""Arm definitions outside pair.json (#1815 part 1).

An arm definition describes one condition under test without editing the
frozen pairs. `run-pair.sh --arm-config <key>` falls back to it when the
pair's pair.json has no `arms[<key>]` entry.

Layout (root: active-syntax/arms/, or --definitions DIR):

    <key>/arm.json                    the definition (schema below)
    <key>/<project>                   project file written as Src.csproj
    <key>/<side files>                copied beside Src.csproj
    <key>/pairs/<PAIR-DIR>/starter/   per-pair starter   (fixtures "per-pair")
    <key>/pairs/<PAIR-DIR>/reference/ per-pair reference (fixtures "per-pair")
    <key>/pairs/<PAIR-DIR>/overlay.json
        {"seededFunction": "QuoteWithSurcharge",
         "starterState": "build-blocked" | "smoke-fails" | "unmatched",
         "diagnostic": "<code>"       (build-blocked only),
         "exception": "<type name>"   (smoke-fails only)}

arm.json:
    key            equals the directory name; never "calor" or "csharp"
    label          written to results (run-pair.sh's arm label)
    language       "csharp" | "calor": selects the shims and the grader
    fixtures       "per-pair" (pairs/<PAIR-DIR>/ beside arm.json) or
                   "pair" (the pair's own <language>/ and reference/<language>/)
    project        optional; relative path of the project file (csharp only)
    sideFiles      optional; relative paths copied beside Src.csproj
    catchChannels  {"build-proof": [codes], "build-block": [codes],
                    "runtime-guard": [exception type names]}, each optional
    armRepoRoot, calorDll, exemplar
                   optional product binding, passed by the epoch driver as
                   run-pair.sh --arm-repo-root / --calor-dll / --exemplar
    syntax         optional "0.30": the driver passes --syntax 0.30

A definition that takes a starter, a reference or project content from
outside the pair directory (fixtures "per-pair", or a project) is honoured
only under --syntax 0.30, the source-selection option of #1766.

Subcommands (one JSON document on stdout; a refusal is one line on stderr,
exit 3):

    resolve <pair-dir> <key> [--definitions DIR] [--syntax 0.30] [--arm LANG]
    describe <key> [--definitions DIR]
    project-hashes <src-dir> <definition-json>

Python 3.9 compatible; standard library only.
"""

import argparse
import hashlib
import json
import os
import re
import sys
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_ROOT = SCRIPT_DIR / "active-syntax" / "arms"
SYNTAX = "0.30"
LANGUAGES = ("csharp", "calor")
RESERVED_KEYS = ("calor", "csharp")
KEY_RE = re.compile(r"^[a-z0-9][a-z0-9._-]*$")
LABEL_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._+-]*$")
IDENT_RE = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")
CHANNELS = ("build-proof", "build-block", "runtime-guard")
STATES = ("build-blocked", "smoke-fails", "unmatched")
DEFINITION_KEYS = {"key", "label", "language", "fixtures", "project", "sideFiles",
                   "catchChannels", "armRepoRoot", "calorDll", "exemplar", "syntax"}
OVERLAY_KEYS = {"seededFunction", "starterState", "diagnostic", "exception"}


def sha256_file(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def _inside(base, rel, what):
    if not isinstance(rel, str) or not rel or os.path.isabs(rel):
        raise ValueError("%s must be a non-empty relative path" % what)
    full = (base / rel).resolve()
    if full != base and base not in full.parents:
        raise ValueError("%s leaves the definition directory: %s" % (what, rel))
    return full


def _regular_file(path, what):
    if path.is_symlink() or not path.is_file():
        raise ValueError("%s must be a regular, non-symlink file: %s" % (what, path))
    return path


def definitions_root(root=None):
    return Path(root).resolve() if root else DEFAULT_ROOT


def load_definition(key, root=None):
    """Read and validate <root>/<key>/arm.json. Returns a normalized dict."""
    if not isinstance(key, str) or not KEY_RE.match(key):
        raise ValueError("arm key %r must match %s" % (key, KEY_RE.pattern))
    if key in RESERVED_KEYS:
        raise ValueError("arm key %r is reserved for the pair's own arms" % key)
    base = definitions_root(root) / key
    path = base / "arm.json"
    if not path.is_file():
        raise ValueError("no arm definition for key %r (looked for %s)" % (key, path))
    _regular_file(path, "arm definition")
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise ValueError("arm definition %s is not valid JSON: %s" % (path, exc))
    if not isinstance(doc, dict):
        raise ValueError("arm definition %s must be a JSON object" % path)
    unknown = sorted(set(doc) - DEFINITION_KEYS)
    if unknown:
        raise ValueError("arm definition %s has unknown keys: %s" % (path, ", ".join(unknown)))
    if doc.get("key") != key:
        raise ValueError("arm definition key %r does not equal its directory %r" % (doc.get("key"), key))
    label = doc.get("label")
    if not isinstance(label, str) or not LABEL_RE.match(label):
        raise ValueError("label must match %s" % LABEL_RE.pattern)
    language = doc.get("language")
    if language not in LANGUAGES:
        raise ValueError("language must be csharp or calor")
    fixtures = doc.get("fixtures")
    if fixtures not in ("per-pair", "pair"):
        raise ValueError('fixtures must be "per-pair" or "pair"')
    base = base.resolve()
    project = None
    if "project" in doc:
        if language != "csharp":
            raise ValueError("project is supported for csharp definitions only "
                             "(a Calor arm renders the product template)")
        project = _regular_file(_inside(base, doc["project"], "project"), "project")
    side_files = []
    raw_sides = doc.get("sideFiles", [])
    if not isinstance(raw_sides, list):
        raise ValueError("sideFiles must be a list")
    if raw_sides and project is None:
        raise ValueError("sideFiles require a project")
    for rel in raw_sides:
        side = _regular_file(_inside(base, rel, "side file"), "side file")
        if side.name == "Src.csproj":
            raise ValueError("a side file must not be named Src.csproj")
        side_files.append(side)
    names = [p.name for p in side_files]
    if len(set(names)) != len(names):
        raise ValueError("side file names must be unique: %s" % names)
    channels = doc.get("catchChannels", {})
    if not isinstance(channels, dict) or set(channels) - set(CHANNELS):
        raise ValueError("catchChannels may only hold %s" % ", ".join(CHANNELS))
    for name, values in channels.items():
        if (not isinstance(values, list)
                or not all(isinstance(v, str) and v and not v.isspace() for v in values)):
            raise ValueError("catchChannels.%s must be a list of non-empty strings" % name)
    binding = {}
    for name in ("armRepoRoot", "calorDll", "exemplar"):
        if name in doc:
            if not isinstance(doc[name], str) or not doc[name]:
                raise ValueError("%s must be a non-empty string" % name)
            binding[name] = doc[name]
    if "syntax" in doc:
        if doc["syntax"] != SYNTAX:
            raise ValueError("syntax accepts only %s" % SYNTAX)
        binding["syntax"] = SYNTAX
    if language == "csharp" and ({"armRepoRoot", "calorDll"} & set(binding)):
        raise ValueError("armRepoRoot and calorDll bind a Calor product; a csharp arm has none")
    outside = fixtures == "per-pair" or project is not None
    return {
        "key": key,
        "label": label,
        "language": language,
        "fixtures": fixtures,
        "definition": str(path.resolve()),
        "definitionDir": str(base),
        "definitionSha256": sha256_file(path),
        "project": str(project) if project else None,
        "projectSha256": sha256_file(project) if project else None,
        "sideFiles": [str(p) for p in side_files],
        "sideFilesSha256": {p.name: sha256_file(p) for p in side_files},
        "catchChannels": {name: list(channels.get(name, [])) for name in CHANNELS},
        "binding": binding,
        "outsidePair": outside,
    }


def load_overlay(definition, pair_name):
    path = Path(definition["definitionDir"]) / "pairs" / pair_name / "overlay.json"
    if not path.exists():
        return None
    _regular_file(path, "overlay")
    try:
        doc = json.loads(path.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise ValueError("overlay %s is not valid JSON: %s" % (path, exc))
    if not isinstance(doc, dict) or set(doc) - OVERLAY_KEYS:
        raise ValueError("overlay %s may only hold %s" % (path, ", ".join(sorted(OVERLAY_KEYS))))
    if not isinstance(doc.get("seededFunction"), str) or not IDENT_RE.match(doc["seededFunction"]):
        raise ValueError("overlay %s: seededFunction must be a function name" % path)
    state = doc.get("starterState")
    if state not in STATES:
        raise ValueError("overlay %s: starterState must be one of %s" % (path, ", ".join(STATES)))
    want = {"build-blocked": "diagnostic", "smoke-fails": "exception"}.get(state)
    for field in ("diagnostic", "exception"):
        if field == want:
            if not isinstance(doc.get(field), str) or not doc[field]:
                raise ValueError("overlay %s: %s requires %s" % (path, state, field))
        elif field in doc:
            raise ValueError("overlay %s: %s is only valid with its own state" % (path, field))
    return dict(doc, file=str(path.resolve()), sha256=sha256_file(path))


def resolve(pair_dir, key, root=None, syntax=None, arm=None):
    """Resolve one pair's inputs under a definition. Refusals raise ValueError."""
    pair_path = Path(pair_dir).resolve()
    pair = json.loads((pair_path / "pair.json").read_text(encoding="utf-8"))
    arms = pair.get("arms") if isinstance(pair, dict) else None
    if isinstance(arms, dict) and key in arms:
        raise ValueError("pair.json already defines arms[%r]; it takes precedence" % key)
    definition = load_definition(key, root)
    if arm is not None and arm != definition["language"]:
        raise ValueError("--arm %s does not match the definition's language %s"
                         % (arm, definition["language"]))
    if syntax not in (None, "", SYNTAX):
        raise ValueError("--syntax accepts only %s" % SYNTAX)
    if definition["outsidePair"] and syntax != SYNTAX:
        raise ValueError("arm %r takes its starter, reference or project from outside the pair "
                         "directory; it is honoured only under --syntax %s" % (key, SYNTAX))
    if definition["binding"].get("syntax") == SYNTAX and syntax != SYNTAX:
        raise ValueError("arm %r declares syntax %s; pass --syntax %s" % (key, SYNTAX, SYNTAX))
    language = definition["language"]
    if definition["fixtures"] == "per-pair":
        base = Path(definition["definitionDir"]) / "pairs" / pair_path.name
        starter, reference = base / "starter", base / "reference"
    else:
        starter = pair_path / language
        reference = pair_path / "reference" / language
    if starter.is_symlink() or not starter.is_dir():
        raise ValueError("starter directory missing for arm %r: %s" % (key, starter))
    if reference.is_symlink() or not reference.is_dir():
        reference = None
    out = dict(definition)
    out.update({
        "pair": pair_path.name,
        "starter": str(starter.resolve()),
        "reference": str(reference.resolve()) if reference else None,
        # run-pair.sh applies "$PAIR_DIR/$REFERENCE_DIR"; `..` resolves physically.
        "referenceRel": os.path.relpath(reference.resolve(), pair_path) if reference else None,
        "overlay": load_overlay(definition, pair_path.name),
    })
    return out


def project_hashes(src_dir, definition):
    """SHA-256 of Src.csproj and each side file as they sit in a workspace."""
    src = Path(src_dir)
    names = ["Src.csproj"] + [Path(p).name for p in definition.get("sideFiles", [])]
    hashes = {}
    for name in names:
        path = src / name
        hashes[name] = sha256_file(path) if path.is_file() and not path.is_symlink() else None
    return hashes


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("resolve")
    p.add_argument("pair_dir"); p.add_argument("key")
    p.add_argument("--definitions"); p.add_argument("--syntax")
    p.add_argument("--arm", choices=LANGUAGES)
    p = sub.add_parser("describe")
    p.add_argument("key"); p.add_argument("--definitions")
    p = sub.add_parser("project-hashes")
    p.add_argument("src_dir"); p.add_argument("definition_json")
    args = parser.parse_args(argv)
    try:
        if args.cmd == "resolve":
            result = resolve(args.pair_dir, args.key, args.definitions, args.syntax, args.arm)
        elif args.cmd == "describe":
            result = load_definition(args.key, args.definitions)
        else:
            result = project_hashes(args.src_dir, json.loads(args.definition_json))
    except (OSError, ValueError) as exc:
        sys.stderr.write("arm definition refused: %s\n" % exc)
        return 3
    json.dump(result, sys.stdout, sort_keys=True)
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
