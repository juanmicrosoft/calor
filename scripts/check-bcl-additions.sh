#!/usr/bin/env bash
# Compare public reference metadata and check eng/bcl-additions-net11.tsv.
# For .NET 12: advance the PackageDownload versions in Calor.Enforcement.Tests.csproj,
# update Before/After and the decision filename in BclAdditionsTests.cs, then review
# the emitted TSV (documentation ID, live resolution) and add a third column with
# the reason for each decision. Never use the diff alone as approval.
set -euo pipefail
cd "$(dirname "$0")/.."
project=tests/Calor.Enforcement.Tests
diff="$project/bin/Release/net10.0/bcl-diff.tsv"
rm -f "$diff"
status=0
CALOR_PRINT_BCL_DIFF=1 dotnet test "$project" -c Release "$@" \
  --filter 'FullyQualifiedName=Calor.Enforcement.Tests.BclAdditionsTests.EveryAdditionHasAReviewedDecision' \
  --logger 'console;verbosity=detailed' || status=$?
if [[ ! -s "$diff" ]]; then
  echo "BCL comparison did not produce a diff" >&2
  exit 1
fi
cat "$diff"
exit "$status"
