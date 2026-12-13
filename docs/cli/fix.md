---
layout: default
title: calor fix
parent: CLI Reference
nav_order: 11
---

# calor fix

`calor fix --apply` applies deterministic safe diagnostic patches to a `.calr`
file or directory (current directory by default). It rechecks after each patch
batch, up to three batches, and reports remaining diagnostics with a nonzero exit
when errors remain. It does not choose types, effect contracts, fuzzy name matches
or ambiguous control flow for you.

Known missing effects can offer a native `!` row edit for manual review.
These edits change a declaration's contract, so safe repair never applies them.
Unknown call effects offer no row edit: resolve the call's effect contract first.

`Calor1305` offers a conditional return for two branches returning matching
primitive literals. Safe repair checks the declared return type, leaves comments
and nonliteral branches alone, and retains blank lines to preserve later source
mappings. Whitespace edits are applied before an overlapping structural patch.
Both steps recompile and must retain identical generated C#.
`Calor1306` (an `if` chain that `match` states more briefly) has no patch,
because the match lowers to a C# `switch`; rewrite it by hand.

```bash
calor fix --apply
calor fix src/Broken.calr --apply --dry-run --format json
calor fix src/ --apply
```

Edits use 1-based, end-exclusive UTF-16 line/column spans. Invalid spans,
overlapping edits and cross-file patches are rejected before applying a batch.
Writes use the same atomic, stale-source-checked path as formatting and preserve
the source encoding, BOM and permissions. Files are replaced individually, not
as a directory-wide transaction. A dry run leaves files unchanged and returns
their original diagnostics, including fix payloads, with proposed change counts.
`editsApplied` counts individual text edits, not diagnostics.

The archived section-tag migrations (`--heal-closers`, `--elide-call-closers`,
`--revert`, `--log`) were removed in 0.30 with the `§` syntax, as were
`--drop-structural-ids` and `--compact-ids`. They are not compatibility options:
passing one is a usage error. The original 23 elision and healing tests still run
with their recorded compiler as a historical replay:

```bash
python3 scripts/registered_ledger_historical_replay.py archived-closers
```

This replay builds compiler `d82f3ae95175ecd09581c6922701706be72b0ca9` from Git
history and requires .NET 10 and verified Z3 assets. It does not enable legacy
syntax in the current compiler.

| Option | Meaning |
|:-------|:--------|
| `--apply` | Apply the safe patches (required unless `--migrate` is given). |
| `--dry-run`, `-n` | Report changes without rewriting source files. |
| `--format`, `-f` | `text` (default) or `json` (envelope schema 2.0). |
| `--migrate 0.32` | Apply only the rules of the 0.32 breaking-window batch. |
| `--migrate 0.33` | List the sites of the 0.33 soundness fixes (report-only). |
| `--exclude-file <file>` | With `--migrate`: paths to skip. |
| `--from 0.30` | With `--migrate`: state that the input is 0.30 source. |
| `--stdin` | With `--migrate`: text mode, standard input to standard output. |

Exit codes are `0` for success, `1` for remaining errors or failed writes, and
`2` when `--apply` is missing or the options are misused.

## Breaking-window migration (`--migrate`)

`calor fix --migrate 0.32` rewrites 0.30 source to the forms decided in the 0.32
breaking window (`docs/design/0.32-breaking-window.md`, #1784). It applies only
the batch's rules. It never applies a safe patch, and no rule edit is a
diagnostic fix, so `calor fix --apply`, `calor lint --fix` and the MCP tools
never apply one.

```bash
calor fix src/ --migrate 0.32 --dry-run
calor fix src/ --migrate 0.32 --exclude-file migrate-exclude.txt
calor fix --migrate 0.32 --stdin < Module.calr > Module.migrated.calr
```

Each rule implements one row of the record that changes `.calr` source:

| Rule | Row | Kind |
|:-----|:----|:-----|
| `reserve-decreases` | Reserve the word `decreases` | Rewrite: an identifier named `decreases` becomes `@decreases` |
| `old-in-postcondition` | A call to `old` in a `=>` postcondition that binds to no declaration | Report-only: lists each site |

`--migrate 0.33` is a separate batch for soundness fixes admitted under point 6 of
the compatibility promise (#1805):

| Rule | Row | Kind |
|:-----|:----|:-----|
| `namespace-default-unknown` | Namespace defaults that read pure: `System.Reflection`, `System.Threading`, `System.Threading.Tasks` (#1731) | Report-only: compiles the file and lists each call whose contract changed from the 0.32 pure reading to a non-pure one, with the effect now charged |
| `cancellation-source-cancel-unknown` | `CancellationTokenSource.Cancel` read pure although it runs registered callbacks (#1731) | Report-only: compiles the file and lists each call to `Cancel` |
| `exception-throw-helpers` | The static `ThrowIf*` helpers of the BCL exception types read pure although they throw (#1731) | Report-only: compiles the file and lists each call, now charged `throw` |
| `cross-module-overload-row` | Cross-module overloads charged nothing: calls into another file's overloaded function (#2060) | Report-only: reads the other `.calr` files under the file's directory and lists each calling declaration whose call is now charged more than in 0.32 |

The `namespace-default-unknown`, `cancellation-source-cancel-unknown` and
`exception-throw-helpers` rules compile one file at a time, without project
references or other modules. `cross-module-overload-row` finds the other modules
by directory, not from the project file, and reports the calling declaration's
position because effect summaries carry no call positions. For every rule,
`Calor0410` from the project build is authoritative.

The escape keeps the identifier's name, so generated C# names do not change. A
dotted name such as `decreases.Length` is one token, which the reservation
(`Calor0126`) never matches, so it stays as written. A report-only rule covers a row that
cannot be migrated mechanically: it lists each site, edits nothing, and the row
is migrated by hand.

A run works as follows:

- Each file is read under the 0.30 reading, in which every word the batch
  reserves is an ordinary identifier. The mode still migrates a 0.30 file after
  the cut-over (#1803) makes the old forms errors.
- A file that fails to lex or parse before the rewrite is never written. A file
  on the repository's legacy-dialect allowlist (`legacyDialects` in
  `tests/TestData/ActiveSyntax/inputs.json`, found by walking up from the
  target, #1763) or in the exclusion file is skipped. Each skipped file is
  printed with its reason.
- The rules run until no rule edits the file, or the file fails after eight
  passes, naming it.
- The rewritten file must parse. For a file the default compiler still reads,
  a file that compiled must generate the same C#, and a file with errors must
  keep the same error codes and messages. The only bytes allowed to move are the
  source offsets, lengths and columns embedded in contract checks, because an
  escape inserts characters into a line.
- Writes use the same atomic path as `calor fix --apply`, which preserves the
  encoding, BOM, line endings and permissions. Rules edit tokens only, so
  comments and blank lines stay as written.
- `--dry-run` writes nothing and prints edit counts per rule and per file.
  `--format json` returns them as `rules`, `files`, `skipped` and `reports`.

The exclusion file lists one path per line, relative to the exclusion file's
directory. A trailing `/` names a directory; blank lines and lines starting
with `#` are ignored.

Text mode (`--stdin`) reads one complete module and writes the rewritten module
to standard output. Reports and refusals go to standard error. A refused module
writes nothing and exits `1`.

A rule for a row that gives an existing spelling a new meaning cannot tell old
source from new by its text. It runs only with `--from 0.30`. Without it, a file
the rule would change is refused. With it, a file holding a form only newer
source writes is refused. The 0.32 batch has no such row.

### Reading pre-0.30 (`§`) source

The mode does not read pre-0.30 source; the lexer rejects every `§` marker with
`Calor0006`. Retired source is rewritten by hand or regenerated with
`calor convert`, as the 0.30 release notes say.

- **Decision:** (a) no, recorded by the maintainer on 2026-12-10
  ([#1787, row 5](https://github.com/juanmicrosoft/calor/issues/1787#issuecomment-7586523837)).
  An agent transcribed it here.
- **Reason:** reading `§` source would return a lexer and parser for the retired
  syntax to the shipped tool, and several translations are not mechanical:
  preconditions became parameter refinements, Option and Result were removed,
  and declaration IDs moved to `.calor/ids.json`. Of the 853 retired-syntax
  files in this repository, 746 already have a 0.30 copy. The other 107 are
  archived run output (54), the 52 `W-00*` pair files and one harness canary.
- **Reopened by:** a report of 0.29 source outside this repository that needs a
  migration path.

See [`calor format`](/calor/cli/format/) for canonical formatting and
[`calor ids`](/calor/cli/ids/) for declaration ID management.
