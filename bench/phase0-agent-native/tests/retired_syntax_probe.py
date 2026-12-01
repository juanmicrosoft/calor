"""Detects a compiler that reports the retired section-marker syntax as removed.

The PP-W task candidates and buildability fixtures are frozen retired-syntax
records (#1648). A 0.30 or later compiler rejects them with Calor0006, so tests
that compile them need a compiler from before the removal.
"""
from pathlib import Path
import subprocess
import tempfile

PROBE = "§M{m001:Probe}\n§/M{m001}\n"
REMOVED = "Legacy section marker"


def removes_retired_syntax(compiler):
    """True only when the compiler itself says the retired marker is removed."""
    with tempfile.TemporaryDirectory() as root:
        source = Path(root) / "probe.calr"
        source.write_text(PROBE, encoding="utf-8")
        result = subprocess.run(
            ["dotnet", str(compiler), "-i", str(source), "-o", str(Path(root) / "probe.g.cs")],
            capture_output=True, text=True, timeout=120)
    return result.returncode != 0 and REMOVED in result.stdout + result.stderr


def skip_reason(compiler, remedy):
    return (f"{compiler} removed the retired section-marker syntax that the frozen PP-W inputs "
            f"use (#1648); {remedy}")
