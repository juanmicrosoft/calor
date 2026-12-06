#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec python3 "$here/../../../lib/verify-logic.py" path-gate-03 "${1:-$here/setup}"
