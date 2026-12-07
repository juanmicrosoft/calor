#!/usr/bin/env python3
"""Expected test totals: the base number in eng/test-manifest.json plus per-PR fragments.

A pull request that adds or removes tests used to edit `expectedTotal` and append to the one-line
`note` of its project. Every such pull request touched the same two lines, so two of them could
never merge without one being rebased and re-run. A fragment is one small file per change in
`eng/test-manifest.d/`:

    {"project": "tests/Calor.Compiler.Tests/Calor.Compiler.Tests.csproj",
     "totalDelta": 11,
     "note": "#1234: eleven converter effect-row cases"}

The expected total of a project is its `expectedTotal` plus the `totalDelta` of every fragment
that names it. The check stays exact. Skip counts are not carried by fragments: a change to
`expectedSkipped` still edits the manifest, where it is reviewed on its own.

`python3 scripts/manifest_counts.py --fold` adds the fragments into the manifest and deletes them.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path


FRAGMENT_KEYS = {"project", "totalDelta", "note"}
ALLOWED_NON_FRAGMENTS = {"README.md"}


def fragment_dir(manifest_path: Path) -> Path:
    """eng/test-manifest.json -> eng/test-manifest.d"""
    return manifest_path.with_suffix(".d")


def load_fragments(manifest_path: Path, manifest: dict) -> tuple[list[tuple[Path, dict]], list[str]]:
    """Every fragment beside the manifest, and every reason one of them cannot be used.

    A file that is not a well-formed fragment is an error, never ignored: a misnamed or half-written
    fragment must not silently drop out of the sum.
    """
    directory = fragment_dir(manifest_path)
    if not directory.exists():
        return [], []
    if not directory.is_dir():
        return [], [f"{directory} is not a directory"]
    projects = {item["path"] for item in manifest["projects"]}
    fragments: list[tuple[Path, dict]] = []
    errors: list[str] = []
    for path in sorted(directory.iterdir()):
        if path.name in ALLOWED_NON_FRAGMENTS:
            continue
        if path.is_dir() or path.suffix != ".json":
            errors.append(f"{path}: only *.json fragments and README.md belong in {directory.name}")
            continue
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError) as error:
            errors.append(f"{path}: not valid JSON: {error}")
            continue
        if not isinstance(data, dict) or set(data) != FRAGMENT_KEYS:
            errors.append(f"{path}: a fragment has exactly the keys {sorted(FRAGMENT_KEYS)}")
            continue
        delta = data["totalDelta"]
        if isinstance(delta, bool) or not isinstance(delta, int) or delta == 0:
            errors.append(f"{path}: totalDelta must be a non-zero integer")
            continue
        if not isinstance(data["note"], str) or not data["note"].strip():
            errors.append(f"{path}: note must say what changed")
            continue
        if data["project"] not in projects:
            errors.append(f"{path}: project is not in the test manifest: {data['project']}")
            continue
        fragments.append((path, data))
    return fragments, errors


def effective_totals(manifest_path: Path, manifest: dict | None = None) -> tuple[dict[str, int], list[str]]:
    """Expected total per project path (base plus fragments), and any fragment errors."""
    if manifest is None:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    fragments, errors = load_fragments(manifest_path, manifest)
    totals = {item["path"]: item["expectedTotal"] for item in manifest["projects"]}
    for _, fragment in fragments:
        if isinstance(totals.get(fragment["project"]), int):
            totals[fragment["project"]] += fragment["totalDelta"]
    return totals, errors


def expected_total(manifest_path: Path, project: str, manifest: dict | None = None) -> int:
    """The expected total of one project. Raises ValueError when a fragment is malformed."""
    totals, errors = effective_totals(manifest_path, manifest)
    if errors:
        raise ValueError("; ".join(errors))
    return int(totals[project])


def fold(manifest_path: Path) -> list[str]:
    """Add every fragment into the manifest's expectedTotal and delete the fragment files.

    The manifest is edited in place, one number per project, so the rest of the file keeps its
    bytes. Returns one line per project changed.
    """
    text = manifest_path.read_text(encoding="utf-8")
    manifest = json.loads(text)
    fragments, errors = load_fragments(manifest_path, manifest)
    if errors:
        raise ValueError("; ".join(errors))
    totals, _ = effective_totals(manifest_path, manifest)
    changed: list[str] = []
    for item in manifest["projects"]:
        project, before, after = item["path"], item["expectedTotal"], totals[item["path"]]
        if before == after:
            continue
        pattern = re.compile(
            r'("path":\s*' + re.escape(json.dumps(project)) + r'.*?"expectedTotal":\s*)' + str(before) + r"\b",
            re.DOTALL,
        )
        text, count = pattern.subn(lambda match: match.group(1) + str(after), text, count=1)
        if count != 1:
            raise ValueError(f"could not find expectedTotal {before} for {project} in {manifest_path}")
        changed.append(f"{project}: {before} -> {after}")
    folded = json.loads(text)
    if {item["path"]: item["expectedTotal"] for item in folded["projects"]} != totals:
        raise ValueError("folded manifest does not match the fragment sums; nothing was written")
    for item in folded["projects"]:
        item["expectedTotal"] = next(p["expectedTotal"] for p in manifest["projects"] if p["path"] == item["path"])
    if folded != manifest:
        raise ValueError("fold changed more than expectedTotal; nothing was written")
    manifest_path.write_text(text, encoding="utf-8")
    for path, _ in fragments:
        path.unlink()
    return changed


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--manifest", type=Path, default=Path("eng/test-manifest.json"))
    parser.add_argument("--fold", action="store_true", help="add fragments into the manifest and delete them")
    args = parser.parse_args()
    try:
        if args.fold:
            for line in fold(args.manifest) or ["no fragments to fold"]:
                print(line)
            return 0
        totals, errors = effective_totals(args.manifest)
    except ValueError as error:
        print(f"::error::{error}", file=sys.stderr)
        return 1
    for error in errors:
        print(f"::error::{error}", file=sys.stderr)
    for project, total in totals.items():
        print(f"{total}\t{project}")
    return 1 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
