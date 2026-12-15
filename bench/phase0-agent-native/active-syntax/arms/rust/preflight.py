#!/usr/bin/env python3
"""Preflight of the rust arm type (#1828): exit 3 before any run when cargo or
rustc is missing or differs from the task's rust-toolchain.toml pin. Prints
{"rustc": ..., "cargo": ..., "pin": ...}; run-pair.sh records it in result.json.

Usage: preflight.py --task DIR   (reads DIR/rust/rust-toolchain.toml)
Standard library only.
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path


def pinned_channel(task):
    path = Path(task) / "rust" / "rust-toolchain.toml"
    match = re.search(r'(?m)^channel\s*=\s*"([^"]+)"', path.read_text(encoding="utf-8")) if path.is_file() else None
    if not match:
        raise SystemExit("preflight: no channel pin in %s" % path)
    return match.group(1), path.parent


def version(tool, cwd):
    if not shutil.which(tool):
        return None, "%s is not on PATH" % tool
    run = subprocess.run([tool, "--version"], cwd=cwd, capture_output=True, text=True, timeout=120)
    if run.returncode != 0:
        return None, "%s --version failed: %s" % (tool, (run.stderr or run.stdout).strip()[:300])
    return run.stdout.strip(), None


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("--task", required=True)
    args = parser.parse_args(argv)
    pin, cwd = pinned_channel(args.task)
    found, problems = {"pin": pin}, []
    for tool in ("rustc", "cargo"):
        text, problem = version(tool, cwd)
        found[tool] = text
        if problem:
            problems.append(problem)
        elif not re.match(r"%s %s(\s|$)" % (tool, re.escape(pin)), text):
            problems.append("%s reports %r; the task pins %s" % (tool, text, pin))
    print(json.dumps(found, sort_keys=True))
    for problem in problems:
        print("preflight: " + problem, file=sys.stderr)
    return 3 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
