#!/usr/bin/env python3
"""Count a count_tokens.py manifest with Google's Gemini countTokens endpoint (#1799).

A sibling of scripts/count_tokens.py for the Gemini member of the #1785
tokenizer set. It reuses that script's manifest validation and inputs_sha256
digest unchanged and writes a results file in the same shape. It sends only
GET /v1beta/models/{model} (to confirm the exact model exists and supports
countTokens) and POST /v1beta/models/{model}:countTokens to
generativelanguage.googleapis.com: no generation, completion or agent request.
Whether Google charges for countTokens is not verified here.

GEMINI_API_KEY must be supplied by the caller. The model is an argument, never
the manifest's target_model (that names the Anthropic model). It must be an
exact model code; "-latest" aliases are refused, and the metadata name must
equal the requested code. No substitute model is selected.

  python3 scripts/count_tokens_gemini.py manifest.json --model MODEL --validate-only
  python3 scripts/count_tokens_gemini.py manifest.json --model MODEL --output gemini.json

Results are written only after every request succeeds. A missing key, a failed
request or a digest mismatch writes no results file. Dispatch:
.github/workflows/syntax-token-count-gemini.yml.
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import sys
import time
from urllib.error import HTTPError, URLError
from urllib.parse import quote
from urllib.request import HTTPRedirectHandler, Request, build_opener

import count_tokens as base
from count_tokens_o200k import attest, check_outputs


API_ROOT = "https://generativelanguage.googleapis.com"
API_VERSION = "v1beta"
MODEL_CODE = re.compile(r"[a-z0-9][a-z0-9.-]{0,99}")
COUNT_SCOPE = "sum of independent single-user-content totalTokens; includes API framing"


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise base.MeasurementError("Google redirected a request; refusing credential forwarding")


def check_model_code(model: str) -> str:
    if not MODEL_CODE.fullmatch(model or "") or model.endswith("-latest"):
        raise base.MeasurementError(
            "--model must be an exact Gemini model code (lowercase, no '-latest' alias)")
    return model


class Gemini:
    def __init__(self, key: str, max_attempts: int | None = None):
        self.key = key
        self.opener = build_opener(NoRedirects())
        self.sleep = time.sleep
        self.requests = 0
        self.max_attempts = max_attempts

    def request(self, path: str, payload: dict | None = None) -> dict:
        for attempt in range(1, base.MAX_ATTEMPTS + 1):
            try:
                return self.request_once(path, payload)
            except base.Retryable as exc:
                if attempt == base.MAX_ATTEMPTS:
                    raise base.MeasurementError(f"{exc} after {base.MAX_ATTEMPTS} attempts; "
                                                "no complete results written") from None
                self.sleep(exc.delay if exc.delay is not None
                           else min(2.0 ** attempt, base.MAX_RETRY_DELAY))
        raise AssertionError("unreachable")

    def request_once(self, path: str, payload: dict | None) -> dict:
        if self.max_attempts is not None and self.requests >= self.max_attempts:
            raise base.MeasurementError(f"HTTP attempt budget of {self.max_attempts} exhausted; "
                                        "no complete results written")
        self.requests += 1
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8") if payload is not None else None
        request = Request(API_ROOT + path, data=body, headers={
            "x-goog-api-key": self.key, "Content-Type": "application/json",
        })
        try:
            with self.opener.open(request, timeout=60) as response:
                result = json.load(response)
        except HTTPError as exc:
            # Provider bodies can echo request data; never print them or headers.
            code, delay = exc.code, base.retry_after(exc.headers)
            exc.close()
            if code in base.RETRY_STATUSES:
                raise base.Retryable(f"Google HTTP {code}", delay) from None
            raise base.MeasurementError(f"Google HTTP {code}; no complete results written") from None
        except (URLError, TimeoutError, OSError):
            raise base.Retryable("Google transport failed", None) from None
        except (ValueError, UnicodeError):
            raise base.MeasurementError("Google returned invalid JSON") from None
        if not isinstance(result, dict):
            raise base.MeasurementError("Google returned a non-object response")
        return result

    def resolve_model(self, model: str) -> dict:
        check_model_code(model)
        metadata = self.request(f"/{API_VERSION}/models/{quote(model, safe='.-')}")
        name = metadata.get("name")
        methods = metadata.get("supportedGenerationMethods")
        if name != f"models/{model}":
            raise base.MeasurementError(
                f"Requested model {model!r} resolved to {name!r}; no substitute model selected")
        if not isinstance(methods, list) or "countTokens" not in methods:
            raise base.MeasurementError(f"Model {model!r} does not list countTokens")
        resolved = {"id": model, "display_name": str(metadata.get("displayName", model))}
        if isinstance(metadata.get("version"), str):
            resolved["version"] = metadata["version"]
        return resolved

    def count(self, model: str, text: str) -> int:
        result = self.request(f"/{API_VERSION}/models/{quote(model, safe='.-')}:countTokens", {
            "contents": [{"role": "user", "parts": [{"text": text}]}],
        })
        count = result.get("totalTokens")
        if type(count) is not int or count < 0:
            raise base.MeasurementError("Google returned invalid totalTokens")
        return count


def request_count(samples: list[dict]) -> int:
    """Minimum attempts: one model lookup plus one count per payload, before retries."""
    return base.request_count(samples)


def measure(client: Gemini, model: str, manifest: dict, samples: list[dict],
            attestation: dict) -> dict:
    report = base.measure(client, dict(manifest, target_model=model), samples, attestation)
    report.update({
        "provider": API_ROOT, "api_version": API_VERSION,
        "measured_at": datetime.now(timezone.utc).isoformat(),
        "tokenizer": {"member": "Google Gemini countTokens", "model": model, "offline": False},
        "tool_sha256": base.digest(Path(__file__).read_bytes()),
        "target_model": model, "count_scope": COUNT_SCOPE,
    })
    report["experiment"]["target_model"] = manifest["target_model"]
    return report


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--model", required=True, help="Exact Gemini model code")
    parser.add_argument("--validate-only", action="store_true")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--table", type=Path)
    parser.add_argument("--expect-inputs-sha256")
    parser.add_argument("--max-requests", type=int)
    parser.add_argument("--payload-root", type=Path)
    parser.add_argument("--attest-tool-commit")
    parser.add_argument("--attest-payload-commit")
    args = parser.parse_args(argv)
    try:
        model = check_model_code(args.model)
        if args.max_requests is not None and args.max_requests < 1:
            raise base.MeasurementError("--max-requests must be positive")
        manifest, samples = base.load_manifest(args.manifest, args.payload_root)
        if args.expect_inputs_sha256 is not None and args.expect_inputs_sha256 != manifest["inputs_sha256"]:
            raise base.MeasurementError("Inputs digest mismatch; payloads differ from the reviewed set")
        if args.max_requests is not None and request_count(samples) > args.max_requests:
            raise base.MeasurementError(f"Planned minimum of {request_count(samples)} HTTP attempts "
                                        "exceeds --max-requests")
        attestation = attest(args.attest_tool_commit, args.attest_payload_commit)
        check_outputs(args.manifest, samples, args.output, args.table)
        if args.validate_only:
            print(f"Validated {len(samples)} samples; model {model}; NOT MEASURED")
            print(f"inputs_sha256={manifest['inputs_sha256']}")
            print(f"manifest_sha256={manifest['manifest_sha256']}")
            print(f"planned_min_requests={request_count(samples)}")
            return 0
        if args.output is None:
            raise base.MeasurementError("--output is required for measurement")
        key = os.environ.get("GEMINI_API_KEY", "").strip()
        if not key:
            raise base.MeasurementError("GEMINI_API_KEY is absent; NOT MEASURED. "
                                        "Configure Google access and rerun.")
        report = measure(Gemini(key, args.max_requests), model, manifest, samples, attestation)
        base.write_atomic(args.output, json.dumps(report, ensure_ascii=False, indent=2) + "\n")
        if args.table:
            base.write_atomic(args.table, base.markdown(report))
        print(f"Measured with Gemini model {model} in {report['http_attempts']} HTTP attempts; "
              f"wrote {args.output}")
        return 0
    except (base.MeasurementError, OSError, ValueError, UnicodeError) as exc:
        print(f"count_tokens_gemini: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
