#!/usr/bin/env python3
"""Count a count_tokens.py manifest with OpenAI o200k_base, offline (#1799).

A sibling of scripts/count_tokens.py for the o200k_base member of the #1785
tokenizer set. It reuses that script's manifest validation and inputs_sha256
digest unchanged, so it counts exactly the bytes the Anthropic dispatch counts,
and it writes a results file in the same shape. It makes no network request and
needs no key: the counter is tools/calor-o200k-count, a Calor program built on
the pinned Microsoft.ML.Tokenizers packages with the embedded o200k_base data.

Counts are of each payload's text alone. There is no API framing, so absolute
numbers are not comparable with the Anthropic counts; per-probe deltas are.

  dotnet build tools/calor-o200k-count/CalorO200kCount.csproj -c Release
  python3 scripts/count_tokens_o200k.py manifest.json --validate-only
  python3 scripts/count_tokens_o200k.py manifest.json --output o200k.json [--table o200k.md]

Results are written only after every payload is counted. Two runs on the same
manifest and the same counter build write identical files: there is no
timestamp. --expect-inputs-sha256 pins the reviewed bytes as in count_tokens.py.
"""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

import count_tokens as base


ENCODING = "o200k_base"
REPOSITORY = Path(__file__).resolve().parent.parent
DEFAULT_TOOL = REPOSITORY / "tools/calor-o200k-count/bin/Release/net10.0/calor-o200k-count.dll"
LIBRARY = "Microsoft.ML.Tokenizers 2.0.1 + Microsoft.ML.Tokenizers.Data.O200kBase 2.0.1"
TOKENIZER_CALL = 'TiktokenTokenizer.CreateForModel("gpt-4o").CountTokens(text)'
COUNT_SCOPE = "o200k_base tokens of each payload's UTF-8 text alone; no API framing"


def counter_command(tool: Path) -> list[str]:
    return ["dotnet", str(tool)]


class O200k:
    """Counts payload texts with the offline Calor counter, in one process."""

    def __init__(self, tool: Path):
        if not tool.is_file():
            raise base.MeasurementError(
                f"o200k counter not built: {tool.name} is absent. Build "
                "tools/calor-o200k-count/CalorO200kCount.csproj -c Release; NOT MEASURED.")
        self.tool = tool
        self.counts: dict[str, int] = {}

    def prepare(self, samples: list[dict]) -> None:
        texts = [payload["text"] for sample in samples for payload in sample["variants"].values()]
        with tempfile.TemporaryDirectory(prefix="calor-o200k-") as directory:
            root = Path(directory)
            paths = []
            for index, text in enumerate(texts):
                path = root / f"{index}.txt"
                path.write_bytes(text.encode("utf-8"))
                paths.append(path)
            listing = root / "inputs.list"
            listing.write_text("".join(f"{path}\n" for path in paths), encoding="utf-8")
            try:
                completed = subprocess.run(
                    counter_command(self.tool) + ["--list", str(listing)],
                    capture_output=True, text=True, encoding="utf-8", timeout=600,
                    env=counter_environment())
            except (OSError, subprocess.TimeoutExpired):
                raise base.MeasurementError("o200k counter could not be run; NOT MEASURED") from None
            if completed.returncode != 0:
                raise base.MeasurementError(
                    f"o200k counter exited {completed.returncode}; NOT MEASURED")
            lines = completed.stdout.splitlines()
            if not lines or lines[0] != f"encoding\t{ENCODING}" or len(lines) != len(paths) + 1:
                raise base.MeasurementError("o200k counter output is malformed; NOT MEASURED")
            for line, path, text in zip(lines[1:], paths, texts):
                count, _, name = line.partition("\t")
                if name != str(path) or not count.isdigit():
                    raise base.MeasurementError("o200k counter output is malformed; NOT MEASURED")
                self.counts[text] = int(count)

    def resolve_model(self, _name: str) -> dict:
        return {"id": ENCODING, "display_name": ENCODING}

    def count(self, _model: str, text: str) -> int:
        return self.counts[text]


def counter_environment() -> dict[str, str]:
    environment = dict(os.environ)
    # No telemetry, first-run or diagnostics IPC from the dotnet host.
    environment.update({"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1",
                        "DOTNET_EnableDiagnostics": "0"})
    return environment


def measure(counter: O200k, manifest: dict, samples: list[dict], attestation: dict) -> dict:
    counter.prepare(samples)
    report = base.measure(counter, manifest, samples, attestation)
    report.update({
        "provider": "offline", "api_version": None, "measured_at": None,
        "tokenizer": {"member": "OpenAI o200k_base", "encoding": ENCODING, "offline": True,
                      "library": LIBRARY, "call": TOKENIZER_CALL},
        "planned_min_requests": 0, "http_attempts": 0, "max_http_attempts": 0,
        "tool_sha256": base.digest(Path(__file__).read_bytes()),
        "counter_sha256": base.digest(counter.tool.read_bytes()),
        "target_model": ENCODING,
        "count_scope": COUNT_SCOPE,
    })
    return report


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--validate-only", action="store_true")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--table", type=Path)
    parser.add_argument("--encoding", default=ENCODING, help="Only o200k_base is supported")
    parser.add_argument("--expect-inputs-sha256")
    parser.add_argument("--payload-root", type=Path)
    parser.add_argument("--tool", type=Path, default=DEFAULT_TOOL,
                        help="Built calor-o200k-count.dll")
    parser.add_argument("--attest-tool-commit")
    parser.add_argument("--attest-payload-commit")
    args = parser.parse_args(argv)
    try:
        if args.encoding != ENCODING:
            raise base.MeasurementError(f"Unsupported encoding {args.encoding!r}; only {ENCODING}")
        manifest, samples = base.load_manifest(args.manifest, args.payload_root)
        if args.expect_inputs_sha256 is not None and args.expect_inputs_sha256 != manifest["inputs_sha256"]:
            raise base.MeasurementError("Inputs digest mismatch; payloads differ from the reviewed set")
        attestation = attest(args.attest_tool_commit, args.attest_payload_commit)
        check_outputs(args.manifest, samples, args.output, args.table)
        if args.validate_only:
            print(f"Validated {len(samples)} samples; encoding {ENCODING}; NOT MEASURED")
            print(f"inputs_sha256={manifest['inputs_sha256']}")
            print(f"manifest_sha256={manifest['manifest_sha256']}")
            return 0
        if args.output is None:
            raise base.MeasurementError("--output is required for measurement")
        report = measure(O200k(args.tool), manifest, samples, attestation)
        base.write_atomic(args.output, json.dumps(report, ensure_ascii=False, indent=2) + "\n")
        if args.table:
            base.write_atomic(args.table, base.markdown(report))
        print(f"Counted {len(samples)} samples with {ENCODING} offline; wrote {args.output}")
        return 0
    except (base.MeasurementError, OSError, ValueError, UnicodeError) as exc:
        print(f"count_tokens_o200k: {exc}", file=sys.stderr)
        return 2


def attest(tool_commit: str | None, payload_commit: str | None) -> dict:
    attestation = {}
    for key, value in (("tool_commit", tool_commit), ("payload_commit", payload_commit)):
        if value is not None:
            if not base.COMMIT.fullmatch(value):
                raise base.MeasurementError(f"{key} must be a 40-character lowercase commit")
            attestation[key] = value
    return attestation


def check_outputs(manifest_path: Path, samples: list[dict], *outputs: Path | None) -> None:
    root = manifest_path.resolve().parent
    inputs = {manifest_path.resolve()} | {
        (root / payload["path"]).resolve()
        for sample in samples for payload in sample["variants"].values()
    }
    paths = [path.resolve() for path in outputs if path is not None]
    if len(set(paths)) != len(paths) or any(path in inputs for path in paths):
        raise base.MeasurementError("Output paths must be distinct and cannot overwrite inputs")
    if not all(path.parent.is_dir() for path in paths):
        raise base.MeasurementError("Output parent directory does not exist")


if __name__ == "__main__":
    sys.exit(main())
