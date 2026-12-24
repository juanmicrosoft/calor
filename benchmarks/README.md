# Bug-detection subjects

The seven pre-0.30 `.calr` subjects are `retained-original`. Keep them
byte-identical; they are not syntax examples. Current copies are under
`tests/TestData/ActiveSyntax/benchmarks/`.

The seven current subjects contain 41 deliberately vulnerable top-level cases
and 27 safe top-level controls. Both local helpers are checked independently.
They are analysis inputs, not programs to execute against real services: security
cases include shell execution, file writes, and SQL sinks. SQL runtime regression
tests use only an injected recording provider. Command and path runtime tests
replace generated sink calls with recorders; do not run the security subjects
against a real shell, filesystem, or database.

Run their executable regression coverage with:

```sh
dotnet test tests/Calor.Compiler.Tests/ --filter FullyQualifiedName~BenchmarkSubjectRegressionTests
```

The tests read the actual files, require successful parsing and binding, and check
every function's `EXPECTED` declaration within its own source span, including
the path and SQL helpers. There
are no parse-error early returns or missing-file skips. "No warnings" means no
finding in that subject's bug category, not an absence of unrelated diagnostics
(for example, unchecked division can also overflow).

All **41 vulnerable cases produce their declared diagnostic**. Parameter
refinements now narrow integer ranges and index bounds at entry. Assigning
to the index or replacing the array invalidates their relationship.
All 27 safe controls have no finding in their category. The two taint controls
use bounded, recorder-tested models:

| Subject | Safe control | Current finding | Model assumptions |
|---|---|---|---|
| command-injection | SafeEscapedCommand | None | POSIX single-quote escaping in one `echo` script, passed using `ArgumentList`; only tested literal concatenation is admitted. |
| path-traversal | SafeSanitizedPath | None | Resolved .NET basename extraction and dominating rejection of `.` and `..`; platform separators and trusted parent directories, not symlink protection. |

`SafeEscapedCommand` now passes its POSIX-quoted script through
`ProcessStartInfo.ArgumentList`. Its former argument-string form changed the
quote escape during .NET argument splitting and is preserved as the seeded
`VulnerableEscapedArgumentString`. Runtime tests execute generated code with
recording sinks. A harmless managed child records the actual argument vector
after .NET splitting; no script is executed. A restricted POSIX literal check
requires exactly one `echo` argument equal to each hostile input. Path tests
record the requested path and require confinement or rejection of dot segments.
Both tests run on every platform, with no platform skips.

Unsafe `ArgumentList` scripts now produce Calor0982, including missing quotes,
missing or incorrect replacement, double quotes, and removal of quotes after
escaping. A second safe command control covers an untainted trailing space.
The path subject includes missing and partial guards, use of the original
input, and a user-declared basename helper. No bare method name grants trust.
See [modeled forms](../docs/verification-modeled-forms.md#51-bounded-taint-sanitization)
for the exact admitted shapes.

`SafeCaseGaps` is empty. An unexpected warning or a missing seeded diagnostic
fails the regression test; none of the original nine security findings changed.
Absence of a finding is not a general safety verdict.

## Compilation and API modeling

The null-dereference subject seeds its dereferences on a user-defined nullable
class (`BenchmarkText?`), not on `string?`. Since Calor 0.30, a possibly-null
receiver of a .NET member (`string?.Length`) is a hard `Calor0274` error that
stops compilation before bug-pattern analysis, so a `string?` seed would no
longer measure null-dereference detection. The subject keeps its three seeded
dereferences and five safe controls, and each safe control uses the same type
and access shape as its vulnerable case.

With effect enforcement disabled (these tests target bug/taint detection), all
seven subjects produce Roslyn-clean C#, with zero compilation errors required by
the actual-file tests. The SQL subject declares a native injected `db` interface
for `execute`, `execute_param`, and `query`, preserving the analyzer's resolved
database sink identities without bundling or stubbing a database provider.
`execute_param` must bind its value separately from the query text.

The native `SqlEscaping.Escape` helper doubles apostrophes using `string.Replace`.
This contract assumes standard SQL single-quoted literals, without dialect-specific
backslash escapes; it is not a general sanitizer for identifiers or arbitrary SQL
contexts. The regression harness explicitly registers **only this bound function's
symbol ID** as a SQL sanitizer through `TaintAnalysisOptions.AdditionalSanitizers`.
Runtime tests check its actual quote-escaping output and all six subjects' query,
operation, and separate parameter delivery to a recording provider. Default
analysis intentionally does not infer a sanitizer from a local helper's name or
implementation: without the explicit contract, `SafeEscapedInput` is also flagged,
as a separate regression asserts. Thus the 41/41 seeded findings and 27/27 safe
controls above describe the benchmark's explicit API model, not an unconditional
default-analysis proof of SQL escaping.

Default effect enforcement can additionally reject unresolved external effects,
including calls through `ProcessStartInfo.ArgumentList` and dictionary helpers.

The security parameter names use the analyzer's explicit API-boundary source
manifest (`user_input`, `user_data`, `user_path`). They remain externally supplied
values; constants are not substituted for vulnerable inputs. Native indexing,
nullable receiver/member access, Option unwrap, BCL path operations, and BCL
process calls replace obsolete pseudo-operations. The repaired command control
passes one `-c` script through `ArgumentList`; the seeded argument-string
forms intentionally retain unsafe quoting. The safe array-execution control passes user input through
`ArgumentList` with `UseShellExecute=false`, rather than treating a generic
`sanitize` call as a shell sanitizer.

Loops use Calor's inclusive upper endpoint. The safe array loop stops at
`length - 1`; the off-by-one subject still exceeds the array bounds. Accumulators
and SQL builders use mutable bindings and assignments rather than accidental
shadow declarations. The bounded-shift control now states the missing operand
bounds, and the whitelist control selects actual constant paths rather than
assuming every basename is safe.

## Corpus coverage

All seven subjects belong to the F-2 binding-totality denominator. The six
remaining parse exclusions were removed: 517 parsed files / nine failures /
4,826 bound-expression visits became 523 / three / 5,191, with zero incomplete
bindings. These are binding visits, not a bug-detection success percentage.
Historical experiment records are not regenerated by this repair.

The live effect-key ledger measures all seven subjects (previously one),
adding 17 bound-origin and 64 string-origin keys. The live higher-order-demand
ledger recovers all seven subjects into its effect-pass denominator: 59 files
failing before that pass become 52; the demand total remains 3,123. Both are
regenerated measurements, not edits to historical experiment transcripts.
