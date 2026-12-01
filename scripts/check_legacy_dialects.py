#!/usr/bin/env python3
"""Check tracked Calor inputs against the legacy-dialect registry (#1763)."""

import json
import os
from pathlib import Path
import subprocess
import sys


REGISTRY = Path("tests/TestData/ActiveSyntax/inputs.json")
CLASSES = {"frozen-evidence", "retained-original", "legacy-arm-input", "pending-1648"}


def has_retired_marker(text: str) -> bool:
    return any(suffix and (suffix[0].isalpha() or suffix[0] == "/")
               for suffix in text.split("§")[1:])


def check(root: Path) -> str:
    names = subprocess.check_output(["git", "ls-files", "-z", "--", "*.calr"], cwd=root)
    tracked = {os.fsdecode(name) for name in names.split(b"\0") if name}
    registry = json.loads((root / REGISTRY).read_text(encoding="utf-8"))
    originals = set(registry["originalPaths"])
    if not tracked or not originals:
        raise ValueError("empty tracked Calor inventory or originalPaths")
    if missing := originals - tracked:
        raise ValueError(f"untracked or missing original: {min(missing)}")

    dialects = {}
    mirrored = 0
    for group in registry["legacyDialects"]:
        by_prefix = "originalPrefix" in group
        selector = "originalPrefix" if by_prefix else "paths"
        if set(group) != {selector, "dialect", "class", "reason"}:
            raise ValueError(f"invalid legacy group keys: {sorted(group)}")
        reason = group["reason"]
        if (group["dialect"] not in {"pre-0.30", "0.30"} or group["class"] not in CLASSES
                or not isinstance(reason, str) or not reason.strip() or len(reason.splitlines()) != 1):
            raise ValueError(f"invalid legacy classification for {group[selector]}")
        if by_prefix:
            prefix = group[selector]
            if not isinstance(prefix, str) or not prefix.endswith("/") or prefix.startswith("/"):
                raise ValueError(f"expected a relative directory prefix: {prefix}")
            paths = [path for path in originals if path.startswith(prefix)]
            mirrored += len(paths)
        else:
            paths = group[selector]
            if not isinstance(paths, list) or not all(isinstance(p, str) for p in paths):
                raise ValueError("expected an explicit list of unmirrored paths")
            if overlap := originals.intersection(paths):
                raise ValueError(f"unmirrored entry has a registered copy: {min(overlap)}")
        if not paths:
            raise ValueError(f"legacy group selects no paths: {group[selector]}")
        for path in paths:
            if path not in tracked:
                raise ValueError(f"untracked or missing legacy path: {path}")
            if path in dialects:
                raise ValueError(f"duplicate legacy classification: {path}")
            dialects[path] = group["dialect"]

    retired = 0
    for path in sorted(tracked):
        marked = has_retired_marker((root / path).read_text(encoding="utf-8-sig"))
        retired += marked
        if marked and path not in dialects:
            raise ValueError(f"unlisted retired marker: {path}")
        if path in dialects and marked != (dialects[path] == "pre-0.30"):
            raise ValueError(f"marker disagrees with {dialects[path]}: {path}")

    return (f"{retired} of {len(tracked)} tracked .calr files contain retired markers; "
            f"{mirrored} classified paths with copies, {len(dialects) - mirrored} without.")


if __name__ == "__main__":
    try:
        print(check(Path(__file__).resolve().parents[1]))
    except (OSError, KeyError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"legacy dialect check failed: {error}")
