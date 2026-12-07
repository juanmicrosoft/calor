# Test-count fragments

`eng/test-manifest.json` holds the expected number of tests in each project. CI compares it with
what the test hosts ran, exactly (`scripts/check_trx.py`).

A pull request that adds or removes tests does **not** edit that file. It adds one file here:

```json
{
  "project": "tests/Calor.Compiler.Tests/Calor.Compiler.Tests.csproj",
  "totalDelta": 11,
  "note": "#1234: eleven converter effect-row cases"
}
```

- Name the file after the issue or branch, for example `1234-effect-rows.json`. One file per
  project changed.
- `totalDelta` is the change in the project's total: positive for added tests, negative for
  removed ones.
- The expected total is `expectedTotal` plus every fragment's `totalDelta` for that project.
  The check is still exact.
- A change to `expectedSkipped` still edits the manifest itself.

Two pull requests that each add tests no longer touch the same line, so neither needs a rebase
when the other merges.

`python3 scripts/manifest_counts.py` prints the current totals.
`python3 scripts/manifest_counts.py --fold` adds the fragments into the manifest and deletes
them; run it in a release pull request, when nothing else is in flight.
