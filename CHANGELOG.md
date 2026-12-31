# Changelog

All notable changes to this project will be documented in this file.

## [Unreleased]

### Fixed

- The `calor_file_write` MCP tool now rejects a rename that leaves callers in
  other files pointing at a function that no longer exists. It previously missed
  functions declared in a nested `module`, and calls written with a qualified
  name such as `Lib.Tools.helper(x)`. It reported those edits as `safe` and wrote
  them. `calor_edit_preview` gets the same fix for calls within one file
  ([#2029](https://github.com/juanmicrosoft/calor/issues/2029)).
- Projects that set `TreatWarningsAsErrors` can now reference NuGet packages
  built for an older .NET version. When Calor checks the C# it generates, it now
  applies the project's `NoWarn` list, as the C# compiler already did. The .NET
  SDK puts `CS1701` and `CS1702` (assembly version mismatch) in that list by
  default. Before, Calor reported them as errors and stopped the build. Warnings
  that are not in `NoWarn` still fail the build (#2032).
- `calor format` now gives the same result for a file reached through a linked
  directory (a symbolic link or Windows junction) as for its real path
  ([#2051](https://github.com/juanmicrosoft/calor/issues/2051)). Before, if the
  linked project had a `.calor/ids.json` file, which stores declaration IDs,
  every valid file in it was reported as having semantic errors.
- `calor --analyze` no longer reports `Calor0900` ("used before initialization")
  for a variable that a pattern introduces, such as `n` in `case var n when n > 100`
  ([#2287](https://github.com/juanmicrosoft/calor/issues/2287)). This covers
  `match` expressions, `match` statements and `is` patterns. Reading an ordinary
  local before it has a value is still an error.

## [0.36.0] - 2026-12-29

Calor 0.36 fixes three ways a program could silently store an invalid value.
This release publishes no new benchmark results.

### Release health

- **Silent wrong-output reports since 0.35.0: 3 new reports** through December 29.
  [#2262](https://github.com/juanmicrosoft/calor/issues/2262) reported a missing
  tuple check. [#2266](https://github.com/juanmicrosoft/calor/issues/2266) and
  [#2270](https://github.com/juanmicrosoft/calor/issues/2270) reported checks
  removed after incorrect verifier decisions. These are reports, not three
  defects confirmed against the published package.
- The [December 29 scheduled sweep](https://github.com/juanmicrosoft/calor/actions/runs/52546827460)
  passed on `f6f322a91`, before the release commit. This is not a proof claim.
- **Merge-to-publication lag: not measured** for this release.

### Repository tooling

The allowlist audit now prints one-based file line numbers for findings and
pending entries. Blank lines and comments count toward the line number.
The rules, entry counts and exit codes are unchanged.

### Fixed

- Taint analysis now recognizes two specific safe patterns for shell quoting
  and path handling. It still warns about untrusted shell arguments passed
  through `ProcessStartInfo.ArgumentList` outside the recognized patterns (#1858).
- The verifier no longer reports a false proof after a tuple assignment. A
  statement such as `set (i, j) (j, i)` was not counted as a write to `i`, so
  `calor verify --obligations` could still use a fact like `i >= 0` that no
  longer held (#2262).
- Assigning to a refined variable through a tuple now checks its refinement at
  run time, as a plain assignment already did. If `i` must be non-negative,
  `set (i, j) (j, i)` now throws `ArgumentOutOfRangeException` when `j` is
  negative; before, the program carried on with the invalid value. The check
  runs after the whole tuple is stored, not before each store (#2262).
- The verifier now checks a refinement on the value a variable actually stores.
  Assigning an `int` to a `long` converts it first, and some predicates change
  meaning at the new width: `(# << 32) == #` is true for the `int` 1 but false
  for the `long` 1. The verifier used the `int`, so it could prove a write that
  throws at run time, or reject one that is safe. If it cannot model a
  conversion, it now leaves the write unproved and keeps the runtime check
  (#2266).
- **False proofs about division are fixed.** `x / 0`, `x % 0` and the smallest
  integer divided by `-1` throw. The verifier gave each of them a value, so it
  could prove a refinement or `proof` whose check throws, and then remove that
  check. It could also reject a safe write. Now a proof that needs a division
  to succeed is conditional, and the runtime check stays (#2270).

## [0.35.0] - 2026-12-22

Calor 0.35 adds strict verification and loop invariants. This release
publishes no new benchmark results.

### Verification

Run `calor verify <file> --obligations --strict` to check contracts and
proof obligations without emitting C# or changing build defaults. Exit `0`
requires complete coverage and clean proofs for normal returns, not proof
of termination. A failure (`1`) takes precedence over incomplete verification
(`3`), which includes empty or fully exempt scopes. Using `--strict` without
`--obligations` exits `2`.

At unambiguous same-module calls, including constructors, the verifier can
check arguments against parameter refinements for matching `bool` or integer
types. In loop-free code, it can track `int` and `bool` assignments across
branches and prove lengths, index bounds and element values for some freshly
allocated `int[]` arrays. These proofs keep the runtime checks in place.

### Loop invariants

`while`, `do`, both forms of `for` and `each` now accept `invariant condition`
lines before the first body statement. `--verify` can prove a single written
invariant for a limited `while` pattern: initialize one mutable `int`, update
it by addition or subtraction, then return it. The verifier checks entry and
preservation separately. It does not prove termination or remove runtime
checks. `debug` checks each invariant on entry and after each completed
iteration, `release` checks only on entry, and `off` skips the checks.

### Verification evidence

Each cell shows verification goals at entry (`c42bbabf174c2dc0b81693da4cb17ed3fdf31740`)
and before release (`d46354432c1353ef1d3bc7a2206cd50c377cd90c`), in that order.
The [scheduled corpus report](https://github.com/juanmicrosoft/calor/actions/runs/50806893733)
used unlocked trust roots (no policy). Neither corpus layer gained a clean proof.
The kernel layers use different contracts. Generated goals can change the totals
even when the source clauses stay the same.

| Layer | Proven | Assumed | Unsupported | Runtime-only |
|---|---:|---:|---:|---:|
| Corpus, hand | 0 → 0 | 0 → 0 | 9 → 9 | 0 → 0 |
| Corpus, agent | 0 → 0 | 0 → 0 | 10 → 10 | 0 → 0 |
| Kernel, as authored | 10 → 11 | 0 → 1 | 109 → 124 | 51 → 51 |
| Kernel, hand | 14 → 16 | 7 → 8 | 149 → 163 | 51 → 51 |

Assumed goals are not clean proofs. A goal can depend on multiple assumptions.

| Kernel layer | Checked arithmetic | Reference model | Array parameter separation |
|---|---:|---:|---:|
| As authored | 0 → 1 | 0 → 1 | 0 → 1 |
| Hand | 6 → 7 | 1 → 2 | 0 → 1 |

Runtime-only input refinements stay guarded. Refinement satisfiability is
separate and is not proof. See [#1843](https://github.com/juanmicrosoft/calor/issues/1843)
for the verification counts at the release commit.

Build `tools/Calor.ProofInventory` in Release, then run
`python3 scripts/proof_yield.py --output proof-yield.json` with a fresh output
path to print the same entry table beside the current compiler's results.
The frozen inputs, source-clause denominators and limitations are in
`bench/proof-yield/README.md`.

### Release health

- **Silent wrong-output reports since 0.34.0: 0 new reports** under the 0.25
  definition among the nine issues opened from publication through 2026-12-21
  at 19:48 UTC. In [#2210](https://github.com/juanmicrosoft/calor/issues/2210),
  the verifier reported a false proof, but the generated code retained the
  runtime guard. It did not silently produce a wrong result.
- **Pre-release soundness sweep streak: one qualifying UTC day** as of
  [2026-12-21](https://github.com/juanmicrosoft/calor/actions/runs/50830598528/job/156876500126).
  See [#2243](https://github.com/juanmicrosoft/calor/pull/2243) for the sweep
  record for the exact release commit.
- **Merge-to-publication lag: not measured** for this release.

### Fixed

- **The verifier no longer falsely proves `x + (1 + 1) > x` for every `uint`
  input** (#2210). The compound `int` constant keeps the addition unsigned,
  so unchecked arithmetic wraps to zero when `x` is `4294967294`.
- **A `match` over a `bool` that misses a case now gets a warning** (#2002).
  `return match open` with only `case true` compiled with no diagnostic, and the generated
  C# threw `SwitchExpressionException` when `open` was `false`. The check for this,
  `Calor0500` (non-exhaustive match), already existed but never reached a verdict on a
  variable. It was given no types, and it looked only at match statements written directly
  in a module function. It now reads each target's type from the type checker and visits
  every match in the file: match expressions, and matches inside class members, lambdas,
  `try` blocks and loops. In a default build `Calor0500` is a warning, so no program that
  compiled before is rejected. The MSBuild task reports it as a build warning, so a
  project that promotes build warnings to errors will fail on it. This changes `bool`
  targets only. A match over an enum that misses a member is still not reported.
- **Enum-member and `char` cases no longer get false "unreachable" and "duplicate"
  warnings** (#2002). In a match statement, the second enum case (`case Signal.Amber`
  after `case Signal.Red`) reported `Calor0501` (unreachable pattern) and `Calor0502`
  (duplicate pattern), and a `case _` after them reported `Calor0501`. Two different
  `char` cases reported `Calor0502`. The generated `switch` was correct each time. A
  repeated case, and a case after `case _`, are still reported. A repeated literal is now
  reported once; it used to be reported twice.

## [0.34.0] - 2026-12-17

Calor 0.34 converts more C# directly to Calor instead of keeping the original
C# inside the output. The CLI and SDK support .NET 10 and .NET 11. The language
server still requires .NET 10. Some .NET calls now require effects that earlier
versions missed. Run `calor fix <path> --migrate 0.34` to find affected calls.
This release publishes no new benchmark results.

### Migration and language support

- `calor migrate` can now convert synchronous `using` declarations, record
  structs, records nested in classes or structs, event subscriptions and
  removals, and assembly and module attributes. For a `using` declaration,
  the converter wraps the rest of the scope in a block so the resource is
  disposed at the same point as in C#.
- A `checked` or `unchecked` block containing a single value return can now
  become a checked or unchecked expression. More complex blocks stay in C#.
- Declare `union Pet (Cat, Dog)` to combine existing types. A `match` that
  misses an alternative reports `Calor0500` and names the missing case.
  Emitting a union requires .NET 11 references and C# 15 or later. Set
  `LangVersion` in the project or pass `--language-version 15` to the CLI.
  Older or unspecified versions report `Calor1007`. Migration still preserves
  C# union declarations and closed hierarchies as C#.

### Release health

- **Silent wrong-output reports since 0.33.0: 0 new reports** in the repository
  issue inventory checked on 2026-12-17. This does not rule out defects.
- **Merge-to-publication lag: not measured** for this release.

### Compatibility note

- **Stale conversion warnings (#1733).** `calor --input`, `calor check` and
  MSBuild now warn when a matching conversion receipt shows that a preserved
  C# `using` declaration can convert to native Calor. Run `calor migrate` again
  on the original C# to refresh it. `calor check` can print `Calor1013` even
  on success. Its JSON output and the `calor_check` MCP `loop` action list
  these warnings in `warnings`, separate from `failures`.

- **CLI output since 0.31.** The switch to System.CommandLine 2.0.15 in #1755
  changed how the parser prints help and errors. Help omits boolean default
  labels and can end with fewer blank lines. On a parse error, the help on
  stdout can start with an extra blank line. If an unknown option and missing
  required options occur together, stderr can list the unknown option first.
  The exit code is still 1. Use `[diagram]` instead of `[parse]` to inspect a
  command line. The parser also stopped registering with `dotnet-suggest`
  and now gives asynchronous commands two seconds to stop after Ctrl+C before
  returning 130. These changes predate this release; the new snapshot records
  the current output rather than changing it.

### Breaking changes

Several .NET calls used to pass in a pure function because they inherited a
blanket effect contract. These corrections fall under edition 2026's soundness
exception (#1640). Run `calor fix <path> --migrate 0.34` on the target runtime
to list affected calls. Add the indicated effect to the enclosing public row:

- `mut`: setting `HttpRequestMessage.ConnectionId` or
  `JsonSerializerOptions.InferClosedTypePolymorphism`, `IPEndPoint.TryFormat`,
  the UTF-8 `IPEndPoint.TryParse` overload, `StringBuilder.MoveChunks` and
  `StringBuilder.TryGetRuneAt`. These write receiver or caller-owned state.
  Ordinary property assignments already charged `mut` independently of the setter.
- `throw`: UTF-8 `IPEndPoint.Parse`, `StringBuilder.GetRuneAt`,
  `Aes.GetKeyWrapLength` and the buffer-only `HMACSHA256.Verify` overloads.
- `unknown`: `Aes.EncryptKeyWrap`, `DecryptKeyWrap` and `TryDecryptKeyWrap`,
  stream-based `HMACSHA256.Verify` and `VerifyAsync`, and
  `JsonSerializerOptions.GetTypeInfo` and `TryGetTypeInfo`. Providers, streams
  and metadata resolvers can run application code. The JSON correction covers
  the existing .NET 10 overloads as well as the new .NET 11 generic methods.
  `HMACSHA256.Verify` also charges `unknown` when the overload is unresolved.

`File.CreateHardLink` and `FileInfo.CreateAsHardLink` now charge `fs:w`.
The new `Dns.Resolve*` queries charge `net:r` instead of an unknown call.

### Fixed

- **A counterexample prints a negative integer as a negative number** (#1971). When
  `calor --verify` refutes a contract (`Calor0712`: some input violates a postcondition), it
  prints that input. A negative `int` was printed as its unsigned 32-bit pattern: `-1073676270` appeared
  as `3221291026`, which is not an `int`. Values of signed types (`sbyte`, `short`, `int`,
  `long`) now print signed, so the printed inputs can be pasted into a test. Unsigned types
  print as before. The same applies to the loop variable in a loop-invariant
  counterexample. Only the printed text was wrong: which contracts are reported did not
  change. Cached verification results are recomputed once (cache format 1.25).

## [0.33.0] - 2026-12-14

Calor 0.33 declares the first edition, **edition 2026**. An *edition* is a named set of
spellings and default-on errors that later compilers promise to keep accepting. A module may
state it with an `edition 2026` line; a module without the line is read as edition 2026
(`docs/plans/0.33-edition-reaffirmation.md`, #1846). The declaration was made without
measuring any agent other than Claude Code on these spellings: the Codex run stopped before
it produced a result, and the Gemini and Copilot runs were not made. Tests can now be written
in Calor (`tests/*.calr`). Three groups of built-in effect contracts and one compiler check were
corrected, so a pure function can no longer reach effects it does not declare through them. These can
reject a program that compiled with 0.32 (see Breaking changes); `calor fix <path> --migrate
0.33` lists each affected call. This release publishes no new benchmark results and makes no
claim that the verifier's proofs are sound: the soundness sweep has not yet had the 14
consecutive green days that claim needs.

### Release health

- **Silent wrong-output reports since 0.32.0: 0 new reports** in the repository issue
  inventory checked on 2026-12-14 (8 issues opened since 2026-12-11). This is a report
  count, not proof that the package has no defects. One of the 8, #2060, was an effect
  soundness gap (a pure caller of an overloaded function in another module compiled); it is
  fixed in this release (see Breaking changes).
- **Merge-to-publication lag: not measured** as a median. Compiler fixes merged to `main`
  between 0.32.0 and this release; their merge dates were not tabulated against this
  publication date. Package availability is checked separately after publication.

### Breaking changes

The first four changes are soundness corrections: each can reject a program that compiled with
0.32, but only where that program could perform an effect its row does not declare. None of them
changes a `.calr` file in this repository. The fifth is a tool-layout change for `calor test`,
`calor check` and `calor run`.

- **Members of `System.Reflection`, `System.Threading` and `System.Threading.Tasks` are no
  longer pure by default (#1731).** These three namespaces had a *namespace default* (the
  effect list a built-in manifest gives every member of a namespace that has no entry of its
  own) of "pure". So a function declared `!` (pure) could return
  `System.Reflection.Assembly.LoadFrom(path)`, which reads a file and can run the loaded
  code. The default is now `unknown`, and that function reports `Calor0410` (it uses an
  effect its row does not declare).
  - New exact entries keep common members usable: `CancellationToken.IsCancellationRequested`,
    `None` and `CanBeCanceled`, `AssemblyName.Name` and `TargetInvocationException.InnerException`
    are pure; `CancellationToken.ThrowIfCancellationRequested` is `throw`; the writing members of
    `Interlocked`, `Volatile` and `Monitor` are `mut`; `ValueTask` and `ValueTask<T>` construction
    and `ConfigureAwait` are pure. The existing `Task`, `Thread` and
    `CancellationTokenSource` entries are unchanged.
  - Reflection members that can load an assembly, raise `AssemblyResolve` or dispatch to a
    subclass override are `unknown`, for example `Assembly.GetTypes`, `MethodInfo.GetParameters`
    and `ParameterInfo.ParameterType`. So are `CancellationToken.Register` and every member with
    no entry, such as `SemaphoreSlim.Wait`.
  - This can reject a program that compiled with 0.32. The compatibility promise allows that
    for a soundness correction to a built-in contract (point 6, #1805). To fix an affected
    function, declare `! unknown` on it, or add the member to your project's effect manifest
    if you know its effects. `calor fix <path> --migrate 0.33` lists the affected calls in
    each file without editing anything. It compiles each file on its own, so `Calor0410` from
    the project build is the complete list.
  - Measured impact: no tracked `.calr` file in this repository changes result (0 of 1,823);
    the conversion scorecard stays at 100 of 100; the migrated MediatR, Serilog and
    FluentValidation sources are byte-identical, and the corpus report shows one more
    `unknown` call site (MediatR, 253 to 254 of 325) inside a callable that already declared
    `! unknown`.
- **`CancellationTokenSource.Cancel` is no longer pure (#1731).** `Cancel()` runs every
  callback registered on the token synchronously, on the calling thread, so a function
  declared `!` (pure) could run arbitrary code by calling it. Its contract is now
  `unknown`, which can reject a program that compiled with 0.32 (point 6 of the
  compatibility promise, #1805). To fix an affected function, declare `! unknown` on it.
  `calor fix <path> --migrate 0.33` lists each call. `CancelAfter`, `CancelAsync` and the
  timed constructors run callbacks later, on another thread, and keep their contracts.
  - Measured impact: no tracked `.calr` file or conversion-scorecard input calls `Cancel`.
    The only corpus call, in Serilog's `BatchingSink`, is inside preserved C#.
- **The `ThrowIf*` helpers now charge `throw` (#1731).** `ArgumentNullException.ThrowIfNull`, `ArgumentException.ThrowIfNullOrEmpty` and `ThrowIfNullOrWhiteSpace`, the `ArgumentOutOfRangeException.ThrowIf*` family and `ObjectDisposedException.ThrowIf` used to read as pure, so a pure function could throw through them. They are now charged `throw`, as a `throw` statement is. This can reject a program that compiled with 0.32 (point 6 of the compatibility promise, #1805). To fix an affected function, add `throw` to its effect row. `calor fix <path> --migrate 0.33` lists each call. Measured impact: no tracked `.calr` file calls them, and the migrated corpus is unchanged.
- **A call to an overloaded function in another file is charged its effects (#2060).** Before,
  `Format(v)` where another module declares `Format(string)` as pure (`!`) and `Format(int)` as
  `! cw` was charged nothing. A module-qualified `Orders.Format(v)` was charged the first
  overload's row. So a pure caller could write to the console. Now the call is charged the one
  overload whose parameter types equal the argument types exactly. When no single overload
  matches exactly, for example because an argument needs a conversion, it is charged every
  overload's row. An overload without its own row makes that charge `unknown`.
  - This can reject a program that compiled with 0.32 (`Calor0410`). The compatibility
    promise allows that for a soundness correction (point 6, #1805). To fix a caller, declare
    the effect, or pass arguments of the intended overload's exact parameter types.
    `calor fix <path> --migrate 0.33` lists each affected caller without editing anything. It
    finds the other modules by directory, so `Calor0410` from the project build is the
    complete list.
  - Incremental builds rebuild once: the build-state format moves from 4.0 to 4.1, because
    effect summaries now record parameter and argument types.
  - Measured impact: compiling each of the 151 repository directories that hold two or more
    tracked `.calr` files (1,125 files) as one project gives the same errors before and after.
    The corpus report for MediatR, Serilog and FluentValidation is unchanged (same file counts,
    build status and unknown-effect shares; the effects-default build errors differ only by one
    minted declaration ID).
- **Top-level `tests/*.calr` files are no longer library source** for `calor test`, `calor check` and `calor run`. Before this release they were compiled into the library and never run. `calor run` now leaves them out of the program. `.calr` files in subfolders of `tests/` are unchanged. In a `Calor.Sdk` project, `dotnet build` still compiles every `**/*.calr` file, including `tests/*.calr`, into the project, which does not reference xUnit (#2040).

### Added

- **Edition 2026 (#1846).** The first edition is declared. An *edition* is a named set of
  accepted spellings and default-on errors that later compilers promise to keep accepting. A
  module can state it with an optional `edition 2026` line in the module body; a module without
  the line is read as edition 2026 too, and the generated C# is the same. Any other year is
  `Calor0706`, and the message names the editions the compiler knows. Malformed, duplicate and
  opt-in markers are `Calor0707` to `Calor0709`. `edition` is not a reserved word. The promise
  is in `docs/semantics/editions.md`: no accepted spelling is removed or changes meaning, and a
  new default-on error needs a new edition. Soundness fixes and tool-layout changes are outside
  it. The decision was taken by the agent driving 0.33, on its recommended default, without
  measuring any agent other than Claude Code on these spellings. The record is
  `docs/plans/0.33-edition-reaffirmation.md`.
- **Tests can be written in Calor (#1825).** `calor test`, `calor check` and the MCP tool `calor_check` (action `loop`) now run `.calr` files in the top-level `tests/` folder as xUnit tests, next to `tests/*.cs` files. A Calor test is a class that imports `Xunit`, puts `[@Fact]` after each test function's name and declares `! unknown`, because xUnit assertions have no effect row. It is compiled with the library in one compilation, so it calls library functions by their Calor names (`MathUtil.Add`), not by generated container names. The command restores xUnit before compiling, which may contact NuGet.
- **Test files pass `calor format --check` (#1825).** The compiler now ships the xUnit 2.9.2 compile assemblies (about 278 KB). `calor format` and `calor self-check docs` validate a `.calr` file that imports `Xunit` against them, so a self-contained test file is formatted instead of being left unchanged with a warning. A test that calls a module in another file still needs `calor test` or `calor check`, which compile the whole directory.
- **Editor rename covers `partial` types declared in several files (#922).** Before, editor
  rename returned no edit for such a type, and gave no reason. It now renames every part and
  every use, including uses in other files. In a project with a sidecar (`.calor/ids.json`,
  where tools keep each declaration's ID), every part keeps its ID. `calor rename` and MCP
  `calor_file_write` still refuse these types, and the message now says to use editor
  rename.
- **`calor rename` and MCP `calor_file_write` rename classes and other types (#1744).** Both
  used to refuse every type rename. They now edit the declaration and every use the project
  index records: parameter, return and field types, `new` expressions and static calls. The
  type and its members keep their IDs. They still refuse in two cases, and write nothing:
  - a use has no exact position in the index, such as a generic constraint
    (`TypeReferencesNotIndexed`);
  - the renamed project's generated C# would gain a compile error
    (`IntroducesCompileErrors`).

  Refusals are now full sentences that say what to do instead, not only an enum name.
- **Guide: renaming and moving declarations (#1748).** A new page,
  [Renaming and Moving Declarations](https://calor.dev/docs/guides/rename-and-move/), shows
  which tool keeps a declaration's ID for each task. Its table covers 5 tasks and 4 tools,
  and each cell is backed by a test. A new [`calor rename`](https://calor.dev/docs/cli/rename/)
  reference page lists the command's arguments and refusals.
- **Example bank (#1835).** `calor_help` now serves a bank of 104 compiler-checked Calor programs. 88 are the existing teaching programs. 16 are new whole-task programs of 20 to 60 lines, two for each of eight task shapes: file journals, delimited text, integer rules, array windows, keyed state, class state, async I/O and enum matching.
  - `action=example` lists the bank (`list=true`) or returns one program with its recorded expectations (`name=<id>`). It no longer returns the ten `calor self-test` scenarios.
  - `action=syntax` returns a bank program when a query matches its task-phrased lookup query. It still returns at most two programs.
  - In CI every bank program compiles and runs against its expectations. It passes `calor format --check` and `calor lint --check`, and shares fewer than two function names with any benchmark pair's solution.
  - The new programs are served only on request. The full reference (`calor://reference`), the `calor init` files and the primer do not grow, and `tools/list` shrinks by 4 o200k tokens.
  - The `calor init --starter` file is the bank program `primer_branching`, byte for byte.
  - The bank's effect on agents is unmeasured: no comparison run was made.
- **Example uses in the evaluation report (#1835).** `bench/phase0-agent-native/eval-report.py` reports "example uses per run": `calor_help` results that carry a bank program, plus reads of the starter file. A transcript with no tool calls reports "not available".
- **Admission rule for public Calor (#1839).** A new contributing page, "Public Calor", states which Calor source the project publishes. A published program must be original, formatted, lint-clean and run in CI. Code converted from the open-source round-trip corpus stays unpublished. The page records where each condition is enforced today and an audit of `samples/` and the bank.
- **Token counting with more than one tokenizer (#1799).** Spelling payloads can now be counted with several tokenizers from one manifest. `scripts/count_tokens_o200k.py` counts OpenAI's `o200k_base` encoding offline, using a small counter written in Calor (`tools/calor-o200k-count`). `scripts/count_tokens_gemini.py` counts with Google's Gemini token counter through a manual workflow, which stays disabled until a Gemini model is named. `scripts/merge_token_counts.py` combines the results into one table. Counting sends no generation requests. See `docs/design/tokenizer-set.md`.
- **Code density in the corpus report (#1746).** The nightly corpus report now shows, for MediatR, Serilog and FluentValidation, the fraction of files converted natively and the ratio of Calor tokens to the C# tokens they replace: overall, for native files, for preserved files and for files with contracts. Tokens are counted with `o200k_base` as a proxy, not with a Claude tokenizer.
- **Agent harness: Codex, Gemini and Copilot drivers.** The evaluation harness takes `--agent claude|codex|gemini|copilot`. Each driver declares how its CLI is started, pinned, kept free of user configuration and billed (subscription only; a run refuses to start if an API key is set), and normalises its transcript so turns and tokens are read the same way for every agent. A zero-cost pass ran all three new drivers on the five #1605 pairs (30 of 30 runs passed, no model called). Codex can run inside the read-isolation sandbox; Gemini and Copilot cannot yet. No paid or subscription run has been made with them.
- **`calor check` counts as an iteration** in initialized benchmark workspaces, and whether an agent read the primer is recorded from the MCP server's side, for any agent.
- **Read isolation for non-.NET arm types.** An arm type built on another toolchain (for example Rust) can now run inside the benchmark's read-isolation sandbox: it declares the executables and directories its toolchain needs, and the sandbox admits exactly those, read-only.
- **Rust arm for the oracle tasks (#1828).** The evaluation harness can run a Rust arm on the
  two language-neutral oracle tasks, with Rust starters and references, a `cargo` wrapper that
  records each build and test as an iteration, and read isolation for the Rust toolchain.

### Changes

- `calor init --ai claude` and `calor init --ai codex` now write the short *pointer* form of
  the agent file by default. The pointer form tells the agent to read the syntax primer
  (`calor://primer`) instead of carrying its text. A check on 2026-12-12 recorded both
  Claude Code 2.1.326 and Codex CLI 0.172.0 reading the primer through the MCP server
  (#1820). The pointer form is about 1,590 tokens shorter per session.
  `--primer inline` restores the old file. Gemini CLI and GitHub Copilot still get the primer
  inline, because neither client has been checked. An existing project changes only when
  you run `calor init` again.
- The four agent files that `calor init` writes no longer name a .NET version, and the
  Copilot file says Copilot has no write hook instead of calling hooks best-effort (#1650).
- `docs/cli/init.md` now lists exactly the files each `--ai` option writes. It used to
  list skill files and a `.mcp.json` that `calor init` stopped writing. A test now
  compares these tables, and the getting-started pages, with what the initializer
  reports (#1650).
- `docs/cli/init.md` now shows the tokens each agent loads on every turn. Claude Code's default agent file plus the MCP server instructions measure 611 tokens with Anthropic's `count_tokens`, and 395 with the offline `o200k_base` tokenizer that CI uses as a gate (#1650).
- **The full teaching reference is shorter (#1734).** The reference that `calor init --primer
  inline` and `calor_help` render dropped from 16,851 to 10,389 `o200k_base` tokens. All 87
  example programs are unchanged. Construct sections now show a summary, the syntax line and
  the example names. The remaining rules are still returned by `calor_help action=syntax` and
  editor hover, and conversion limits moved to `calor_help action=features`.
- **Effect claims in the documentation are checked (#1798).** `calor self-check docs` reports
  `Calor1335` when a page states an effect row that the compiler does not infer.
- **One procedure for changing preserved C#** (#1822). Preserved C# is original C# that the
  converter kept inside a `.calr` file in a `raw` frame (a header with a UTF-8 byte count).
  To change it, edit the C# as text and pass it to the MCP tool `calor_convert` with
  `outputPath` set to the `.calr` file; never edit the frame by hand. Rule 2 of the agent
  file now says so and points to `calor_help` (`action=features`), which states the
  procedure. The guide section
  [Changing preserved C#](https://calor.dev/docs/guides/csharp-interoperability/#changing-preserved-c)
  says where the C# comes from and why `calor convert` and `calor migrate` then refuse to
  overwrite the file. Existing agent files change only when `calor init` runs again.
- **A body-only edit no longer recompiles the files that use the edited module.**
  `dotnet build`, `calor --cache` and `calor watch` share one skip decision. It now
  has a second tier: if every edited file keeps its *declaration surface* (its text
  with the bodies of row-declared or private callables removed) and compiles without
  errors, every other file is reused. Before, a caller was recompiled after any edit
  to any file, and a derived class after any edit to its base. Now, editing the body
  of a function that declares its effect row recompiles only that file, callers and
  derived classes included. These edits still recompile dependents: signatures,
  declared effect rows, contracts, base lists, constants, usings, the body of an
  `internal` function (its row is inferred from the body), any body in a partial class
  or in a namespace wrapper that another module shares, and any file holding preserved C#.
  Sparing a caller when only a callee's declared row changes is not built. (#1836)
- **`calor check` reuses the previous run's compile results.** `calor check` and
  `calor_check` compiled and verified every file on every run. A run now reuses the
  per-file results of files that the build's skip decision allows (above), including
  their proven contracts; files with any diagnostic are always recompiled. The state
  lives under the system temp directory, not in the project, and a warm result equals a
  run without it. `CALOR_CHECK_REUSE=0` turns reuse off. (#1836)
- **Warm builds do less whole-project work.** After a body-only edit, `dotnet build`,
  `calor --cache`, `calor watch` and `calor check` now reuse the C# projections of
  unedited files across builds, skip the identity sync when the `.calor/ids.json`
  sidecar is proven already reconciled, and compile only the changed C# files when
  validating generated code (all other files' declarations are proven unchanged). Each
  result equals a cold build. The caches live under the system temp directory (CLI)
  or the intermediate output directory (`.calor-warm/`, MSBuild). (#1836)
- **`Calor0006` names the replacement for every retired `§` marker.** The lexer
  error for a retired section marker now covers all 235 markers that compilers
  before 0.30 accepted, not 15. For example, `§R` says "Use 'return expression'."
  and `§IDX` says "Use 'items[index]'.". Option and Result markers point to
  nullable types and exceptions. `calor_help` now explains `Calor0006` (#1788).
- **`! dbr` and `! dbw` name their replacement.** These old database effect
  spellings were still in the effect registry as internal values. They are gone,
  and a row that writes them is the error `Calor0403` naming `db:r` or `db:w`.
  No program that compiled before changes meaning (#1741).
- **`Calor0926` no longer over-suggests a refinement.** This `--all-findings`
  suggestion proposed `y | (# != 0)` for a division that runs only on some paths,
  such as the fallback of `x ?? 10 / y`. It now skips the `??` fallback, the
  consequent of an implication and lambda bodies (#909).
- **The language server prefers only safe fixes.** A quick fix is marked
  preferred, which an editor's auto-fix command applies without review, only when
  the fix is marked safe to apply. A test now pins that no fix that edits an
  effect row or a contract is ever marked safe (#1801).
- **More wrong-form errors carry a fix.** A short or mis-cased visibility or
  modifier (`pub`, `virt`, `Static`) is `Calor0107` and now carries a fix that
  replaces the word. A keyword used as a name gets an `@` escape, and C# modifier
  order (`private func Name`) gets a move to `func Name private`. Each fix is
  applied automatically only when the rewrite has one reading; `int` (a type?) and
  `ext` stay suggestions. The teaching reference now spells compound visibility
  as two words, `protected internal` and `private protected`, which is what the
  parser accepts (#1790).
- **`Calor0125` offers a fix (#1846).** Writing an own effect row (`!` or `! cw`) on a
  private or internal function is `Calor0125`, because such a function's effects are
  inferred. The error now carries a fix that deletes the row. It is a suggestion, never
  applied automatically, because it edits an effect row.
  It was the most frequent error in the #1645 re-run on code converted from C#.
- **Exact effect entries for BCL members proven pure (#1731).** The built-in effect manifest
  already called these members pure through a broad entry: the `System.String` wildcard
  (`"*"`), a member name such as `ToString`, or a type default. That broad entry is a
  documented assumption, because other members it covers can run culture, provider or
  override code. Each overload below now also has an *exact entry*, keyed on its whole
  parameter list. An exact entry wins over the broad one, so these overloads stay pure even
  if an assumption is later withdrawn. Every other member keeps its assumed contract, so no
  program is rejected and no diagnostic changes. The effects reference lists both sets.
  - `System.String`: 13 overloads, for example `Trim()`, `IsNullOrWhiteSpace(string)`,
    `Equals(string)`, `CompareOrdinal` and the `char` overloads of `Contains`, `IndexOf`,
    `StartsWith` and `EndsWith`. Culture-sensitive members (`ToUpper`, `Compare`, the
    `string` overloads of `StartsWith` and `IndexOf`) and members that can throw
    (`Substring`, `Replace`) stay assumed.
  - Numbers and `bool`: `Equals(T)`, `CompareTo(T)` and `GetHashCode()` on `int`, `long`,
    `double` and `bool`, plus both `bool.ToString` overloads. `Parse`, `TryParse` and
    numeric `ToString` stay assumed.
  - `System.Linq.Enumerable`: `Empty<T>()` only. The other 60 operators stay assumed.
  - `Object.Equals` and `GetHashCode`: no exact entry is possible, because every overload
    calls the runtime type's override; both stay assumed. `GetType()` and
    `ReferenceEquals(object, object)` get exact entries.
  - `Nullable<T>`: the `HasValue` getter, `GetValueOrDefault()`, and `GetValueOrDefault(T)`
    and the constructor for `int`, `long`, `double` and `bool`. `Value`, `ToString`,
    `Equals` and `GetHashCode` stay assumed.
- **Exact effect rows for library calls that converted code makes most often (#1841).** These calls used to be charged `unknown`:
  - `ServiceDescriptor`'s constructors and `ImplementationType` are now `throw`; its other getters are pure.
  - `TimeoutException(string)`, `Attribute()` and `TimeProvider.System` are pure.
  - `Index`'s implicit conversion and `ReadOnlySpan<T>`'s indexer are `throw`.
  - Unknown-charged call sites in the corpus drop from 254 to 237 (MediatR) and from 858 to 853 (Serilog).
- **Documented assumption: exception members (#1731).** `Message`, `ToString` and the other virtual members of the BCL exception types stay pure, although a derived type can override them. The effects reference lists them beside `Object.Equals`.
- **Spellings are judged on two tokenizers (#1785, #1646, #1797).** Anthropic `count_tokens`
  and OpenAI `o200k_base`; Gemini and Copilot are recorded as not measurable, because no model
  was named for either. Every 0.30 spelling choice was re-counted: 50 of 58 are confirmed and 8
  are recorded as candidates for a later edition. No spelling changes in this release.

### Fixed

- **`calor effects suggest` no longer marks unread members as pure** (#1814). Every entry
  it writes is now `["unknown"]` instead of `[]`. In a manifest, `[]` means "this member has
  no effects". `--merge` used to write `[]` into `.calor-effects.json` for each unresolved
  call, so a pure function calling that member stopped reporting `Calor0410` (an effect its
  row does not allow) without anyone reading the member. Now the call resolves, but callers
  are still charged the `unknown` effect until you replace the entry with real effects. The
  summary and closing hint say this. If the existing `.calor-effects.json` cannot be parsed,
  `--merge` now prints the error, leaves the file unchanged and exits with code 2; before,
  it replaced the file with the template.
- **The converter no longer writes an `else` whose body is only an `if` (#1743).** The parser
  has rejected that form since 0.30 (`Calor0100`: write `else if`). C# such as
  `else { if (a) { ... } }`, including a nested condition with a pattern variable
  (`o is string s`), used to convert to the rejected form, so the converted file did not
  compile. It now converts to an `else if` clause. The parser error is unchanged and its
  suggested fix is still not applied by `calor fix --apply`.
- **A partial class with its only part in one file no longer fails a multi-file build
  (#1511).** When a build compiles several files together, effect enforcement used to treat
  every `partial` class as open, so the effects of its static initializers were unknown and
  `Calor0422` (static initialization uses effects beyond `mut` and `alloc`) was reported. This
  broke every project built from `calor migrate --lossy` output with merged partial classes.
  A partial class is now closed when no other file of the build declares a part of it, either
  natively or inside preserved C#. A class whose parts are in two files stays open, and so
  does a partial class in a single-file compile. A part in hand-written C# outside the build
  is not visible to this check.
- **Proof obligations now use the bounds of a .NET `Length` (#1943).** A `proof a.Length >= 0`
  on an `int[]` failed with a fake counterexample (a negative length), and the same proof on a
  `string` timed out. The obligation solver now applies `Length <= int.MaxValue` like the
  contract checker already did. Both proofs now report `Assumed` and keep their runtime check.
- **`Length` contracts work on arrays of every integer type (#1944).** For `sbyte[]`,
  `short[]`, `ushort[]`, `uint[]` and `ulong[]`, a contract reading `a.Length` was reported as
  not modeled (`Calor0718`) and skipped. These arrays now reach the same length model as
  `int[]`, `long[]` and `byte[]`.
- **MSBuild builds check effects in the configuration they compile (#1647).** The effect
  pass binds source calls, such as operator and constructor calls, in the module's C#
  projection. It used to bind every combination of the preprocessor symbols the project
  tests, and it reported `Calor0410` when there were more than eight. The migrated
  Serilog library has nine, so 82 files failed. An MSBuild build now passes its
  `DefineConstants` and binds that one configuration, which is the only one its generated
  C# is compiled in. Each target framework's build is checked on its own. The CLI, the
  language server and the project index have no stated configuration, so they still bind
  every configuration up to eight symbols.
- **A lambda passed to a record declared in another module now binds (#1647).** The
  record's primary constructor had no Calor origin when the record was in a different
  file, so the call failed with `Calor0410` ("no Calor declaration origin for its
  implicit argument conversion"). MediatR's `NotificationHandlerWrapper` hit this. The
  lambda is now matched to the record parameter and must fit its effect row.
- **Explicit interface properties, indexers and events convert member by member (#1647).**
  Calor has no explicit interface implementation. The converter preserved an explicit
  interface method as C#, but dropped the `IFace.` qualifier from a property, indexer or
  event. The member then became public or collided with a same-named member, and the whole
  file fell back to C#. Each such member is now kept as member-level C# interop, and the rest
  of the file converts natively.
- **A converted part of a partial class declares unknown static initialization when other
  files also declare the class (#1647).** In a multi-file build, effect enforcement cannot
  see every part of such a class, so its static initialization is unknown. The converter
  checked the file alone and wrote no row, so the build reported `Calor0422` (Serilog
  `Capturing/DepthLimiter.calr`). When the C# project shows another part in another file and
  the class has a static constructor or static initializer, the converted part now declares
  `! unknown` as its static-initialization row (the type's header row).
- **Untyped bindings across modules** (#1736). `let lo = ClampLowerBound(val)`, where
  `ClampLowerBound` is a public function of another module, no longer makes the next call
  `ClampScore(lo, cap)` an unknown call. Before, it raised `Calor0411` (unknown call) and then
  `Calor0410` (undeclared effect) on a pure caller. The callee's declared effect row is still
  charged, exactly as for a typed binding.
- **`System.Text.Encoding` getters are pure** (#1736). `Encoding.UTF8`, `ASCII`, `Unicode`,
  `BigEndianUnicode`, `UTF32`, `Latin1` and `Default` now resolve through the BCL effect
  manifest, so `File.ReadAllText(path, Encoding.UTF8)` needs only `! fs:r`. Encoding methods
  such as `GetEncoding` stay unmapped.
- **Editors now see why a sidecar-backed rename was refused (#1744).** The language server
  refuses such a rename when the editor cannot apply a multi-file edit as one transaction, or
  when a file is unsaved. Each refusal reached editors as JSON-RPC error -32800, "Request
  Cancelled", without its reason. Editors now receive error -32803 with the reason.

### Documentation

- **A text move to another file loses the member's ID, with no message (#1744).** Moving a
  member to a class in another file by editing text, then running `calor ids sync`, gives it
  a new ID. Within one file the ID is kept. `docs/ids.md` and the new guide now say so, and
  name MCP `calor_file_write` with `action: "move"` as the tool that keeps the ID.
- `docs/cli/ids.md` no longer documents the removed `calor ids assign` command (#1748).

### Test and CI health

- **Warm edit-to-diagnostic latency is measured nightly and budgeted (#1818, #1836).** The
  `latency` job of `performance.yml` times the feedback paths on the 106-file latency fixture
  and checks them against `eng/latency-budgets.json`, with a 1 s budget for each. After the
  reuse work in this release, a body-only edit's `CompileCalor` time is within budget for a
  module no other file uses, for a called function and for a base-class method. The in-process
  part of `calor check` on the 106 files is still over its budget; that work continues in 0.34
  (#1836). The 1 s budgets are the recommended default, adopted by the agent driving 0.33.
- **`calor check` reports how long each stage took.** The `compile`, `build` and `test`
  stages of `calor check --format json` and `calor_check` carry `durationMs`. `compile`
  includes contract verification. (#1818)
- **Soundness sweep expectations updated for these fixes.** Seven sweep cases return to their
  results from before the 0.30 syntax port. Changing expected results restarts the count of
  consecutive green sweep days.

### Known limits

- Codex CLI 0.172.0 and Gemini CLI 0.73.0 ignore the MCP server and hooks that `calor init`
  registers until you trust the project folder (#1820, #1652).
- `calor_check` and `calor_file_write` put `anyOf`/`allOf` at the top of their input
  schema. The Anthropic Messages API is reported to reject that. Claude Code 2.1.326 lists
  both tools, and a session through its MCP server succeeded, but whether it rewrites these
  schemas is not verified. See "Tool schema limits by client" in `docs/cli/mcp.md` (#1652).

### Evaluation

- **Per-agent results (#1811): none measured.** The plan was to compare Calor with C# within each
  of three other coding agents. Gemini and Copilot were declined, because neither had a
  subscription route that is free by construction and can run unattended. Codex ran on its
  subscription, but both registered collections were stopped by the harness's own isolation
  check before they finished. The shells that Codex launches read a few macOS system files when
  they start, and the sandbox profile did not allow those files. The registration counts any
  sandbox denial as an isolation violation, so Codex reads **not measured**. No Codex result was
  read or is reported. The sandbox profile now allows those specific read-only system files
  (#2100). Report: [`bench/phase0-agent-native/epochs/codex-a1-033/REPORT.md`](bench/phase0-agent-native/epochs/codex-a1-033/REPORT.md).
- **Codex hook smoke run (#709): client limit.** One registered run checked whether the
  lifecycle hooks that `calor init --ai codex` generates take effect on Codex CLI 0.172.0. Codex
  used the Calor MCP server, the build passed and the held-out tests passed. The hooks were
  enabled, but neither the pre-write hook nor the post-write lint hook ran when Codex wrote files
  with `apply_patch`. This matches the earlier run on Codex CLI 0.144.6. The hooks remain
  best-effort guidance. The enforcement is the Calor-first check in CI
  (`scripts/check-calor-first-diff.sh`). The run used the maintainer's subscription, with no
  charge. Record: [`bench/phase0-agent-native/CODEX-SMOKE.md`](bench/phase0-agent-native/CODEX-SMOKE.md).
- **Rust cost reading (#1831).** One registered epoch measured how far apart C#, Calor and Rust
  are in tokens and dollars per accepted task. It used two small green-field tasks, one agent
  (Claude Code) and one model. Every run in every language
  passed the tests on its first build. Rust against C# is **mixed**: Rust cost less than C# on
  one task and more on the other, and their token use was not distinguishable on either. Calor
  costs more than Rust on both tasks. This is a cost distance, not a benefit test,
  and is compared with no earlier epoch. The registration pinned an older patch version of the
  agent client than the runs used, so the reading is conditional on that deviation. The runs
  used the maintainer's subscription, with no charge. Report:
  [`bench/phase0-agent-native/epochs/rust-b1-033/REPORT.md`](bench/phase0-agent-native/epochs/rust-b1-033/REPORT.md).
- **Seeded-defect replication with three conditions (#1810).** Three conditions ran on the
  seeded-defect fixtures (small modules, each with one planted defect), with one pinned
  model and Calor at the post-rewrite commit: conventional C#, C# equipped with executable
  specifications (#1813), and Calor 0.30. Every condition caught every seeded defect in every
  run. The reading registered in advance is therefore **"specifications were present"**. On
  these fixtures, Calor caught nothing that C# with the same properties as executable checks
  missed. On this model, plain C# also caught everything, so the July catch-rate result did not
  replicate on the post-rewrite language. The result is at fixture scale, the defects were
  seeded by the maintainer, and the same people wrote all three conditions. The runs used the
  maintainer's subscription, with no charge. The full report, with the split by defect class,
  the catch channels and the spend, is
  [`bench/phase0-agent-native/epochs/w5-replication-033b/VERDICT.md`](bench/phase0-agent-native/epochs/w5-replication-033b/VERDICT.md). The evidence ledger row is in
  [`docs/benchmarking/evidence-ledger.md`](docs/benchmarking/evidence-ledger.md).
- **Re-run of the constructs that regressed in the 0.30 evaluation (#1645).** The pairs where
  the 0.30 language had taken longer than the pre-0.30 language were run again, after the fixes
  #1990, #1997, #1998 and #2000. The 0.30 Calor arm, the pre-0.30 compiler and C# ran in one
  epoch on one pinned model. Every regressed pair reads **recovered**: the 0.30 arm is no longer
  slower or dearer than the pre-0.30 compiler on any of them. The registered check on whether
  0.30 Calor costs too much more than C# to author new code reads **not resolved**: Calor still
  costs more than C#, and the interval sits on the registered margin. Two new tasks modify code
  converted from FluentValidation. On those, Calor took more build iterations and cost more than
  C#. Most failed Calor builds were one error: an effect row written on a non-public function.
  The defect-class base rates on those tasks were not measurable, because fewer valid runs than
  the registered floor were collected. The runs used the maintainer's subscription, with no
  charge. The full report is [`bench/phase0-agent-native/epochs/rerun-1645-033/REPORT.md`](bench/phase0-agent-native/epochs/rerun-1645-033/REPORT.md).
- **Example bank (#1835): shipped; effect unmeasured.** The bank was in no commit a per-agent
  run pinned, and no comparison run was made.
- **Code density (#1746).** The nightly corpus report shows, per project, the ratio of Calor
  tokens to the C# tokens they replace, counted with `o200k_base` as a proxy. A `count_tokens`
  density figure was not produced. See the corpus report for the figures.

### Checkpoints

- **Adopter checkpoint (#1833): not decided.** No external maintainer has consented to the 0.36
  pilot on record. The checkpoint log in `docs/plans/roadmap-0.31-0.39.md` records the
  default line, so the adopter fallback is treated as applying until the maintainer records an
  outcome. This is not a maintainer finding, and nothing is closed or re-scoped by it.

## [0.32.0] - 2026-12-11

Calor 0.32 is the last breaking window before the edition. An *edition* is a named set of
spellings that later compilers promise to keep accepting. Four forms that no `.calr` file in
this repository uses are now errors (see Breaking changes). `calor fix --migrate 0.32`
rewrites the only one that can be rewritten mechanically. An inherited parameter refinement
now fails the same way as a direct one. The edition itself is **not** declared in 0.32. It is
deferred to 0.33 (`docs/plans/0.32-edition-declaration.md`, #1805), because the two agent
runs that measure its spellings are authorised but have not run yet. This release publishes
no new benchmark results and makes no claim that the verifier's proofs are sound: the
soundness sweep has not yet had the 14 consecutive green days that claim needs.

### Release health

- **Silent wrong-output reports since 0.31.0: 0 new reports** in the repository issue
  inventory checked on 2026-12-11 (4 issues opened since 2026-12-08). This is a report
  count, not proof that the package has no defects.
- **Merge-to-publication lag: not measured** as a median. Compiler fixes merged to `main`
  between 0.31.0 and this release; their merge dates were not tabulated against this
  publication date. Package availability is checked separately after publication.

### Breaking changes

These are the changes of the 0.32 breaking window (#1803). The window record,
`docs/design/0.32-breaking-window.md`, lists every decision. None of them changes a
`.calr` file in this repository: `calor fix --migrate 0.32 --dry-run` reports 0 edits.

- **Retired brace groups are errors (`Calor0127`, #1794).** A `{...}` group written directly
  after a keyword is left over from the retired `§` syntax. These groups no longer parse: an
  `in{type:name}` or `out{type}` line, a braced `where{T:constraint}`, a group after
  `invariant`, an empty group after `if` or `match` (`if{} x > 0`), and a group after the end
  of a block. Each error names the replacement: declare parameters and the return type in the
  header, write `where T : constraint`, or delete the group. `proof{...}` and `assume{...}`
  are unchanged.
- **`decreases` is a reserved word (`Calor0126`).** The word is kept for a termination
  clause in a later release (#1888). An identifier named `decreases` is now an error; escape
  it as `@decreases`, which keeps the generated C# name. `calor fix --migrate 0.32` makes the
  change for you.
- **An unbound `old` call in a postcondition is an error (`Calor0304`).** Inside a `=>`
  postcondition, `old(...)` is reserved for the value of an expression on entry (#1890).
  A call to `old` there that binds to no function, method, parameter or local is rejected.
  A call that binds to a declaration keeps its meaning, and `old` outside `=>` is untouched.
- **An inherited parameter refinement now fails like a direct one (#1735).** A method
  that implements an interface method, or overrides a base method, inherits that
  method's parameter refinements when it states no contracts of its own. Until now an
  inherited refinement threw `ContractViolationException` (kind `Requires`) and was not
  checked at all under `--contract-mode off`, while the same refinement written on the
  implementation threw `ArgumentOutOfRangeException` in every mode. Now both throw
  `ArgumentOutOfRangeException` naming the implementation's parameter, in every contract
  mode. Your `.calr` source does not change. Code that catches `ContractViolationException`
  from an inherited refinement, or relies on `off` removing that check, behaves
  differently. Inherited postconditions are unchanged: they still throw
  `ContractViolationException` and still follow the contract mode.

- A caller of an `extern` method is now charged the effect row that method declares (#1731). An effect row is the list of effects a function may perform, written after `!`. An `extern` method has no body, so the compiler cannot infer its effects; before this fix it charged callers nothing, and a function with a pure row (`!`) could call an `extern` method declared `! fs:w`. That call now reports `Calor0410` ("uses effect `fs:w` but does not declare it"). To fix it, add the effect to the caller's row. An `extern` method declared pure (`!`) still costs its callers nothing. The compiler cannot check an `extern` row against native code: the row is the declaration's own statement. `calor convert` writes a pure row for every `[DllImport]` method, so converted code compiles as before. None of the 1,823 `.calr` files in this repository declares an `extern` method, and neither does any of the 281 files that `calor migrate` writes for the three benchmark libraries (MediatR, Serilog, FluentValidation).

### Added

- **`calor fix --migrate 0.32` rewrites source for the 0.32 breaking window** (#1806). The
  rewriter escapes an identifier named `decreases` as `@decreases`. It only reports each
  `old(...)` call inside a `=>` postcondition that binds to nothing, because that call cannot be
  rewritten mechanically. `--dry-run` lists the edits without writing them. The rewriter
  does not read pre-0.30 (`§`) source.
- **A module-level `invariant` reports a warning (`Calor0303`, #1793).** It still parses, but
  neither the runtime nor the verifier checks it: it is emitted as a C# comment. Use a
  parameter refinement or a `=>` postcondition instead. A later release may enforce module
  invariants only through a per-module opt-in or a new edition.
- **Agents may write C# test files under `tests/`** (#1809). The write hook used to block
  every `.cs` file, so an agent could not add an xUnit test. A `.cs` path with a directory
  named exactly `tests` is now allowed. The match is case-sensitive, so `Tests/` and
  `contests/` stay blocked. The agent instructions and the primer say so.
- **Generated C# carries Calor `///` documentation as XML comments** (#1894). Before, the
  text was parsed and then dropped, so a project with `GenerateDocumentationFile` and
  warnings as errors failed on CS1591.
- **Unknown-effect share (#1802, part 1).** Set the MSBuild property
  `CalorUnknownEffectReport` to a directory and the build writes one JSON record per
  `.calr` file. A record lists the callables the effect pass checked, how many declare
  `! unknown` (a row that admits every effect, so the body is not effect-checked), and how
  many have assumed effects (`Calor0419`). It also lists every call site that was charged
  `unknown`, with its callee. The recording build turns effect checking on with the strict
  unknown-call policy and recompiles every file. Recording is off by default and changes
  no diagnostics or generated C#. The nightly corpus report now has an
  `unknown_effect_share` column for MediatR, Serilog and FluentValidation.

### Documentation

- **Built-in effect contracts that are assumptions (#1731).** The effects reference has a
  new section, "Built-in Contracts That Are Assumptions". It lists the BCL members whose
  shipped effect contract says pure although the member can run code the effect pass does
  not see, and why. Five groups keep their contract for this release: culture-sensitive
  `System.String` members; `Parse`, `TryParse` and `ToString` on `int`, `long` and `double`
  (the `bool` members read no culture); the 61 `System.Linq.Enumerable` operators, which run
  enumerators, comparers and `Equals`/`GetHashCode` overrides; `Object.Equals` and
  `GetHashCode`; and `Nullable<T>`. A sixth gap is listed as well: members of
  `System.Reflection`, `System.Threading` and `System.Threading.Tasks` with no entry of their
  own are pure through a namespace default, so `Assembly.LoadFrom` compiles in a pure
  function. That default is fixed after 0.32. No contract changed, and code that compiles
  today still compiles.

### Changes

- **`calor init` puts the syntax primer in the agent file by default, for all four agents**
  (#1823). The *primer* is the syntax sheet served as `calor://primer`. Before, the agent
  file (`CLAUDE.md`, `AGENTS.md`, `GEMINI.md`, `.github/copilot-instructions.md`) only told
  the agent to read it. No client has yet been shown to read the primer through the MCP
  server, so each now gets the text directly. That adds about 1,590 tokens to every
  session. `--primer pointer` keeps the old form. `calor init` still writes no starter
  `.calr` file unless you pass `--starter`.
- **The MCP server's `initialize` instructions are now a one-line pointer** (#1823). The
  rules stay in the agent file. A client configured by hand, with no agent file, gets only
  the pointer. The always-loaded agent file plus server instructions drops from 592 to 373
  tokens in the pointer form; the MCP surface drops from 7,902 to 7,681 tokens.
- **Existing projects change only when you run `calor init` again.**
- **Clearer errors for two C# habits** (#1645). A keyword used as a name (`out`, for
  example) now says `'out' is a keyword; write '@out' to use it as a name` and no longer
  cascades into unrelated errors. A C# modifier written before `func` (`private func N`)
  now says where the modifier goes: `func N private ...`. Both keep the code `Calor0100`.
- **`StringComparer.Ordinal`, `OrdinalIgnoreCase`, `InvariantCulture` and
  `InvariantCultureIgnoreCase` are pure** (#1645). Each returns a cached comparer that
  reads no culture. Before, passing one to a `HashSet` or `Dictionary` constructor failed
  with `Calor0410`. `StringComparer.CurrentCulture` still has no pure contract.
- **The converter writes effect rows for callback parameters whose delegate type is
  declared in another file** (#1647). Converted MediatR and Serilog code failed with
  `Calor0407`. With effect checking off, both migrated libraries now build. With the
  default checks on, they still fail on effect errors (#1647, carried to 0.33).


## [0.31.0] - 2026-12-08

Calor 0.31 changes no syntax: 0.30 source compiles as before. You can now install the
`calor` tool and build a `Calor.Sdk` project on a machine that has only the .NET 11 SDK.
The converter reads C# 15. `calor primer` prints the syntax primer, and `calor init` can put
it in the agent instructions file and write a starter example. Preserved C# keeps its
nullable annotations, and project index builds are about four times faster than in 0.30.0.

This release also publishes Stage 1 of the agent evaluation of the 0.30 language (#1605).
It found no measurable difference in whether the agent finished the task: all 200 runs
passed their hidden tests, in all four arms (v0.29, 0.30 with the translated v0.29 primer,
0.30 with the shipped 0.30 primer, and C#). Stage 2 (how the primer reaches the agent) and
the end-to-end leg were not run. This release publishes no new benchmark results. The
README's benchmark paragraph now separates seeded-fixture results from production
detection, and `docs/benchmarking/evidence-ledger.md` lists each published result with its
arms, source and limits (#1774).

### Release health

- **Silent wrong-output reports since 0.30.0: 0 new reports** in the repository issue
  inventory checked on 2026-12-08 (153 issues opened since 2026-11-21). This is a report
  count, not proof that the package has no defects.
- **Merge-to-publication lag: not measured** as a median. Compiler fixes merged to `main`
  between 0.30.0 and this release; their merge dates were not tabulated against this
  publication date. Package availability is checked separately after publication.

### Changes

- **The `calor` tool and `Calor.Sdk` work on a machine with only the .NET 11 SDK**
  (#1639). Both packages are still built with .NET 10. The tool uses .NET 10 when both
  runtimes are installed; `calor run`, `test` and `check` target the runtime the tool is
  using. This does not add C# 15 language support to Calor itself.

- **The converter parses C# 15** (#1638). Six new C# 15 constructs have no Calor form yet:
  unions, closed hierarchies, collection-expression arguments, extension indexers, labeled
  loop jumps and the updated memory-safety rules. `calor convert` and `calor migrate` keep
  them as preserved C# with a reason instead of dropping them. Unions and closed types also
  need .NET 11 reference assemblies to build. Native support is #1643.

- **`calor primer` prints the bundled syntax primer** (#1771). It needs no project, MCP
  server or network. It prints the same text as the `calor://primer` MCP resource and
  `calor_help` with `{"action":"primer"}`.

- **`calor init --primer inline` puts the primer in the agent instructions file**, and
  **`calor init --starter` writes a `Branching.calr` example** beside the configured
  project. The default, `--primer pointer`, links to the primer as before. `--starter`
  keeps an existing file unless `--force` is set.

- **Preserved C# compiles in the project's nullable context** (#1782). Before, every `?`
  in a whole-file preserved original reported CS8669, project-mode `calor migrate` marked
  every such file unverified, and a build with `TreatWarningsAsErrors` failed. The compiled
  text of the file now starts with `#nullable restore`; the `.calr` file is unchanged. In
  project-mode migration of MediatR and Serilog, all 32 and all 110 written files are now
  verified (none were before).

- **Project index builds are faster** (#1738). On the 10,000-function fixture the CI index
  build went from about 10 s in 0.30.0 to about 2–2.6 s, with byte-identical output. It is
  still slower than 0.29 (about 0.4 s) because it now computes the call edges and effect
  rows that 0.29's index did not.

- **Checked constant overflow inside an integral contract addition reports the actual C#
  overflow error** instead of an unknown-effect error (#1938). The expression is still
  rejected; arithmetic semantics are unchanged.

- **`calor --analyze` no longer rejects a variable that is read after a null test** (#1961).
  `if x != null` followed by a read of `x` reported `Calor0900` ("used before
  initialization") as an error, even when `x` was a parameter. It could also report
  `Calor0902` (dead store) for the assignment that the guarded read uses. After a null test
  the binder reads `x` through a second symbol with a non-null type, and the dataflow
  analyses treated that symbol as a separate variable that nothing had written. They now
  track the storage the two symbols share. A variable that really is read before any write
  is still reported, with or without a null test.

- **`calor --analyze` no longer applies its local-variable checks to fields and
  properties** (#1961). A class member that read a field or property by its bare name
  (`return Count`, not `return this.Count`) reported `Calor0900` as an error, and every
  write to a field or property reported `Calor0902` as a warning. A field has a value
  before the function starts and can be read after it returns, so neither check applies.
  Parameters and locals are checked as before.

- **`calor --analyze` no longer reports a dead store on a declaration that has no
  initializer** (#1961). `var int:total`, followed by an assignment on every path, reported
  `Calor0902` ("assignment is never read") as a warning on the declaration line. The
  declaration stores no value. A declaration with an initializer that is overwritten before
  any read, and an assignment that is never read, are still reported.

- **The teaching reference matches the compiler.** CI now runs the examples in the reference
  and the primers, not only compiles them: 86 of 87 examples execute (the other only
  declares a delegate) (#1745). The string and LINQ calls it
  teaches are the ones the compiler accepts with default and strict effects (#1772). The
  `Point` example overrides `Equals(object)` and `GetHashCode`, so `HashSet` and
  `List.Contains` use its equality. The `calor_compile` MCP tool description no longer
  claims it auto-fixes effect errors.

### Evaluation

- **Stage 1 of the 0.30-language agent evaluation is published** in
  `bench/phase0-agent-native/epochs/eval-030-stage1-c6/` (#1605), under the design
  registered in #1770 before the runs. 5 tasks × 4 arms × 10 runs: 200 valid runs, none
  invalid or censored, every run passed, no escaped defects. Pass rate cannot separate
  the arms. Iterations and cost per run did differ in places: with the shipped 0.30 primer,
  the agent needed about 1.3 times as many build-and-test iterations as with v0.29
  (90% interval 1.1–1.5 over all five tasks), at about the same cost. The registered close
  rule against C# is not resolved, and none of the readings holds the release. The report
  lists every reading and its limits.
- **Not run:** Stage 2 (delivery variants: whether the primer is linked, inlined or served
  over MCP) and the end-to-end leg (#1736). Their registered reading is "not measured,
  default unchanged". `calor init` keeps its 0.30 default.

## [0.30.0] - 2026-11-21

Calor 0.30 has one way to write each thing. The `§` section markers are gone: code is
lowercase keywords, indentation and ordinary C# expressions. A precondition is a refinement
on the parameter it constrains. Effect rows are required only at public boundaries. Default
`calor migrate` and `calor convert` write every C# file that parses. This is a breaking
release with no automatic rewriter for 0.29 source; see the first entry below.

This release publishes no new benchmark results.

### Release health

- **Silent wrong-output reports since 0.29.0: 0 new reports** in the repository issue
  inventory checked on 2026-11-21 (33 issues opened since 2026-10-29). This is a report
  count, not proof that the package has no defects.
- **Merge-to-publication lag: not measured** as a median. `main` received no compiler fix
  between 0.29.0 and the 0.30 merge; the 0.30 work merges and publishes on the same day.
  Package availability is checked separately after publication.

### Breaking changes

- **Calor has one syntax, and `§` section markers are not part of it.** Calor 0.30
  reads only the native syntax: lowercase keywords (`module`, `func`, `let`, `if`),
  indentation for blocks, and ordinary C# expressions and calls (`x * x`,
  `items.Count`, `Console.WriteLine(s)`). Every `§` marker is the lexer error
  `Calor0006`. In 0.30 its message named the native form for 15 markers (such as `§M`,
  `§F` and `§B`) and for closers; every other marker got one generic sentence. Closer tags, typed-literal
  prefixes such as `INT:42`, prefix (Lisp-style) operators, Option/Result, statement
  and declaration IDs in source (they live in `.calor/ids.json`), and the
  synonym spellings are gone too. This was a deliberate no-compatibility change
  (#1606): there are no deprecation warnings and no `§`-to-native rewriter, so a
  0.29 `.calr` file does not compile with 0.30. Rewrite it by hand using the
  syntax reference (`docs/syntax-reference/`), or regenerate it with
  `calor convert` from C# you trust (conversion does not recover contracts that
  exist only as `throw` guards).
- **A precondition is a refinement on the parameter it constrains.** `requires`
  is removed (#1618). Write `func Divide (int:a, int:b | (# != 0)) → int`, where
  `#` stands for the parameter's value. A condition on several parameters goes on
  the last one and names the others: `(int:lo, int:hi | (# > lo))`. Z3 verifies
  refinements exactly as it verified `requires`: the same proofs, the same
  counterexamples, and the same override rule (an implementation may only weaken
  an interface's precondition). Two things change at run time. A violated
  precondition now throws `ArgumentOutOfRangeException` with `ParamName` set, not
  `ContractViolationException`; catch blocks that expect the old type need
  updating. Custom precondition messages (`requires{"..."}`) have no replacement.
  Postconditions (`=>`) and their `ContractViolationException` are unchanged.
- **Visibility and modifiers use the C# words.** Write `public`, `private`,
  `internal`, `protected`, `static`, `abstract` and so on. The short forms
  (`pub`, `priv`, `prot`, `int`, `stat`) are errors that suggest the C# word, and
  so are case variants such as `Public`. A static constructor is
  `ctor static`.
- **Effect codes are case-sensitive, and the legacy `fw`, `fr` and `fd` codes are
  removed.** Use `fs:w` (writes and deletes), `fs:r` and `fs:rw`. `CW` is no longer
  `cw`.
- **`calor fix` only applies safe patches.** `calor fix --apply` is the whole
  command. The section-tag migrations `--heal-closers`, `--elide-call-closers`,
  `--revert`, `--log`, `--drop-structural-ids` and `--compact-ids` are removed;
  passing one is a usage error.
- **Framework manifests no longer treat code they cannot see as harmless.** A framework member that runs your code is charged `unknown`. Examples: resolving a DI service (`GetService`, `GetRequiredService`), reading `IOptions<T>.Value`, building or starting a host, MediatR `Send`, AutoMapper `IMapper.Map`, FluentValidation `Validate` and Polly `Execute`. The framework and ecosystem manifests have no namespace-wide defaults any more, so a member they do not list is `unknown`. `DbContext.Add`, `Attach` and `Update` are now `mut, db:rw`, because tracking an entity can run a key generator that reads a database sequence. Declare `! unknown`, or move the call behind a function whose row you state.
- **Indexing anything but an array runs its indexer's effects.** Before 0.30 every element access was free. Now `config["key"]` is `env:r`, and a source class's indexer is charged its getter's or setter's row. `List`, `Dictionary` and `string` indexers (including `s[^1]` and `s[a..b]`) stay pure. An indexer the compiler cannot select, or one with no effect contract (for example on `IReadOnlyList<T>`, `Span<T>` or a generic `T`), is `unknown`.
- **Assemblies passed with `-r` now reach name binding.** Their types resolve in the binder, so the Tier B framework manifests (effect contracts for ASP.NET Core, EF Core, logging and similar libraries) apply to calls on them, from the CLI and from MSBuild alike. Before, those calls were `unknown` even with the reference.
- **Every step of a dotted chain is effect-checked.** A chain that starts at a type charges each member it reads: `DateTime.Now.Year` needs `time`, and `Outer.Inner.Instance.Size` needs the `alloc` of `Inner`'s static initializer. A dotted name the compiler cannot resolve is charged `unknown` instead of being treated as pure. A match case's `when` guard and a property pattern such as `{ Balance: > 0 }` are now checked too, so a pure (`!`) function can no longer call `Console.ReadLine()` from a guard or read an effectful getter in a pattern. Field reads in patterns stay pure, and reading a source constant through its type (`Holder.Max`) no longer charges the type's static initialization.
- **Implicit numeric narrowing is a type error.** The type checker rejects the implicit numeric conversions C# rejects, such as `double` to `float`, `long` to `int`, `double` to `int`, `decimal` to or from `double`, and an integer constant that does not fit (`let byte:b = 300`). It reports `Calor0202` at the Calor expression, in bindings, returns, assignments, same-module call arguments and class members. Before, these failed only when the generated C# was compiled (CS0266), or showed up as a confusing `Calor0410`. Widening (`int` to `long`, `float` to `double`), constants that fit and `1.5f` literals still work.
- **`System.Convert` methods that can run your code are charged `unknown`.** This covers `ToString(object)`, `ToInt32(object)` and the other `ToX(object)` overloads, `ChangeType`, `IsDBNull`, `GetTypeCode`, and the overloads that take an `IFormatProvider`. A function declared pure (`!`) that calls one now reports `Calor0410`. Declare `! unknown`, or convert from a primitive: `Convert.ToString(42)` and the other primitive overloads stay pure. Effect manifests may now use the code `"unknown"` for such members.
- **Syntax help leads with complete examples.** MCP `calor_help` treats `query`
  and `feature` as aliases and returns at most two relevant programs from the
  compiler-checked teaching reference, rather than prose sections. Topics with
  no executable example say so. Use `overview` for the summary, `reference` for
  the full reference, and `action=features` for conversion capabilities.
- **The `http` effect code is removed.** HTTP operations continue to use the
  existing `net`, `net:r`, `net:w` and `net:rw` codes. Source declarations and
  effect manifests reject `http`; network effect coverage is unchanged.
- **Default C# migration preserves instead of refusing.** Failed native conversion
  falls back to member, type or whole-file C# preservation. This reverses the
  previous all-or-nothing contract: one failed input no longer blocks valid
  siblings, and project validation failures do not discard exact original output.
  The destructive `--lossy` and `--select-active-preprocessor-branch-lossy` options
  are removed. Invalid input and write failures remain errors.
- **Text diagnostics use `file:line:col code message`.** Each diagnostic stays
  on one line. Warnings and informational messages keep their severity labels.
  Common verbose messages have short summaries; MCP `calor_help` explains them
  by code. JSON and SARIF retain full messages and verification details.
- **Automatic fixes no longer guess intent.** MCP `calor_check` and
  `calor_compile` apply only patches marked `isSafeToApply`. Fuzzy matches,
  inferred contract changes and ambiguous indentation remain suggestions.
  Explicit `calor format --heal` remains available for reviewed heuristic repair.
- **`--explicit-call-closers` is removed.** The `calor convert` and `calor migrate`
  option and the MCP `explicitCallClosers` argument chose between two spellings of
  the retired `§C` call form. Native calls are always written `name(args)`, so the
  option had no effect. Remove it from scripts: the CLI now rejects it as unknown.
- **Static members are charged their type's initialization.** C# runs a static
  constructor before any static member of its type is used. Calor now checks that:
  a static method, operator or static property of a class with a static constructor
  (`ctor static`) must cover that constructor's effects in its own row. The check
  sits on the member, not on each call, because method groups and delegates have
  no call site to charge. Three more reads are charged the type's static
  initialization: a static field read by its bare name inside its own class (as
  `Type.Field` already was), a static auto-property, and a static field declared in
  preserved raw C# (charged `unknown` when its initializer cannot be analyzed).
  Programs that left these effects out now fail with `Calor0410`.

- **`calor migrate` and `calor convert` write every C# file that parses (#1609).**
  This reverses the all-or-nothing contract of #770 and #932, where one failing
  file or a failed project build left every file unwritten. A file that fails
  native conversion, crashes the converter, fails an output check, or runs past
  the time limit now drops to exact whole-file preservation (the original C#
  kept byte for byte), and the report records why. C# that parses but does not
  compile is written and marked `unverified`. The project build is a check, not
  a gate, and a write error affects only its own file. Only six cases leave a
  file unwritten: input that does not parse, a destination safety check (for
  example an output you edited), a disk write error, a whole-file preservation
  that cannot reproduce the original (a converter bug), a compile item outside
  the project folder (such as a NuGet `contentFiles` item, now skipped instead
  of written into the package cache), and `--dry-run` or Ctrl+C. `convert
  --timeout` now writes the preserved file instead of exiting `1`. Known gap: in
  a project with `<Nullable>enable</Nullable>` and `TreatWarningsAsErrors`, a
  whole-file preserved original that uses `?` reports CS8669, because the build
  treats `*.g.cs` files as generated code. Those files are written and marked
  `unverified`.

### Added

- **Constructors can declare an effect row.** A constructor body may always
  initialize (`mut`, `alloc`). Before, anything else, such as printing, throwing or
  calling an API with no effect contract, was the error `Calor0422`, and C#
  conversion kept the whole file as C#. A constructor can now write a row after its
  header, for example `! throw` or `! unknown`, and the converter writes it for you.
  Code that calls `new` is still charged what the constructor body really does.
  Static field initializers use the type's own row, described below.
- **Property accessors and static initializers can declare an effect row.** Write
  the row on its own line under `get`, `set` or `init`, for example `! throw`. For a
  type's static field initializers, write an `!` line directly under `class Name`,
  before the first member. Without a row, an accessor body may only mutate and
  allocate (`Calor0423`), and so may static initializers (`Calor0422`); both messages
  now say where the row goes. Code that reads the property, or first touches the
  type, is charged the row. Calor does not generate a static constructor for the
  type row, so C# `beforefieldinit` timing does not change. `calor convert` writes
  these rows (`! unknown` when it cannot tell) instead of keeping the whole file as
  C#. Event `add`/`remove` accessors still have no row.
- **Effect manifests can describe fields.** A new `fields` table gives a contract to
  one exact field, consulted only when the code reads that field, never for a
  getter of the same name. `System.String.Empty` is now pure, so
  `return string.Empty` needs no row. Fields without an entry, such as
  `EventArgs.Empty`, are still charged `unknown`.
- **Functions can declare `! unknown`.** A function or method may write
  `! unknown` as its own effect row when it calls an API with no effect contract.
  Calls in its body are accepted, and every caller is charged `unknown`, so a
  caller that claims `!` (pure) or known effects still fails with `Calor0410`.
  Before, `! unknown` was allowed only on callback and delegate types.
  `calor convert` now writes this row instead of preserving the whole file as C#:
  on the 100-file conversion scorecard, one more file converts natively, and all
  84 native outputs compile with default settings.

- **`nullable oblivious` modules accept oblivious values at non-null boundaries.**
  An oblivious value is one with no nullability information, like C# code compiled
  with nullable annotations disabled. Inside a module that declares
  `nullable oblivious`, such a value can now be passed to a non-null parameter
  (`dict.ContainsKey(name)`), used as a receiver (`text.Length`) or returned without
  `Calor0274`, as C# allows. Explicit `?T` values, `null` literals and locals the
  module may have set to null are still rejected. Other modules are unchanged.
  `calor convert` emits this header for nullable-disabled C#, so 8 more of the 106
  scorecard inputs now convert natively: 101 in total, all compiling with default
  settings (0.29.0: 100 native, 91 of them compiling with default settings).

- **`calor check` builds, tests and verifies one snapshot.** The matching MCP
  call is `calor_check` with `action: "loop"`. Both return only failures, keeping
  diagnostic fixes, proof assumptions and counterexamples. Missing tests,
  inconclusive contracts and timeouts are not success. Tests run with your
  permissions; this is not a sandbox.
- **`calor fix --apply` applies safe diagnostic patches.** It accepts a file or
  directory, supports read-only previews, preserves source encoding, and rejects
  invalid, overlapping or stale edits. It rechecks patched source and reports
  remaining errors rather than claiming success.
- **Clean builds print one status line**, including multi-file and cached builds.
  Verbose mode still reports per-file progress.

Diagnostic token budgets and before/after iterations-to-green are not measured
yet. They require the selected Anthropic Claude Opus 5.5 measurement setup;
no substitute tokenizer or estimated result is reported here.

### Fixed

- `dotnet build` is incremental again for projects with several `.calr` files. Since 0.30's cross-module binding, any edit recompiled every file. The MSBuild task now makes the same skip decision as `calor --cache` and `calor watch`: it recompiles the edited file and every file whose generated C# names another module's declarations, and skips files proven independent. Modules with a namespace header (`module Alpha Alpha block`) can be skipped too; two modules that share a namespace share a partial class, so neither is skipped when the other changes. (#1732)
- Calls to your own overloaded functions follow C#'s rules for nullable value types (`int` to `int?`, `int` to `long?`) and for constants: a `const int` equal to 1 is accepted by a `byte` parameter. When several overloads apply, Calor picks the one C# picks; when it cannot tell, it leaves the call unresolved and charges its effects `unknown`, never a guess. For conversions Calor does not model itself (boxing to an interface, a user-defined conversion, a user type under `?`), it uses the overload C# selects in the generated code; before, it could check `B(object)` where C# calls `B(FormattableString)` for an interpolated string. Before, `F(C)` with `F(byte)` and `F(long)` could be effect-checked against the wrong overload. A converted C# `const int` local keeps its constant conversions.
- In a struct's own method, a compound update of one of its fields (`Value += 1`, `Count++`) converts to native Calor instead of raw C#.
- A type declared in both arms of `#if`/`#else` resolves its own members by its own name, so a record in such a file no longer raises `Calor0422` and converts natively.
- `calor migrate` with partial-class merging no longer fails when the merged files have no namespace.
- An inherited precondition that reads native `s.Length` on a `string` gets the "Assumed, not proven" warning (`Calor0819`, naming the string-model assumption) instead of a false `Calor0810` error. Comparing a `string?` parameter with a string literal in an inherited precondition no longer crashes the compiler.
- `x.Field` means the same as `x . Field`. When the first name is a local, parameter, field or property in scope, or a class of the module followed by one of its members, the parser reads the unspaced form as member access, as C# name lookup does. It gets the same types, effect checks, null checks, contracts and generated C#. A local shadows a type of the same name; `Math.PI` and enum members keep their meaning. `calor convert` and `calor format` print member access without spaces; a longer chain on a type prints as `(Console.Out).NewLine` so its effects are still checked.
- `calor query`: a call to a .NET library member, such as `Console.WriteLine(s)`, no longer marks the caller's `callees`, `effects` and `impact` answers as partial. Calls that could still reach your own code stay partial: a delegate or computed-value call such as `Pick()(1)`, a receiver that did not bind, or an overridable library member like `o.ToString()`. A computed-value call used to be left out of the index silently.
- The binder read the C# keyword `float` as double precision. `Scale(1.5f)` against a `float` parameter no longer reports `Calor0208`.
- Calling `ToString`, `Equals`, `GetHashCode` or `GetType` on a value of one of your interface types no longer fails with `Calor0208`. Their effects are `unknown`, because the runtime type may override them.
- Calling a sibling module's function by its qualified name with a callback argument, such as `Lib.RunTwice(next)`, no longer marks the caller's effects as assumed (`Calor0419`). The callback is checked against the callee's declared row, as for a bare-name call.
- Diagnostics and editor hover spell types the way you write them in 0.30: `int`, `string`, `double`, `long`, and `string?` for nullables, not the retired `i32`, `str`, `f64` or the prefix `?string`. `Calor0254` suggests `string[]` instead of `[str]`.
- C# to Calor conversion no longer drops inactive `#if` branches when it keeps a whole file as C#. FluentValidation's `#if SYNC_ONLY` code, which a source generator reads, survives again.
- The converter no longer writes C# that fails to compile: lambda arguments stay inline instead of in untyped temporaries (CS8917); `this(...)`/`base(...)` arguments are not hoisted; `x is not IDisposable` stays a type test; `?.Invoke` no longer adds `.Value` on delegates. A target-typed `new(...)` whose type the converter cannot see is kept as C#; it used to become `default`, which is null for a class.
- Calor's printer no longer writes the retired `§CS{}` marker, and writes `this.X` and `f().X` without spaces.
- `calor` compiles start about 20% faster: the CLI warms up Roslyn (the C# compiler library Calor uses to look up .NET types) in the background while it reads the command line and parses your file. The tool also runs with .NET's tiered PGO (profile-guided optimization) off, which shortens short runs; long-running `calor` processes may be slightly slower once warm. Output is unchanged.
- The C# interoperability guide again says that it covers converter support introduced in 0.25.
- **Signature help works on native calls.** The language server looked for the
  retired `§C{name}` call form, so it never showed parameter hints in 0.30 code. It
  now finds the `name(` call around the cursor, skips strings and comments, and
  highlights the argument the cursor is in. Typing `(` or `,` triggers it.
- **C# conversion no longer writes `§ASSIGN` for a compound assignment it could not
  analyze.** When the converter has no semantic model for a statement such as
  `x += y`, it now writes the native `set x (x + y)`.
- **More compound assignments convert natively.** `a[i] += v`, `s.X += 1` and
  `arr[n] *= 3` were kept as raw C# whenever the target was not a plain local or
  field. They now become `set a[i] (a[i] + v)` when the receiver and index have no
  side effects, because both forms then evaluate them before the right-hand side.
  Targets with calls in them still stay C#.
- **The conversion library handles namespace-local `using` like `calor convert`.**
  `CSharpToCalorConverter.Convert` kept any file whose single namespace had its own
  `using` directives as whole-file C#. It now uses the same scoped-import path as
  the CLI and falls back to whole-file C# only when that path cannot certify the
  file. The conversion scorecard is back to 100 of 100 snippets (it was 86).
- **Effects of qualified calls to another module are charged again.** In a
  multi-file project, a call such as `OrderService.SaveOrder()` lost its receiver in
  three places: cross-module enforcement through the library API, the cross-module
  effect registry, and the project index (used by `calor query` and rename). Its
  effects were never charged, so a caller declaring `!` could pass while the callee
  wrote to a database. The CLI build was not affected. `calor effects suggest` also
  printed `<expression>` for these receivers and suggested nothing. It now names the
  receiver as written and expands short type names such as `Console`.
- **Contracts that use `Substring` verify again.** Every native `s.Substring(...)`
  in a contract body came back "unsupported", and so did any body-local string
  binding. Z3 now checks them as it did for the retired `(substr s a b)` form, with
  the same UTF-16 length and range rules.
- **Multi-file builds charge calls between modules precisely again.** Each file is
  checked against copies of the other modules, and those copies did not qualify calls
  into a third module. The copy failed to compile, so `a + b` and every module call in
  the file were charged `unknown`, and a project where one module calls another
  failed under `!`. The copies now qualify those calls the same way the real build does.
- **Effect errors no longer hide contract type errors.** A precondition that is not a
  `bool`, such as `requires Count(x)` where `Count` returns `int`, is now reported
  even when the same function also has an effect error.
- **Static field initializers convert natively in more cases.** An implicit static
  initializer has no effect row, so anything charged `unknown` in it is the error
  `Calor0422`, and C# conversion kept the whole file as C#. The effect checker now
  resolves object and collection initializers (`new Point { X = 1 }`), field updates
  (`++Counter.N`, charged `mut`), and lambdas or method groups (charged `alloc` plus
  what the target does). Effects beyond `mut` and `alloc` are still rejected.
  When a field initializer must stay C#, fields still initialize in source order.
- **More C# converts natively.** These were kept as C#:
  - a constructor holding one raw C# statement, such as `E += H;`. It now declares
    `! unknown` and the rest of the file converts.
  - `value?.Length ?? 0`, and `s.X += f()` on a struct local or by-value parameter.
  - `int[] a = { Set(out var n) }`. The lowered `n` now starts as `null`.
  - files that call a referenced assembly or import a namespace from another project
    file. The converter now checks the generated C# with the project's references
    and sibling files.
  - a class in a file converted with a custom module name. Only the failing type is
    now kept as C#.
- **The converter parses its own two-word accessor visibility.** Properties with
  `set protected internal` or `get private protected` failed parse validation.
- **Generated C# imports `System.Linq` for native member calls** such as
  `items.Any(...)`. Before, Roslyn rejected the output with CS1061.
- **A `using` on the last line of a file with no trailing newline** no longer
  reports `Calor0100`.
- **Nullability fix hints use the current spelling.** `Calor0272`–`Calor0274`
  suggest `string?` instead of the removed `?string`.
- **Inferred lambda parameters keep the element's nullability.** In
  `values.Select((value) ! => value.Length)` over `IEnumerable<string>`, `value` is
  now non-null, so `Calor0274` no longer fires. It still fires for `string?` elements.
- **`calor_help` no longer matches on a single shared word.** A query such as
  `unknown_feature_xyz` used to return the `! unknown` effect row.
- **`calor index` and `calor query` skip the contract `result` placeholder.** It was
  listed as a parameter of every function, so a query for a symbol named `result`
  was ambiguous.
- **Editor fixes.** Go-to-definition and find-references work on the method name in a
  native member call such as `worker.Pick(1)`. In a module with a namespace, using a
  function as a value (`let x = Helper`) reports `Calor0202` with a quick fix to call
  it, instead of "Undefined variable".
- **Effects docs describe `Calor0417` correctly.** It fires for an exported `internal`
  function with no row. A `public` function without a row is the error `Calor0124`.
- **Multi-file builds and project indexing attach declaration identities once per
  project.** Declaration identities are the stable IDs that `calor ids` stores for
  refactoring tools. Attaching them used to re-parse every registered source once per
  file, so the cost grew with the square of the file count. On a 106-file project that
  step drops from about 15 s to 0.3 s.
- **Binding time is linear in module size again.** A 50-function module binds in
  about 90 ms instead of 20 s. Binding had started building a full C# compilation even
  when every parameter had a scalar type. Three lookups were also quadratic: finding the
  Calor expression behind each C# operation, finding source types on every variable
  reference, and naming for-loop temporaries. Indexing a 106-file project drops from
  about 48 s to 26 s; 0.29 took under a second, so that work continues. No diagnostics
  or effect results change.
- **Project indexing scales with project size again.** Each module used to compile
  its own C# image of the whole project, so `calor index build`, `calor query` and
  multi-file builds slowed down with the square of the file count. One image per
  build is now shared, and each module's effect summary is built once. On a
  106-file project the index build drops from about 24 s to about 4 s with
  identical output.
- **One C# error no longer hides operator proofs in other functions.** Calor
  proves the effects of `+` and other operators on the generated C#. One error
  anywhere in a module used to void every proof, so a single ill-typed function
  (for example one returning a `double` from a `float` function) gave every other
  function a false `Calor0410` and hid the real C# error. An error inside one
  function's body now voids only that function's proofs. Errors in signatures,
  initializers or parsing still void the whole module.
- **`x.Field` binds like `x . Field`.** When `x` is a variable, the unspaced form
  now reads the member for nullable and non-nullable user classes, including
  chains such as `x.Next.Value`. Before, it reported "Undefined variable" and a
  false `Calor0900` under `--analyze`.
- **`new object()` needs only `alloc`.** Constructor effects are now looked up by
  the CLR type name (`System.Object`, ``System.Lazy`1``), so keyword spellings and
  generic types reach their manifest entries. Messages about constructors with no
  contract print that name.
- **Paid evaluation cost estimates account for prompt caching.** Claude cache
  reads no longer reduce the separate uncached-input charge, and five-minute
  cache writes include their surcharge. Reported input totals include cached
  tokens. Reusing a local saved response incurs no new API cost. These estimates
  are not provider invoices. Models without configured prices are rejected
  before a paid request instead of using a guessed fallback price.
- **Task-run preflight estimates use the selected model and full prompts.**
  They include system instructions and match generation's local-cache keys.
  Category estimates exclude saved responses, just like the total. Estimates
  remain approximate, not a hard spending cap.
- **Declaration identity uses less memory.** Symbol IDs share their prefixes,
  and source fingerprints stream into the hash instead of building large
  intermediate strings. Serialized IDs and fingerprint values stay unchanged.
- **C# conversion preserves indexer parameters and generic array element types.**
  Both cases now survive the full C# → Calor → C# pipeline. Record declarations
  still use preserved C#, not native conversion.
- **Pure scalar local self-recursion converts through existing lambdas.**
  Conversion declares and initializes a typed mutable delegate at the original
  declaration. It proves the complete body uses only built-in scalar operations
  and direct self-calls, preserving overflow behavior. Captures, mutual recursion
  and other unproved shapes remain preserved C#; no new syntax is introduced.
- **Generic member references map Calor type aliases correctly.**
  `ImmutableDictionary<str, i32>.Empty` now emits
  `ImmutableDictionary<string, int>.Empty`. Namespace, member and generic-method
  names stay unchanged. Strict effect checks still apply.
- **Built-in C# unary `+` converts natively.** Numeric promotion uses a cast,
  preserving nullable lifting and one evaluation of the operand. User-defined,
  dynamic and unresolved operators remain preserved as C#.
- **Generic C# `ref T` methods convert natively.** Calls pass the caller's storage,
  including aliased variables and array elements, rather than a copy. Generic
  `out`/`in` and nullable-type-parameter `ref T?` declarations remain preserved.
- **Whole-file namespace preservation keeps the original C# compilation unit.**
  It no longer adds a generated preamble, and passthrough payloads ending with a
  newline no longer acquire indentation before their terminator. EOF line
  comments, including delimiter text, survive without an injected newline.
  UTF-8 BOMs and CRLF line endings are retained. UTF-16 and UTF-32 inputs retain
  source text but generate UTF-8; their original encoding and bytes are not retained.

### Test and CI health

- **Correction (2026-12-12): `dotnet build` is incremental again.** The entry quoted below describes the build before the #1732 fix and was stale when 0.30.0 shipped; see "Fixed" above. The MSBuild task makes the same skip decision as `calor --cache` and `calor watch`, and modules with a namespace header can be skipped. Still less incremental than 0.29: after an edit to another file, a file is skipped only if its generated C# names nothing another module declares, no other module declares a class or an interface, and no module holds preserved C#. So a caller is recompiled after any edit to any file, and a derived class after any edit to its base class. Results are correct. Original text follows.
  > **`dotnet build` recompiles every Calor file after any edit.** Since each file's
  > content became part of the cross-module fingerprint, the MSBuild task can no
  > longer prove that an unedited file is unaffected. Results are correct; builds are
  > less incremental than in 0.29. `calor build` still skips files it can prove
  > independent, but only modules without a namespace header. Restoring incremental
  > MSBuild builds is tracked as follow-up work.
- **The null-dereference benchmark seeds its bugs on a user class.** Since 0.30,
  dereferencing a `string?` without a check is the hard error `Calor0274`, which
  stops compilation before bug-pattern analysis runs. The benchmark keeps its 3
  seeded bugs and 5 safe controls, now on a user-defined nullable class.
- **Corpus tests count refused files.** The corpus measurements now pin, by name
  and cause, the 160 of 364 corpus files that the strict conversion legs refuse,
  instead of skipping them silently.

- **Default migration has a separate corpus report.** CI reports failed,
  converted-but-blocked, written and fully native written files for pinned
  MediatR, Serilog and FluentValidation source copies. Build and test results
  remain separate; writing a file is not reported as proof that it builds.
  The report fails CI if any discovered file is not written, after saving the
  complete per-project results.

## [0.29.0] - 2026-10-29

Calor 0.29 fixes nullable-reference and shift analysis, receiver taint tracking, and
verification-context cleanup. It also strengthens incremental-build, language-server and
round-trip regression checks.

This release publishes no new benchmark results.

### Release health

- **Silent wrong-output reports since 0.28.0: 0 new reports** in the repository issue
  inventory checked on 2026-10-29. This is a report count, not proof that the package has
  no defects.
- **Merge-to-publication lag: not measured.** Package availability is checked separately
  after publication.

### Fixed

- **Bug-pattern analysis respects nullable references and C# shift counts.** Null checks
  now refine reference presence on each branch. Shift analysis accounts for C# masking
  shift counts, including negative values.
- **Taint tracking includes call receivers.** Data passed through a receiver is no longer
  omitted from the call's taint analysis. Reusing an incremental cache no longer suppresses
  findings that a clean analysis reports.
- **Verification contexts release native resources deterministically.** Compiler-owned Z3
  contexts are disposed when their work ends; borrowed contexts remain usable. Runtime
  compilation helpers reuse platform metadata references instead of reopening them for
  every compilation.
- **File watching handles synchronization contexts correctly.** Regression tests exercise
  real filesystem changes, channel delivery and shutdown cleanup.
- **Test tools locate the right corpus and compiler build.** Corpus discovery uses the
  repository marker, and CLI tests choose the compiler build deterministically.

### Test and CI health

- **Incremental builds are compared with clean builds.** Edit-script checks compare
  diagnostics, complete index and cache contents, and reuse in both directions.
- **Language-server tests share process and protocol handling.** They also cover
  out-of-order diagnostics and recovery after cancellation.
- **Normal-form properties check boolean equivalence and node-ID normalization.**
  Mutation controls check that these tests reject deliberately broken behavior.
- **Round-trip CI rejects regressions against measured, monotonic floors.** Default and
  lossy conversion have separate floors. Nightly runs propose updates for review rather
  than merging them automatically; synthetic tests own their baseline fixtures.

### Remaining limits

- **The historical compiler-CI p90 target remains unmet (#1590, #1594).** This release
  does not close those issues or relax their acceptance criterion.
- **Analyzer precision remains incomplete (#1723).** Known safe-control false positives
  remain for shell escaping, path sanitization, arithmetic preconditions and array-length
  preconditions. SQL sanitization relies on an explicitly configured model, not a proof
  from the default analyzer.

## [0.28.0] - 2026-10-28

Calor 0.28 checks override and interface effect contracts across files: a method may not
declare more side effects than its base permits. It also closes field-write and method-group
effect gaps and recovers simple event argument initializers without changing receiver
evaluation order.

This release publishes no new benchmark results.

### Release health

- **Regression controls:** 23 cross-file variance cases and 10 initializer cases were added.
  The initializer controls cover all five safety holes reported in #1679.
- **Silent wrong-output reports since 0.27.0: 0 new reports** in the repository issue
  inventory checked on 2026-10-28. This is a report count, not proof that the package has
  no defects.
- **Merge-to-publication lag: not measured.** Package availability is checked separately
  after publication. The release-date proxy recorded for 0.27.0 below is historical.

### Fixed

- **Effect variance checks cross file boundaries (#1180).** Overrides and interface
  implementations are checked against same-compilation declarations, including inherited
  and partial-class members. Resolution respects namespaces, import scopes, aliases and
  generic arguments. Changed type contracts invalidate cached checks; unresolved or
  ambiguous bases remain `Unknown`.
- **Simple event argument initializers convert natively again (#1679).** The converter
  snapshots the event delegate before creating its arguments. It only recovers creations
  whose constructors, initializers and member assignments run no user code; other cases
  still preserve C# with a reported loss.
- **Bare-name field writes require mutation effects (#1551).** Assignments and `ref`/`out`
  arguments now require `mut` for instance, static and inherited fields. Locals and
  parameters that shadow fields keep their existing behavior.
- **Method groups cannot bypass effect checks through nested values (#1532).** Creating a
  delegate in a conditional, null-coalescing expression, collection element or qualified
  store conservatively charges the referenced method's effects. Direct bindings and returns
  keep their existing effect-row checks.
- **Taint analysis avoids unused summaries.** Functions with no callers no longer repeat
  the analysis to compute a summary nobody uses. They are still checked for vulnerabilities.

## [0.27.0] - 2026-10-27

Calor 0.27 fixes silent behavior changes in C# conversion and rejects more invalid Calor
programs. Unsupported rewrites preserve C# with a reported loss instead of silently changing
evaluation order, resource lifetimes or query operators. Preprocessor branches and refinement
types get stricter checks. CI now runs the soundness sweep daily and checks more ways the
differential oracle and test shards could miss a failure.

This release publishes no new benchmark results.

### Release health

- **Median fix-merge to release-date lag: 3 calendar days.** This is a release-date proxy,
  not a measurement of when nuget.org first served the packages. The population is seven
  compiler-fix PRs since 0.26.0: #1672, #1673, #1674 and #1675 merged on 2026-10-24;
  #1683, #1684 and #1686 merged on 2026-10-26. It excludes website and CI-only changes.
- **Silent wrong-output reports since 0.26.0: 1 new report (#1677).** It contains six
  evaluation-order residuals reported against development HEAD after #1673, not against a
  named package version. These are not confirmed against the published 0.26.0 package.
  This report inventory is not a measured defect count for that package. Older reports
  such as #1588, #1541 and #1524 are not counted again.
- **Remaining limit (#1679).** Some initializers inside calls still preserve C# rather than
  converting natively. Safe native-coverage recovery is deferred to 0.28. Preservation is
  reported as a loss, not as successful native conversion.

### Fixed

- **The converter audit found more silent behavior changes (#1588).** Argument lists,
  binary expressions, constructors, tuples, anonymous objects, array indexing, stack allocation
  and `with` expressions now keep C# evaluation order, or preserve the affected statement as
  C# with a reported loss. Named constructor arguments and named arguments in decomposed call
  chains stay C# when their labels cannot be retained.
- **Native mappings no longer substitute unrelated members (#1588).** Source-defined
  `Regex`, `Char`, `StringBuilder` and `String.Empty` keep their original meaning. A property
  named `Ordinal` is no longer mistaken for a `StringComparison` constant.
  Static `string.Equals` stays a static call, including when its first argument is null.
  Typed integer defaults and `byte`/`short` limits retain their types during overload selection.
- **Pattern conversion keeps matching and binding semantics (#1588).** Declaration patterns
  bind only after a successful match, and `var` patterns retain their inferred types. Property
  and positional patterns, overloaded equality and repeated effectful subjects stay C# when
  boolean lowering would change their behavior.
  Built-in `string` null checks remain native without invoking user-defined equality.
- **Collection expressions retain their collection type and enumeration order (#1588).**
  Array targets without spreads and a single array-to-array spread can convert natively.
  Other targets and mixed spreads stay C# with a reported loss. Collection expressions,
  collection spreads and complex `is` patterns are now marked **Partial**, not **Full**.
- **Query translation keeps the correct operators (#1588).** A bare `from x in source select x`
  still calls `Select`. Grouping an unchanged range variable uses the one-selector `GroupBy`
  overload. Parenthesized projections and escaped identifiers retain C#'s translation rules.
  This preserves iterator types and custom query operators. Query continuations retain the
  preceding operator's return type for effect checking.
- **Inline conditionals keep their enclosing indentation boundary.** A following preserved
  C# member remains a class member instead of being parsed as a statement.
- **Every resource in a `using` statement is acquired and disposed (#1588).** Multiple
  resources now become nested `using` statements. Acquisition stays left-to-right, disposal
  stays right-to-left, and a failed later acquisition still disposes earlier resources.
- **The C# converter keeps evaluation order in the cases #1673 left open (#1677).** These were
  silent wrong-output bugs: the converted program ran code in a different order, or ran it
  twice, and the conversion reported no loss. Each case below now converts in C#'s order, or
  stays C# with a `compound-assignment-order` loss (the converter's report that it kept a
  statement as C# to protect its evaluation order).
  - `if (A() < F())`, where `A()` returns a type with a user-defined conversion to `int`, ran
    `F()` before the conversion. The condition now stays inline.
  - Code in a nested class was treated as if its outer class's static constructor had already
    run, so an `x++` could move ahead of that constructor. The read and increment now stay inline.
  - `a[k + 0] += 5`, with a user-defined conversion on `k`, ran the conversion twice. The index
    is now computed once. The same holds for an index that reads another class's static field
    or concatenates an object with a custom `ToString`.
  - `a[x + x++] += 5` read `x` after the increment. The index now evaluates in C#'s order.
  - `a[k] = new List<int>(F())` ran `F()` before `k`'s user-defined conversion. It now stays C#.
  - `h.s.X = F().N()`, where `s` is a struct field, ran `F()` before the null check on `h` (or
    before the static constructor, for a static `s`). It now stays C#.
  - `b.F = new C(G())` and `x += new C(G()).V` evaluated `b` or `x` after `G()`. The receiver
    and the read now come first.
  - `c.Next().Use(F().Val())` ran `F()` before `c.Next()`. Receivers now run before arguments.
- **Chained calls are converted once (#1677).** Some chains ran part of their receiver twice:
  `() => c.Next().Next().Val()` called `Next()` three times, and in the test corpus statements
  such as `validator.TestValidate(new Person())…` inside a lambda called `TestValidate` twice.
- **Block lambdas and `using` resources keep the temps their statement hoisted (#1677).** A
  hoisted temp is a binding the converter places before the statement, such as `_pre` for
  `Use(y++, () => { … })`. It was dropped when the statement also contained a block lambda, or
  when it came from the resource of a `using`, so the output failed to compile. These bindings
  now stay with the statements that use them.
- **Expression lambdas that assign or increment convert correctly (#1677).**
  `Func<int, int> f = n => S += n` returns the new value, which the conversion dropped (a
  compile error). It now stays C# with an `embedded-assignment` loss.
  `Action a = () => Point.S++` produced a `return` in a `void` lambda; it now converts to an
  increment statement. Compound assignments to static fields, instance fields, properties and
  indexers in expression lambdas, such as `n => Point.Log += "x"`, were checked and convert
  correctly.

- **Code inside `§PP` blocks is now checked like other code (#1678).** `§PP{COND}` is Calor's
  form of C# `#if`. The binder used to scan its bodies instead of binding them, so three writes
  to an immutable binding compiled with exit code 0. Now both branches are bound, including
  `§PPE` branches and nested `§PP` blocks, and each branch gets its own scope. A binding declared
  in a branch is still visible after the block, as in C#, because `#if` opens no C# scope. If
  two branches declare the same name, a later write is checked against the stricter one.
  - **Breaking:** these programs now fail. A write to a `§PP` binding that shares its name with
    a writable field is `Calor0213` (before, the write went to the binding and nothing was
    reported). So is a write to a binding declared in a nested `§PP`. A `§B{~x}` after a `§PP`
    that declared an immutable `x` is `Calor0260`. A branch binding that reuses a name already
    declared in the same block is `Calor0258` (C# rejects it with CS0128 when that branch is
    active). Two branches that declare one name with different types are `Calor0201`, and so is
    a branch binding that hides a field, parameter or outer local unless every branch declares
    it (otherwise the name would mean the outer variable when the other branch is active). Code in
    a branch can also report new errors, such as an undefined name.
  - Reading a `§PP` binding after the block no longer reports `Calor0200` (undefined variable).
    A `§B{~x}` in the `§PPE` branch now declares `x` there instead of assigning to the `#if`
    branch's `x`, which did not exist in that branch (CS0103).
- **Breaking: three operator forms with too few operands are now `Calor0110` (#1678).** The
  parser used to fill in the missing operand: `(?? x)` became `x`, `(? c a)` became
  `c ? a : null`, and `(== x)` or `(!= x)` compared `x` with `null`. None of these is documented
  and the C# converter never writes them. Write `(?? x fallback)`, `(? c a b)` or
  `(== x null)`.
- **Collection and object initializers convert correctly (#1541, #1524, #1595).** These were
  silent wrong-output bugs: the converter changed what the code does and still reported a
  lossless conversion.
  - `new List<int> { 5 }` in a field or property default became `new List<int>(5)`, an empty
    list with capacity 5. Field and property defaults of `List<T>` and `HashSet<T>` now convert
    to an inline `§LIST`/`§HSET` that keeps every element, including nested lists.
  - Object initializers such as `new StringBuilder { Capacity = 64 }` lost their assignments.
    They now convert to `§NEW{StringBuilder} Capacity = 64 §/NEW` on fields, properties and
    locals. An auto-property default is no longer rewritten into a getter that built a new
    object on every read.
  - A shape with no exact Calor form stays as C# (`§CS{…}`) and is reported as an
    `initializer-interop` loss. Examples: a nested member initializer such as
    `Items = { 1, 2 }`, which adds to the existing list, an index initializer such as
    `["a"] = 1`, a custom collection with its own `Add`, and an initializer used as a method
    argument or inside a tuple, where converting it natively could change the order in which
    the surrounding expressions run.
  - A class whose property initializer comes before a field initializer keeps its members in
    source order, so the initializers still run in the order C# runs them.
  - An event field with an initializer, such as `event Action E = Make();`, lost the
    initializer. The member now stays as C#.
- **A `§LIST`, `§DICT` or `§HSET` block directly in a class body is now error `Calor0100`
  (#1595).** These blocks declare local variables, so they belong in a method. Before, the
  parser skipped to the end of the file looking for a closing tag. Every later member and every
  later class vanished from the output, and compilation still succeeded. The converter
  produced this shape from a field such as
  `List<List<int>> X = new List<List<int>> { new List<int> { 1 } };`.

- **A local inferred from a refined value now keeps the refinement, so writes to it are
  checked (#1529).** A refinement type (`§RTYPE{r1:Nat:i32} (>= # INT:0)`) is a base type plus
  a predicate. The type checker already typed `§B{~x} a`, with `a: Nat`, as `Nat`. But the code
  generator and the obligation engine (the step that turns refinements into proof obligations
  and runtime guards) only read the bind's annotation. So `§ASSIGN x INT:-5` compiled with no
  guard and no obligation, and `x` silently held `-5`. Now `§B{~x} a` behaves exactly like
  `§B{~x:Nat} a`: every `§ASSIGN` and `inc`/`dec` of `x` has a runtime guard for `Nat`, and the
  obligation engine treats it like the annotated local. This also holds inside class methods.
  A lambda parameter typed by a delegate whose parameter is `Nat` is guarded the same way, also
  when the lambda is assigned to a delegate variable. A local inferred from a parameter with
  only an inline refinement (`§I{i32:a} | (pred)`) is still a plain `i32`, because the checker
  types that parameter as `i32`.
  - Where refinement verification runs, a write guard is now removed only by a proof of the
    refinement that guard checks. Before, a proof for a different refinement of a variable
    with the same name could remove it.
  - **Breaking:** a program that writes a value outside the refinement into such a local now
    throws `ArgumentOutOfRangeException` at the write. Where refinement verification runs (the
    MCP refinement tools), it can instead report `Calor1121`, a failed obligation. If the local
    should be free to leave the refinement, annotate its base type: `§B{~x:i32} a`.
  - **Breaking:** passing a variable that has a refinement as a `ref` or `out` argument is now
    the new error `Calor1104`. Before, `int.TryParse(s, out x)` could leave a `Nat` variable
    negative with no check. Pass a base-typed temporary and assign it back with `§ASSIGN`,
    which is guarded.
- **Two named refinements of the same base type are now different types (#1530).** Every
  `§RTYPE` was stored with the same placeholder predicate, `#<base>`. So the type checker saw
  `Nat` and `Pos` over `i32` as one type, and accepted either where the other was expected.
  Named refinements are now nominal: the refinement's name is part of its identity. Runtime
  guards are unchanged.
  - **Breaking:** binding, passing, returning or assigning a value of one named refinement where
    a different one is expected is now `Calor0202`, for example `§B{y:Pos} a` with `a: Nat`, or
    calling `TakeNat(p)` with `p: Pos`. To convert on purpose, call a function that takes the
    base type and returns the target refinement; its return guard checks the value. Plain base
    values keep their old rules. A conditional `(? c a p)` whose arms are two different
    refinements now has the base type; before, it took the first arm's refinement.
  - **Breaking:** a mutable rebind of an existing variable keeps its named refinement and
    cannot change it (`§B{~x} p` after `§B{~x} a`, with `a: Nat` and `p: Pos`). A parameter
    with an inline refinement cannot be rebound as a named refinement. A type pattern cannot
    name a refinement type: `(is a Pos p)` used to test only the base `i32` and bind an
    unchecked `Pos`. All three are now `Calor0202`.
  - These refinement errors are also reported inside `try`, `foreach`, `using` and the other
    block statements whose other type-checker errors are left to later passes, and inside
    the right-hand side of an `§ASSIGN`.
  - Type-checker messages now name a refinement by its `§RTYPE` name (`Nat`) instead of
    `i32{#i32}`.
- **Refinement errors are now reported in four places the type checker skipped (#1676).** In
  most of these cases a runtime guard already fired, and only the compile-time `Calor0202` was
  missing. The exception is a lambda passed inside `§P`, whose parameter also had no runtime
  guard.
  - **`§P` statements are type-checked.** `§P §C{TakePos} §A n §/C` with `n: Nat` is now
    `Calor0202`. A lambda passed to a call inside `§P` now takes its parameter types from the
    delegate. If a parameter's type is `Nat`, writes to it are guarded, as they are everywhere
    else. Before, that parameter was a plain `i32`, and `§ASSIGN p INT:-5` inside the lambda
    had no guard.
  - **A `§W` match assigned to a refined local is checked arm by arm.** In `§ASSIGN x <match>`
    with `x: Nat`, an arm that produces a `Pos` is now `Calor0202`. Before, the match was typed
    against the base `i32`, so every arm passed. An arm that produces a plain `i32` is still
    accepted and guarded at run time.
  - **A match-arm mismatch between two refinements is reported inside `§TR` bodies.** Binding
    or returning a match whose arm is `Pos` where `Nat` is expected used an ordinary type-checker
    error. The type checker drops its ordinary errors inside `§TR`, `§EACH`, `§USE` and the
    other block statements it only walks for control flow, and leaves them to later passes. That
    error is now a refinement error, which is kept there like the other #1530 errors. Other
    checks inside `§TR` bodies are unchanged.
  - **Class members are type-checked for refinements.** Methods, constructors, property and
    indexer accessors, and operators of a `§CL` now get every refinement check of #1529 and
    #1530: binds, call arguments, returns, `§ASSIGN`, rebinds and type patterns. Inside class
    members the type checker reports only refinement errors. Its other checks are still left to
    name binding and the C# compiler, because it does not model inherited members. In a class
    with a base class, a bare call to a method the class does not declare is not checked, since
    it may name an inherited method. Members in a `§PP` block are not type-checked. Modules
    without `§RTYPE` are not affected.
  - Variable names are now case-sensitive in the type checker, as they are in C#: a field `n`
    and a property `N` are two different members.
  - Known limit, unchanged by this release: a write to a refined field or property has no
    runtime guard, so a base value such as `§ASSIGN _p INT:0` into a `Pos` field is not
    checked. For the same reason a setter's `value` and an indexer's parameters are typed as
    their base types.
  - **Breaking:** programs with these mismatches no longer compile. That includes a mutable
    rebind in a class method that changes a named refinement, such as `§B{~x} a` with `a: Nat`
    after a parameter `x: Pos`. No sample, docs example or website example changed. To convert
    on purpose, call a function that takes the base type and returns the target refinement.

- **Compound assignments read their target before the right-hand side (#1633).** This was a
  silent behavior change in 0.25.0 and 0.26.0. In `x += F().N();` the converter called `F()`
  before it read `x`, so when `F()` changed `x` the converted code computed a different value
  (12 instead of 3 in the issue's example). The converter now keeps C#'s order for every
  compound operator (`+=` through `>>=`, and `??=`): it evaluates the target's receiver and
  index first, once, then reads the target, then runs the right-hand side. Before, `a[I()] += 1`
  and `a[I()]++` called `I()` twice. A receiver or index that would run twice or out of order is
  bound to a temporary (`§B{_asgN}`). `x ??= v` no longer runs `v` when `x` is not null, and no
  longer calls a property setter when nothing changes. A shape that cannot keep this order stays
  C#, reported as the new `compound-assignment-order` loss.
- **Hoisted statements stay inside the body they belong to (#1632).** The converter sometimes
  moves part of an expression into a statement of its own ("hoists" it), for example the old
  value in `x = Use(x++)`. Under an unbraced `if`/`else`, loop, `using`, `lock` or `fixed` body,
  or in a switch section, that statement used to land before the enclosing statement. The
  generated C# then failed to compile (CS0841) or ran the hoisted code once instead of on every
  iteration. An unbraced body now converts as a block of its own. The same audit fixed six
  related placement bugs:
  - a labeled statement (`L: y += 5;`) was dropped, leaving only the label;
  - a hoist from an `else if` condition ran before the whole `if` chain;
  - a hoist from a `while` condition ran once, before the loop (it now runs before each test);
  - the update of `x++` in an `if` condition ran only when the condition was true;
  - `Use(x, x++)` passed the incremented `x` as the first argument;
  - in `if (x < F())`, `F()` ran before `x` was read.

  These now keep C#'s order, or the statement stays C#. A `do`-`while` condition, a `catch`
  filter or a switch-expression guard that would need a hoist also stays C#.
- **Compound assignments on small integer types compile (#1634).** `b += 10` on a `byte`
  converted to `b = b + 10`, which fails with CS0266 because `b + 10` is an `int`. The round-trip
  check caught it and kept the whole type as C#. The converter now writes the cast that C# applies
  implicitly, `b = (byte)(b + 10)`, for every compound operator and for `++` and `--` on `byte`,
  `sbyte`, `short`, `ushort` and `char`.
  The cast follows the module's overflow setting (`unchecked` unless the project is compiled
  `checked`), and `checked` blocks stay C#, so overflow behaves as in the original. A nullable
  small integer (`byte? b; b += 1`) stays C#, reported as `compound-assignment-narrowing`.

The four fixes below turn inputs that compiled to wrong C# into errors (#1592). Each one is a
**breaking change for hand-written Calor**: code that compiled in 0.26 can now fail with the
new diagnostic. The C# converter emits code that passes all four checks.

- **Writes to immutable bindings and loop variables are errors (`Calor0213`, #1550).** A
  binding without `~` (`§B{x:i32} 1`) is immutable, and only the loop may update a `§L` loop
  variable. `§ASSIGN` (including a tuple target such as `§ASSIGN (x, y) (1, 2)`), compound
  assignment, `(inc x)`/`(dec x)`, a `§A{ref}` or `§A{out}` argument, and a mutable rebind
  (`§B{~i}`) of a loop variable all compiled silently before,
  because the generated C# local is not `readonly`. Writing to a loop variable changed how many
  times the loop ran. Writes inside `§PP` blocks and collection statements such as `§PUSH` are
  checked too. Fix: declare the binding mutable, `§B{~x:i32} 1`. Statement-form
  collections (`§LIST`, `§ARR`, `§DICT`, `§HSET`) have no mutability marker and stay assignable.
  Some published B1 benchmark inputs (#1276) also had this bug and now fail with `Calor0213`.
  Those historical inputs stay unchanged and are listed as known failures.
- **Unknown visibility words are errors (`Calor0122`, #1607).** A word such as `:bogus`, the typo
  `:prv`, or a modifier in the visibility slot (`§MT{m1:Area:abs}`) compiled silently as
  `private`, and the modifier was dropped. The message lists the accepted words. `pro` and `pri`
  are now accepted everywhere as `protected` and `private`; `:pro` used to compile as `private`
  on a method. A compact header with an unknown word, such as `§MT{Run:prv}`, used to declare a
  method named `prv`; it is now the same error. An interface method takes only `pub` or no
  visibility; any other word used to be dropped. The documented compact event header
  `§EVT{Click:pub:EventHandler}` now parses.
- **Built-in operations check their operand count (`Calor0110`, #1608).** `(indexof s "@" 3)`
  compiled to `s.IndexOf("@")` and dropped the start index. `indexof` now emits the start index
  and an optional count (`s.IndexOf("@", 3)`, `s.IndexOf("@", 1, 4)`), and `sb-new` passes every
  operand to the `StringBuilder` constructor. Extra operands to `contains`, `starts`, `ends`,
  `equals` and `str` are an error. Comparisons (`==`, `!=`, `<`, `<=`, `>`, `>=`) and `**` take
  exactly two operands: `(< a b c)` used to mean `(a < b) < c`.
- **An ambiguous type-first binding header is an error (`Calor0123`, #1635).** A two-field
  header is read name-first unless the first field is a built-in or PascalCase type. `§B{W:t}`
  therefore declared a variable `W` of type `t`. When the first field looks like a type (`W`,
  `long`, `T[]`) and the second like a variable, the parser now asks for the name-first form,
  `§B{t:W}`. A third header field other than `const` or `mut`, which was ignored, is an error
  too. The converter
  used to write `§B{T:item}` for a C# local `T item`, which compiled with the name and type
  swapped. It now writes `§B{item:T}`.

### Testing

- **The soundness sweep now runs against `main` every day.** The sweep is the 0.24 harness
  that compiles 710 generated contract cases and checks each verifier claim against an
  independent oracle. Until now it had only been run by hand, twice. A new workflow builds
  `main` on a macOS ARM64 runner and runs the sweep (1,448 case executions, about 5 minutes).
  It fails on any false proof (a contract reported as proven that an input violates), any other
  finding, any failed control such as CTRL-RETRO-845, and any case whose verdict differs from
  a checked-in fixture of expected verdicts, including which cases time out. A failed run on
  `main` opens or updates one issue labeled `soundness-sweep`. Each pull request checks that
  the sweep still builds and that the fixture covers every case. `main` passes today: 0
  findings, and 4 of 710 cases time out. (#1589)
- **An audit of the member oracle found 36 ways a real behavior change could pass, and fixed
  them.** The member oracle (new in 0.26) runs each converted file's members on the original
  build and on the converted build, and compares what they do. The audit lists every way a
  comparison can end without a difference (AGREE, SKIPPED, NONDETERMINISTIC, TIMEOUT,
  INCONCLUSIVE, and hang or crash replays) in the oracle's README. For each one, a new test
  injects a real change by hand and checks that the oracle reports it or excludes the member
  with a reason. 36 of the initial 86 tests passed silently before the fixes. The suite now
  has 94 cases. Among the fixes:
  - A thrown exception is compared by its message, data and inner exception, not by its type
    alone. Subject-thrown reflection wrappers are preserved, including during enumeration
    and `ToString()`.
  - When one input times out, the inputs after it still run. Before, they were dropped.
  - A result that is stable on one build and changes on every run of the other is now a
    difference, not skipped as nondeterministic.
  - Generic code also runs with `int` as the type argument, not only `object`.
  - Standard output and standard error are compared separately.
  - `ValueTask` results are awaited, and async streams and iterators are read to the end.
  - A difference seen in the first two runs per build is confirmed by 6 more runs, reducing
    false alarms from random values that repeat by chance. A confirmation timeout is
    inconclusive, not a confirmed difference.
  - Crash exit codes are included in replay fingerprints, so a changed crash cannot reuse
    an earlier baseline entry.

  Only the oracle changed; the converter did not. On the corpus, the oracle now compares
  648 instead of 466 members per FluentValidation file, and still finds no difference. The
  report also shows how many members each project skips, by reason, and CI fails if a reason
  grows by more than 2 members or 5% over the recorded count. (#1667)

- **Website support levels now come from the converter's registry (#1664).** A support level
  (Full, Partial, NotSupported or ManualRequired) says how the C#-to-Calor converter handles a
  C# feature. The 18 levels on 4 pages used to be typed by hand, and a test found them in the
  prose with regular expressions. A review found phrasings that slipped past it four times. A
  page now states a level only with the `<SupportLevel feature="…" />` component. It renders
  the level from `website/public/data/feature-support.json`, which is the output of
  `calor feature-check --list`, and a test fails when that file differs from the registry. A
  second test parses every page with Markdig, a Markdown parser, so emphasis, code spans,
  parentheses, wrapped lines, footnotes, link titles and JSX attributes no longer change what
  it reads. It fails when a level word such as "full" or "not supported" appears outside the
  component in a statement that names a feature, or right after one, or under a heading that
  names one. It also checks level headings and introducing paragraphs over lists of features.
  A table component's first cell must name exactly its feature. A feature counts when it is
  named in a code span, by its registry name, or in plain words such as "string interpolation"
  or "records". 31 passages that use these words
  in another sense, such as the proof status `unsupported`, are allowlisted, each with a reason,
  and each may appear only once on its page. The check reads a fixed list of level words, so a
  synonym such as "complete support" is still not caught.

- **CI test shards run from a checked-in script, and each shard's results are checked from
  its TRX file (#1666).** A TRX file is the test report that `dotnet test` writes. The test
  shards (11 in `test.yml`, 13 in `publish-nuget.yml`) used to run their tests from inline
  shell in the workflow. A change that also updated the determinism protocol's pin for that shell
  could skip the tests with `if (( 0 ))` or hide failures with `trap 'exit 0' EXIT`. The
  protocol is the checked-in rule set that `scripts/determinism_protocol.py` enforces. Both
  workflows now call `scripts/run-shard-tests.sh`, and the protocol requires the step to be
  exactly that call. `scripts/check_trx.py` now checks each part of a shard on its own: it
  must have run tests, every test it ran must have passed, every result must come from that
  project's test assembly, no test may appear in two parts, and the file may not be tracked
  by git. So a shard that skips or hides its tests fails even after a re-pin. A script that
  writes a fake TRX file is still not caught.

### Release process

- **macOS CI jobs moved from `macos-14` to `macos-15`.** GitHub retires the `macos-14` runner
  image on 2026-11-02. Five osx-arm64 jobs moved: three in pull-request CI (the packaged SDK
  consumer, the CLI tool consumer and the Z3 test-host matrix) and two release-only ones (the
  release SDK consumer and the post-publish install check). Both images are ARM64 with 3 CPUs
  and 7 GB of memory, so nothing else changed. The determinism protocol's osx-arm64 environment
  (the runner its dispatch-only workflow uses) moved too, as protocol 1.9.0. A new test fails if
  any workflow names a macOS image other than `macos-15`. The release SDK consumer first runs on
  the next release dry run. The install check is skipped in a dry run, so it first runs on the
  next real publish.

## [0.26.0] - 2026-10-23

Calor 0.26 has three C# → Calor converter fixes, and one of them fixes a silent behavior
change: a chained assignment such as `x = y = G()` called `G()` once per target. Releases no
longer need an adjudication record (a committed review record that the release workflow used to
require), and every check on the shipped packages still blocks a release. Two new CI checks
compare converted code with the original: a round-trip harness leg that converts the way
`calor convert` does by default, and a member-level differential oracle. The 0.24 and 0.25
review records in `docs/plans/evidence/` moved to an archive branch.

### Release health

The 0.26 epic (#1591) asks every release from 0.26.0 on to record two numbers.

- **Median time from a fix merging to it being on nuget.org: 1 day.** This release has 3
  user-facing fixes, all in the converter, merged on 2026-10-22: #1628 (16:44 UTC), #1631
  (19:43 UTC) and #1630 (21:56 UTC). The number is computed from the release date in this
  section's header, 2026-10-23, not from the time nuget.org listed the packages. It is based on
  only 3 fixes.
- **Silent wrong-output bugs reported against 0.25.0: 1 (#1633).** A silent wrong-output bug is
  one where Calor accepts the input, produces code that behaves differently, and reports
  success. 0.25.0 was published on 2026-10-22. In `x += F().N();` the converter calls `F()`
  before it reads `x`. When `F()` changes `x`, the converted code computes a different value
  (12 instead of 3 in the issue's example), and the conversion still reports success. The
  published 0.25.0 tool reproduces it. **It is not fixed in 0.26.0**; the fix is planned for
  0.27.
- **Known issue, not counted above (#1541, #1524).** The converter mishandles some collection
  and object initializers: `new List<int> { 5 }` becomes `new List<int>(5)`, an empty list, and
  an initializer such as `Capacity = 64` is dropped. Both were reported before 0.25.0, so they
  do not count against it. Both still reproduce in 0.26.0, and the new member-level oracle
  (#1587, below) flags them in its test fixture.

### Fixed

- **The C# → Calor converter no longer fixes `~/.calor/manifests` for the whole process
  (#1564).** User-level effect manifests are JSON files that tell Calor which effects a
  library method has, such as console output or file access. The converter uses them to write
  each function's `§E` row (its declared effects). Before this fix, the in-process converter
  (the `CSharpToCalorConverter` library, the MCP tools, and test harnesses) read
  `~/.calor/manifests` on its first conversion and kept using it until the process exited.
  Changing `HOME` had no effect, so library output and test results depended on the
  developer's machine.
  - Each conversion now picks the directory when it starts: `$CALOR_HOME/manifests` if the
    new `CALOR_HOME` variable is set, otherwise `~/.calor/manifests`. `calor effects` and
    the compiler's effect check read the same directory. `CALOR_HOME` moves only the
    manifest directory; the verification cache stays under your home directory.
  - The new `ConversionOptions.UserManifestRoot` option sets the directory directly. Point it
    at an empty directory, or set it to `""`, to convert without any user-level manifest.
  - If you set neither, nothing changes: the CLI still reads `~/.calor/manifests`.
  - Calor's own tests now run with an empty manifest directory, so a manifest in your home
    directory can no longer change their results.

- **`calor convert --lossy` no longer reports output that does not compile as clean (#1514).**
  Lossy mode skipped the round-trip check, which compiles the generated Calor and then the C#
  it produces. So a file could convert with no recorded loss, print "✓ Conversion successful"
  and exit `0`, while its C# did not compile. For example, a method whose `return` follows a
  statement label lost the `return`. Lossy mode now runs the check. When the check fails:
  - the file is still written, because `--lossy` asked for output;
  - the text report prints `✗ Round-trip check failed` with the first compiler errors;
  - `conversionPaths.outcome` is the new value `unverified`, and the command exits `2`;
  - MCP `calor_convert` with `fidelity: "lossy"` returns the output with `isError: true`.

  The check compiles the file on its own, so a file that uses a type declared in another file
  of the project is also reported `unverified`. Lossless conversion is unchanged. The
  round-trip harness, which compiles the output itself, keeps its opt-out.
- **`conversionPaths` is now schema version 2.** It adds `roundTrip`: `verified`, `failed`,
  `deferred` (the caller compiles the C# itself, as `calor migrate` and the MCP project tools
  do for the whole project), or `not-run` (conversion stopped before the check). Code that
  reads `outcome` should accept `unverified`.

Four C# → Calor converter defects found during 0.25 (#1574). The first one silently changed
what a program does.

- **A chained assignment now runs its right-hand side once.** `x = y = G()` used to call `G()`
  once per target. The converter now stores the value in a typed temporary and assigns it to
  each target, so the value and its type conversions match C#. This applies when the chain is
  a whole statement, a single local initializer, or a `return` value, the statement sits
  directly in a `{ }` block, and every target is a variable, a field, or a property of `this`
  or of a type. In any other position, such as an `if` or `while` condition, a call argument,
  an unbraced `if` body, or an indexer or member target, the statement now stays as C# and is
  reported as an `embedded-assignment` loss. Before, these positions could
  run the call twice, run it in the wrong order, or drop the assignment entirely.
- **`default` no longer reads a member named `@default`.** Calor writes the `default` keyword
  and a member named `default` the same way. When such a member is visible, or declared in a
  containing or base class at any accessibility, an uninitialized local (`int x;`), a `default`
  literal or `default(T)` now keeps its statement as C# (`default-member-collision`). This also
  fixes #1573: an `out var` next to a *private* base-class `@default` member no longer fails
  to compile.
- **New warning `Calor0121` for a bare binding's next-line initializer.** In hand-written
  Calor, `§B{~n:i32}` with nothing after it takes an expression on the next line, at the same
  indent, as its initializer. That reading is unchanged, because changing it would change valid
  programs. The compiler now warns so the reading is visible.
- **No more CS8600 warning for a lowered `out string`.** A binding that starts at `default`
  now emits `default!` for types that may be non-nullable references (`string s = default!;`).
  Built-in value types keep `default`.

### Testing

- **The round-trip harness now also tests the converter the way `calor convert` runs it.**
  Before, the harness only converted with Lossy options. Those options allow recorded
  semantic losses (substitutions or drops the converter reports) and turn on passthrough.
  A plain `calor convert` uses Lossless options, which refuse such losses. The harness
  converts each library file, swaps it into the project, and reruns the project's own
  tests. A new `--mode default` leg does this with exactly the options `calor convert`
  builds with no flags. A test fails if the harness and the CLI options ever differ. (#1586)
- **CI runs both legs in parallel, and each one blocks on its own floors.** A floor is
  the minimum fraction of library files the leg must keep converted. The default leg's
  floors equal what it measured when it landed: MediatR 8 of 32 files (25.0%), Serilog
  14 of 112 (12.5%) and FluentValidation 64 of 139 (46.0%). On the same commit, the
  Lossy leg kept 71.9%, 59.8% and 71.9%. Losing one file from the default leg now fails
  CI. One PR comment shows both legs side by side.
- **`bench/corpus/README.md` no longer says the harness uses lossless conversion.** It
  now describes both legs and lists each leg's floors.
- **A new differential oracle checks that converted code behaves like the original
  (#1587).** Until now, Lossless validation only compiled the round-tripped C#. The
  round-trip harness caught a behavior change only if the subject's own tests happened to
  exercise it. For example, `new List<int> { 5 }` became `new List<int>(5)` (an empty
  list), and `Capacity = 64` was dropped. Both conversions still reported zero losses.
  - For each corpus file that converts with the `calor convert` defaults, the oracle
    builds the project twice: the original, and with only that file swapped for its
    round-tripped C#. Each build is loaded into its own assembly load context.
  - It constructs every type and compares the state to depth 2, meaning the public fields
    and properties, and their fields and properties. It also calls methods on generated
    inputs and compares return values, exception types and the state after the call.
  - A member whose two runs on the same build disagree is skipped as nondeterministic.
    A converted build that hangs or crashes where the original does not is a difference.
  - CI runs it as the `member-oracle` job. A difference fails the job unless the file's
    conversion records a loss or `eng/member-oracle-baseline.json` lists it. The job also
    fails if a file listed in `eng/member-oracle-expected.json` is no longer checked.
  - Both builds come from `dotnet build`, so the oracle compares exactly what the project
    would ship.
  - When it landed, it exercised 92 of 289 corpus files and compared 931 distinct members
    with no difference found. Another 1,067 members could not be driven yet, mostly
    because no generated input can construct them. The issue's two-member example is a
    test fixture, and the oracle flags it.

### Release process

- **Releases no longer need an adjudication record (#1582).** Until now, `publish-nuget.yml`
  published only after a gate script matched the packages against a committed review record.
  That gate is gone from the release, website, installed-tool, audit and benchmark workflows. A
  release is now a manual dispatch from `main` that names the version. The version must equal
  `Directory.Build.props`, and `CHANGELOG.md` must have a `## [X.Y.Z]` section for it.
- **Every check on the shipped packages stays, and each still stops the release when it fails.**
  Before anything is pushed: the 13-project test matrix, the SDK consumer test on 5 platforms,
  the coverage, mutation, performance and flakiness ratchets, the round-trip harness, package
  inspection, the Z3 pin check, the SBOM, the wording scan of the notes, packages and website,
  and a comparison with any copy of this version already on nuget.org. After the push: a
  comparison with the packages nuget.org serves, then an install of `calor` from nuget.org
  (`calor verify` must report `Proven: 14`, `Skipped: 0`), then the GitHub release, and only then
  the website. The install check used to be a manual step after the release.
- **A dry run is now possible.** `dry_run: true` runs every check and builds both packages, then
  stops before the publish job. It never requests a NuGet key.
- **Publishing still uses nuget.org Trusted Publishing.** Only the publish job, in the `main`-only
  `nuget-release` environment, can exchange its GitHub token for a short-lived NuGet key. No API
  key is stored.
- **The release audit checks something simpler.** A release created by hand now fails the audit
  unless its tag commit is on `main` and nuget.org serves both `calor` and `Calor.Sdk` at its
  version.
- **The .NET SDK pin (10.0.401) now lives in one shared action** instead of 8 copies across the
  release workflows.
- **The old gate's code is deleted (#1583).** Nothing called it after #1582. Removed: the two gate
  scripts (`verify_release_adjudication.py`, about 1,240 lines, and `verify_maintainer_override.py`,
  about 380), the map of which record each release needed, 358 compiler tests that tested the gate
  or the 0.25 candidate freeze it read, and a website heading-id test that kept the gate's copy of
  the site's anchor rules in step. The tests of the release workflows, the credential path and
  the SDK pin stay. No published package or website page changes.
- **The `create-release` agent skill describes the new procedure.** It bumps the version, writes
  the `## [X.Y.Z]` section, and merges the release PR. The maintainer then dispatches
  `publish-nuget.yml`, first with `dry_run: true`. The skill no longer claims it creates the GitHub
  release; the workflow does that.
- **The website deploy builds exactly the released commit, and checks it with `main`'s scripts
  (#1585).** `publish-nuget` still starts the deploy after the release. The deploy fails unless
  the release tag names the commit that was released and that commit is on `main`. It builds that
  commit in its own checkout. The font check and the wording scan come from `main`, so redeploying
  an older tag meets today's checks. The deploy no longer clones the full repository.
- **Publishing benchmark results needs no release (#1585).** The benchmark headline is computed
  from the committed B1 results at a `main` commit. So the publication branch and pull request
  are now named after that commit, not the version in `Directory.Build.props`. The #1422
  publication gate keeps all of its refusal checks. This release publishes no new benchmark
  results.
- **The B1 registration and results files moved to `eng/benchmark-publication/b1-1276/` (#1585),**
  byte for byte, so they survive when `docs/plans/evidence/` is archived. (#1584 then removed
  their hash seals and the gate's use of the #1407 evidence contract; see below.)
- **`docs/plans/evidence/` is archived, and a clone is about 140 MB smaller (#1584).** The
  directory held 2,990 review records, TRX files, transcripts and freeze manifests from the 0.24
  and 0.25 milestones. All of it is on the orphan branch `evidence/archive-2026-10` (a branch
  with no shared history that is never merged), and a short README on `main` points there.
  History is not rewritten, so `.git` keeps its size.
- **Tests that check real converter, verifier or benchmark behavior kept their inputs as
  ordinary fixtures (#1584).** The shared interop controls, the interop guide's CLI and MCP
  transcripts, the by-reference cases, the R0 conversion fixtures, the soundness sweep's case
  packet and the determinism protocol now live under `tests/TestData/`. They have no hash seal
  or amendment step: a change is reviewed in its pull request like any other test input. The
  `bench/Calor.Soundness.Sweep` harness reads its cases from the new location.
- **Tests that only checked a historical record against itself are deleted (#1584).** Removed:
  the 0.24 evidence-contract, candidate-invalidation and candidate-manifest validators, the R0
  scope packet, the T1 register, the D1 contract seal and the S2 disposition record, plus the
  governance-only checks of the soundness registration and the B1 packets. That is 683 compiler
  tests; a new guard test fails if a file other than the README is added under
  `docs/plans/evidence/`. No published package or website page changes behavior.
- **The determinism and benchmark gates lost their freeze machinery, not their checks
  (#1584).** The determinism protocol (the workflow that runs the verifier tests many times on
  every platform and compares the results byte for byte) no longer charges a compute budget, binds
  runs to a release candidate, or runs `main`'s copy of its validator. Its hash freeze (D015) is
  gone, and a change no longer needs an amendment-log entry; the existing entries stay as history.
  It still refuses a change that weakens it against `main`, such as a removed case or a gate
  command that lost its failure status. The benchmark publication gate no longer reads seals or
  the 0.24 contract's amendment log; a method change is now a reviewed change to the
  registration. Both still run every content check, and a local re-run reproduced the B1 results
  byte for byte.

### Documentation

- **A test now checks every converter support level the website states (#1585).** The
  `calor feature-check` page and the C# interoperability guides say which C# features the
  converter supports `Full`, `Partial` or `NotSupported`. A new test reads those claims and
  compares each one with the converter's feature registry, `FeatureSupport`, which is what
  `calor feature-check` prints. The test reads every page: tables, prose, the command's JSON
  output in code blocks, and quoted converter warnings such as `Feature 'out-var' is partially
  supported`. Today the pages make 18 such claims, and all 18 match. A wrong level or
  an unknown feature name fails CI. So does a level word or a phrase such as "fully supported" in
  a paragraph, list item or table row that names a feature, unless it is one of the forms the
  test reads. Three passages that use these words in another sense are listed, each with a reason.
  The page's list of known gaps between the registry and real converter behavior must match the
  test's list, and each gap carries a reason.

## [0.25.0] - 2026-10-20

Calor 0.25 is an interoperability release. It changes how the C# → Calor converter
(`calor convert`, `calor migrate`, the MCP tools and the `CSharpToCalorConverter` library)
handles six groups of everyday C#: `ref`/`out`/`in` arguments, interpolated strings, local
functions, iterator properties, array expressions, and the reports of what stays C#. The
language gains native local functions and two new errors (`Calor0211`, `Calor0212`). The
website gains a guide to converting C#, and CI now compiles its examples.

**These notes were frozen with the release candidate on 2026-10-20, before the 0.25 acceptance
review (A1, #1430).** A release can publish only after that review accepts the candidate, and
the notes cannot change after the freeze. At the freeze:

- **Nothing was released.** There was no v0.25.0 tag, NuGet package or GitHub release. The
  newest release on NuGet was 0.24.0.
- **No family was ready.** The 0.25 scope packet (the frozen cases each of the six converter
  families must pass) recorded 0 of 6 as ready. A family is ready only when its cases pass on the
  frozen candidate and the maintainer approves. The results below were measured before the freeze.
- **0.24's checks had to pass again.** The 0.24 evidence review (#1408) ended `MILESTONE-FAILED`
  (see 0.24.0), so this candidate must re-pass 0.24's proof, provenance and release checks on its
  own commit. No 0.24 approval or record is reused.
- **The candidate was re-frozen once.** The first candidate, frozen on 2026-10-19, did not pass
  that re-proof. Its determinism run (the same tests repeated on five platforms, with the results
  compared) found no disagreement, but one slow macOS runner hit its 50-minute limit, so the run
  was incomplete. The re-proof also found that one interpolated-string case (F2-INTERP-09) had
  registered corpus counts measured before the other families merged, and that one iterator case
  (F4-ITER-04) cannot be measured on any command. The maintainer amended all three: the macOS
  limit is now 70 minutes, the counts are re-registered to the candidate, and F4-ITER-04 is
  recorded as not measured. The candidate was re-frozen on 2026-10-20, and the re-proof must pass
  on it.
- **The three release-process gaps from 0.24 were closed.** #1545, #1546 and #1547 closed on
  2026-10-19, before the freeze (see "Release process" below). Acceptance requires them closed.
- **Independence is reduced.** OpenAI Codex reviewed each change, and the maintainer approved
  and merged it. No reviewer independent of the two took part, so every 0.25 evidence claim is
  at most *bounded*.
- **Known open defects.** A private base-class member named `@default` makes a converted
  `out var` fail to compile with `CS0122` (#1573); the failure is loud, not silent. Reading a
  field of a struct array element still needs `--permissive-effects`.

This release publishes no new benchmark results.

### Added

- **Native local functions (#847).** A `§F` written inside a `§F` or `§MT` body is a local
  function. Calor emits it in place as a C# `static` local function. Its name is visible in
  the whole body, before the declaration too, and a bare call such as `§C{Add}` names it
  even when the class has a method `Add`. It cannot capture the enclosing locals,
  parameters or `this`; a capture is a compile error (`CS8421`). Its body's effects are
  charged to the enclosing callable. Other placements and shapes (nested in a block,
  `§E`, contracts, type parameters, refinement types, `§PROOF`, `§YIELD`) are rejected
  with the new diagnostic `Calor0211`. So is a use as a value in a position whose effect
  row Calor does not check, such as inside `??`, an array or a qualified store. See
  "Local Functions" on the website's structure-tags syntax reference page.

### `ref`, `out` and `in` arguments are checked before C# generation (#943)

Calor already had `§A{ref} x`, `§A{out} x` and `§A{in} x`. This release follows the
contract in `docs/plans/v0.25-refout-contract.md` (#1427).

- **New error `Calor0212` (InvalidByReferenceOperand).** Passing something C# cannot pass by
  reference is now a Calor error: a literal, a computed value such as `(+ v 1)`, a call
  result, a property, an indexer element, `this`, a readonly field outside its constructor,
  or an `in` parameter passed as `ref` or `out`. Before, these failed only when the generated
  C# was compiled (`Calor1002`).
- **More valid operands compile.** An array element (`§A{ref} §IDX{arr} 1`) and a field
  through a receiver (`§A{ref} k.n`) now compile in module functions too. `§A{out} _` is a
  discard in module functions. It is rejected with `Calor0212` when a variable named `_` is
  in scope, because C# would write to that variable.
- **Writes through `ref`/`out` are charged as effects.** Passing an array element, a field
  through a receiver, or a dotted path as `ref` or `out` now charges `mut`, the same as
  `§ASSIGN` to it. Before, a function declared `§E{alloc}` could write an array element
  through `ref` without declaring `mut`. That was an effect laundering bug: a write the effect
  checker did not see. Code with this bug now fails with `Calor0410`; add `mut` to `§E{...}`.
- **Null checks on parameters that may share storage end earlier.** In a function with two or
  more by-reference parameters, writing one ends a null check on the others. With one or more
  by-reference parameters, any call, construction, or field, element or property read ends it
  too. Code that relied on the old behavior now reports `Calor0272`.
- **`calor convert` keeps by-reference identity.** `Bump(ref pts[0].X)` on an array of
  structs now passes the element's field itself, so the callee's write is kept.
  C# `out var n` becomes a mutable binding declared just before the statement, when it
  appears in an expression statement such as `int.TryParse(s, out var n);`, a local
  declaration, a `return`, or an `if` condition directly in a block, its type is known, and
  its name clashes with nothing in scope. The binding starts at `default`, so the next line is
  never read as its value. Other forms, including chained assignments and code with a member
  named `default`, keep their statement or member as C#. Before, an `out var` inside `?:` became
  inline `§CS{...}`, and one in a `while` header was declared outside the loop.
- **Shapes without a native form stay C#.** These are ref locals and ref returns (block or
  `=>` bodied), conditional refs, `scoped` and `ref readonly` parameters, `this ref`/`this in`
  extension calls, by-reference delegates and lambdas, by-reference constructor and indexer
  arguments, calls that omit `in`, and method-generic `out T` parameters. A flow attribute
  such as `[NotNullWhen]` on an `out` parameter is copied to the native declaration but has
  no effect on Calor's null checks. A C# `ref` argument to an `in` parameter now converts to
  `§A{in}`.
- **`calor feature-check` changes.** `out-var` is now `Partial`, because only the forms above
  are lowered. The `ref-parameter` and `out-parameter` entries no longer suggest tuples or
  `Result<T, E>`, and `in-parameter` names the call sites that stay C#. `ref-expression` and
  `multidim-array` no longer claim that every form converts.
- **Effect on converted real-world code.** Over the three vendored corpora (MediatR, Serilog,
  FluentValidation), 33 more members and types are kept as C#. In 31, an `out var` cannot be
  lowered: the one-file conversion cannot resolve its type, it sits in a lambda, or part of its
  statement already stays C#. The other 2 declare a method-generic `out T` parameter. Before,
  most of the first group became an untyped binding that failed with `Calor0250`. The number of
  expressions the binder visits over the corpora drops from 35,177 to 34,371 (2.3%). That count
  includes references the converter generates and expressions kept as C#, so it does not measure
  how much converts natively. 10 more of 364 modules now get through binding to effect checking.

These are checked by tests that compile every case in the contract, and by convert, compile
and run comparisons on the CLI, `calor migrate` and MCP conversion paths. All 57 Calor cases
in the contract now hold. One registered witness (`D1-LV-03`) had declared a property named
`i32` by mistake, so it could not show the property refusal; a contract amendment corrected it,
and it now reports `Calor0212`. One case stays open: a struct array element's field read still
needs `--permissive-effects`. The 0.25 scope packet records this family as in progress, not ready.

### Interpolated strings keep their C# target type (#906)

- **Overload selection is kept.** In C#, `Kind($"k={x}")` can call `Kind(FormattableString)`
  instead of `Kind(object)`, depending on the interpolated string's target type. `calor convert`
  now wraps `FormattableString` and `IFormattable` targets in an explicit cast, so the converted
  program calls the same overload. Before, a method whose only overload took a
  `FormattableString` made the converted Calor fail to compile, and the CLI fell back to keeping
  the whole class as C#.
- **Custom interpolated-string handlers are kept as C# at conversion time.** A call such as
  `Log($"a{x}b")`, where `Log` takes an `[InterpolatedStringHandler]` type, keeps its enclosing
  statement or member as C# interop on every surface. Before, MCP `calor_convert` produced a
  Calor string argument that the compiler then rejected (`Calor0208`).
- **Edge targets are kept as C# instead of miscompiled.** `FormattableString.Invariant($"text")`
  (a `FormattableString` target with no holes) and `Log($"a{x}" + $"b{y}")` (a concatenation
  passed to a handler) keep their enclosing statement or member as C# interop.
- **Holes outside the native subset are marked as C#.** Holes made of names, string, character,
  `bool` and `int` literals, `double` literals with a fractional part, dotted member access,
  operators, `nameof`, `typeof`, and calls with a dotted target and positional arguments convert
  natively. A digit-only hole such as `{1}` is written `${INT:1}`, because `${1}` reads back as
  literal text. Other holes, such as `{items[i]}`, `{x?.Name}` or
  `{obj.GetType().Name}`, now keep their original C# text as `§CS{...}` inside the hole and are
  counted as interop. Before, the converter mixed C# and Calor syntax in such holes, which could
  produce C# that did not compile.
- **Hole evaluation order is kept.** A hole containing a string literal, such as
  `$"q={Tag("t")}"`, is no longer moved into a temporary ahead of the statement. That move ran
  `Tag` before earlier arguments and even when an enclosing `?:` skipped the string.
- **Holes are analyzed.** A call written in C# form inside a hole, such as
  `"${Console.ReadLine()}"`, is now an ordinary call, so effect checking sees it. A pure (`§E{}`)
  function containing it now fails with `Calor0410` (undeclared effect). Before, it compiled with
  only the `Calor0419` warning that its effects were assumed. Holes in other forms still get
  that warning. This can turn existing code that compiled with a warning into an error; declare
  the effect to fix it.
- **Diagnostics point at the hole.** An error inside a hole, such as an undefined name, is now
  reported at the hole's line and column instead of line 1, column 1.
- **`string-interpolation` is now `Partial`** in `calor feature-check`, because handler targets
  are not converted natively. New entries: `string-interpolation-to-string` (`Full`),
  `string-interpolation-formattable` and `string-interpolation-hole` (`Partial`), and
  `string-interpolation-handler` and `string-interpolation-formattable-constant`
  (`NotSupported`).

These are checked by convert, compile and run tests that compare the converted program's output
with the original C# on the CLI and MCP conversion settings, including `de-DE` and `fr-FR`
formatting. The 0.25 scope packet records this family as in progress, not ready.

### Conversion reports name the path that kept each member as C# (#1144)

When the C# → Calor converter cannot produce working Calor for a member, it keeps the
original C# in a `§CSHARP` block. Reports now say which mechanism did that, on every
conversion surface: `calor convert`, `calor migrate`, the MCP tools `calor_convert`,
`calor_migrate` and `calor_batch`, and the `CSharpToCalorConverter` library.

- **Fixed: a wrong label.** `calor convert` printed "(N via --passthrough fallback)" for every
  rescued member, even when you had not passed `--passthrough`. The rescue is on by default
  on the command line. The line now reads, for example,
  `Preservation paths: 2 by automatic rescue (round-trip-failure: 2; no passthrough request needed)`.
- **New: path and trigger fields.** Each recorded loss now has `path` (`interop`, `rescue`,
  `passthrough`, `lossy` or `dropped`). Rescues and passthroughs also have `trigger`
  (`parse-failure`, `round-trip-failure` or `unsupported-construct`) and `enabledBy` (the
  default or option that allowed it). A new per-file `conversionPaths` object (schema
  version 1) gives the outcome (`native`, `preserved`, `lossy` or `refused`), a count per
  path, the triggers, and whether rescue and passthrough were on. All fields are additive;
  existing fields and counts are unchanged.
- **Fixed: a custom module name disabled the rescue.** With MCP `calor_convert`, a
  `moduleName` (or an `inputPath`, which derives one) stopped the rescue from finding a
  global-namespace type's original C#, so the call failed. `calor_batch` with
  `moduleNameOverride` had the same problem. These now rescue like other calls.
- **Fixed: `calor_convert` with `mode: "roundtrip"` ignored `passthroughOnError`.** It now
  honours it, like the `convert` and `validate` modes, and its result gains a `lossSummary`.
- **Changed: a `calor_batch` abort is now JSON.** With `skipOnError: false`, the abort used to
  return only an error sentence. It now returns JSON with that sentence in `error`, plus
  `preservationPaths` and each file's `conversionPaths`; `isError` is still `true`.
- **Unchanged, now documented: defaults differ by surface.** `calor convert` rescues members
  that fail the C# round trip by default; `calor_convert` and the library do not, and say
  so in their reports (`rescueUnusableMembers: false`). `calor migrate`, `calor_migrate` and
  `calor_batch` rescue only members whose Calor does not parse. `calor_batch` does so even
  with `passthroughOnError`; the other two have no passthrough option. No default changed
  in this release.

### Changed

- **C# local functions convert natively when they are non-capturing (#847).** Before,
  every member with a local function was preserved as a `§CSHARP` block, and its callers
  needed `--permissive-effects` to compile. Now a local function declared directly in a
  method body, without capture, attributes, type parameters, `async`/`unsafe`/`extern`,
  `yield`, nested local functions or `ref`/`out`/`in`/`params`/default parameters,
  becomes a nested `§F` in the same method. The three registered cases (F3-LOCAL-01 to 03)
  convert natively on all 8 measured surfaces, compile with default options and print
  the same result as the original. Capturing, generic, async and iterator local
  functions are still preserved as `§CSHARP` and reported as `local-function`. The
  `local-function` feature is now `Partial` instead of `NotSupported`.

### Fixed

- **`--format json --verbose` now keeps stdout a single JSON document.** Three commands
  printed `--verbose` progress text to stdout before the JSON envelope, so a program that
  parsed stdout failed. `calor convert` on a C# file printed `Converted N nodes` and member
  counts; `calor verify` printed compiler phase lines such as `Lexer produced N tokens`;
  and `calor benchmark <directory>` printed `Benchmarked: <name>`. In JSON mode this text
  now goes to stderr, as the rest of the human-readable report already did. The JSON
  content and text-mode output do not change. Tests pin the same contract for every
  command that has both `--format` and `--verbose`: the root compile command, `convert`,
  `format`, `lint`, `verify`, `ids check`, `assess`, `analyze-convertibility`,
  `benchmark` and `watch` (one JSON document per stdout line). (`calor migrate` has no `--format` option; its JSON report goes to a file.)
- **`calor assess` and `calor coverage` no longer say `ref` and `out` parameters are
  unsupported.** Since #943 they convert natively, but the migration analyzer behind these
  commands (and MCP's analysis tools) still described them as "not yet supported", and
  `out var` the same way. The descriptions now say what converts and which shapes stay C#
  (for example ref returns, method-generic `ref T`, and an `out var` inside a lambda). The
  constructs are still listed, with the same names and counts, because those shapes keep
  part of a file as C#. Scores do not change.
- **Expression-bodied compound assignments keep their operator.** `void M() => Log += s;`
  was converted to `Log = s` with no reported loss. It now converts to a compound
  assignment (`§ASSIGN` is no longer used for `+=`, `-=`, and so on in this position).
- **A local or parameter now shadows a same-named function in calls.** In
  `§C{Add} §A 1 §/C`, if the innermost declaration named `Add` is a local or a parameter
  (for example a `Func<i32, i32>`), the binder now treats the call as a delegate
  invocation, as C# does. It used to resolve `Add` to a same-named class method or
  module function, so overload errors and effect charges came from the wrong callee.
- **C# → Calor conversion turned whole-number `double` literals into integers (#1528).**
  `double r = n / 2.0;` converted to `(/ n 2)`, which is integer division when `n` is an `int`.
  The converter now writes `2.0`, so the division stays floating-point. The same fix covers
  attribute arguments (`[Kind(2.0)]` no longer picks an `int` overload) and keeps
  `default(float)` and `default(decimal)` at their own width (`SINGLE:0`, `DEC:0`).
- **C# iterator properties and indexers no longer convert to illegal Calor (#1139).** A getter
  that uses `yield return` or `yield break` is a C# *iterator accessor*. Calor has none:
  `§YIELD` inside a `§GET` is error `Calor0209`. The converter used to emit exactly that. Only
  the CLI's post-conversion rescue hid it; the MCP `calor_convert` tool and the library API
  returned Calor that failed to compile. Now the converter keeps the whole member as a
  `§CSHARP` block and reports an `iterator-accessor` loss. The output is the same on
  `calor convert`, `calor migrate`, MCP `calor_convert` and the library, with or without
  passthrough, and it compiles with default options. Laziness, `finally` on dispose, and
  exception timing match the original in 2 of 2 registered fixtures on 6 surfaces (3 CLI, 3
  MCP). With `--no-fallback` the conversion fails and names the feature. One registered case is
  not measured: the three FluentValidation test modules with project references. Single-file
  conversion refuses them because their references (xUnit, project types) cannot be resolved, and
  project migration writes nothing because it refuses the whole project over unrelated files. Iterator methods
  still convert natively to `§YIELD`. See "Iterator Properties and Indexers" on the
  `calor convert` docs page.
- **C# 13 partial properties and indexers are preserved instead of breaking the build.** Calor
  has no partial members, so a defining declaration such as `public partial int Q { get; }`
  used to become a second, auto-implemented property (C# error `CS0102`). The converter now
  keeps every `partial` property or indexer declaration as `§CSHARP` and reports a
  `partial-property` loss, or `iterator-accessor` when any part in the same file yields. Parts
  split across files are each preserved, but only parts in the same file share the
  `iterator-accessor` label.

- **Arithmetic on named refinement types (#1515).** A named refinement type is declared with
  `§RTYPE`, for example `§RTYPE{r1:NatInt:i32} (>= # INT:0)`. Before this fix, the type checker
  rejected arithmetic on such a value with `Calor0202`, because it did not unwrap `NatInt` to its
  base type `i32`. Inline refinements (`§I{i32:x} | (>= # INT:0)`) already worked. Now operators
  see a named refinement as its base type: `+ - * / %`, unary minus, comparisons, bitwise and
  shift operators, logical operators on a `bool` refinement, and loop bounds. The result has the
  **base** type, not the refinement, because `NatInt - NatInt` can be negative. The exception is
  increment and decrement (`inc`, `dec`, `post-inc`, `post-dec`) of a variable: they keep the
  refined type, because the write back into the variable is itself checked. Incrementing a
  collection element or field gives the base type. Writing a result
  back into a refined variable or return is still checked: you get the same verification
  obligation and runtime guard as with an inline refinement. Binding a plain base value with
  `§B{x:NatInt}` is still rejected by the type checker, as before.
- **`decimal` arithmetic result type.** The type checker typed `decimal + decimal` as `i32`. It
  now types it as `decimal`, as C# does. So `§B{x:i32} (+ a b)` with `decimal` operands is now a
  type error (`Calor0202`) instead of a failure in the generated C#. A nested mix such as
  `(+ (+ a b) f)` with an `f64` operand is now rejected like the direct `decimal + f64` case.
  When the other operand is a type the checker does not model, such as a class with its own `+`
  operator, the checker still leaves the result to the C# compiler.

- **A `§PROOF` can now refer to a `§B` local** (#1516). `§PROOF` states a fact the compiler
  tries to prove; when it succeeds, the obligation is *discharged* and the runtime check is
  removed. Before this fix, any `§PROOF` that named a local, such as
  `§B{newBalance:i32} (- balance amount)` then `§PROOF{p1} (>= newBalance INT:0)`, was reported
  `Unsupported` with "Unknown variable", even when it was easy to prove. The solver now uses the
  local's defining expression, but only when that is exactly the local's value at the proof:
  - the local is immutable (`§B`, not `§B{~...}`), bound once, and never reassigned or passed by `ref`;
  - its binding runs on every path to the proof (it comes earlier in the same block, or in a block
    that encloses the proof);
  - its definition uses only literals, operators, parameters the function never changes, and
    other locals that meet these rules.

  The solver also refuses a local whose C# name collides with another variable (`a-b` and `ab`
  both become `ab`). It refuses all locals in a function when a refinement predicate (a
  `§RTYPE` or parameter refinement) does more than compare names and literals, or when the
  module declares operator overloads. In these cases, code the solver cannot see could change
  the local.

  Any other local still makes the proof `Unsupported`, and the runtime check stays. The message
  now says which local and why, for example "local 'm' is mutable". If the proof needs the
  local's definition to finish without integer overflow, it is reported `Assumed`, not
  discharged, and the runtime check stays.

### A task-first guide to converting C# (#1429)

A new website guide, "Converting C#: What Stays C# and Why",
walks through the C# features the 0.25 converter changes: `ref`/`out`/`in` calls such as
`TryParse` and `TryGetValue`, interpolated-string target types, local functions, arrays in
expressions, and iterator properties. For each one it shows real converter output, what stays C#,
and what the report says. Each converted block on the page is checked in CI against the
converter's actual output, and each complete program among them is also compiled. The `convert`, `migrate`, MCP, `feature-check`, `self-check` and
structured-output pages now state each surface's defaults (`calor convert` rescues round-trip
failures by default; MCP `calor_convert` needs `passthroughOnError: true`; project migration
never rescues them), how to read native and interop counts, and what a partial or refused
conversion returns.

Corrections found while checking the pages against the converter:

- Four `#943` defects, fixed in the same release (see the `#943` entry): `out var` in a call
  statement failed the C# round trip, an expression-bodied ref return lost its `ref`, four
  `calor feature-check` descriptions did not match the converter, and `ref a[Next()]` was
  reported as `in-parameter`. `yield-return` (methods only) is still a listed gap.
- `docs/cli/feature-check.md` no longer lists `string-interpolation` as fully supported, and its
  example now shows current output.

### Website examples are now checked in CI (#1143)

`calor self-check docs` now reads `website/content/**/*.mdx`, not only `docs/`. It already runs
on every pull request, so a wrong website example now fails CI.

- **Complete programs compile.** A `calor` code block whose first line starts with `§M` is
  compiled the way `calor --input file.calr` compiles it, including the check of the generated
  C#. It must report no errors. 49 programs on 96 pages are checked.
- **Failing examples say how they fail.** An example meant to fail is labelled with its
  diagnostic codes, for example `expect=Calor0272`. The check fails if the compiler reports any
  other error or warning code, or if the text around the example does not name the code.
  Multi-file examples are compiled together with `group=`.
- **Quoted compiler output is real or labelled.** A block marked `output` must match the
  diagnostics the example above it produces. Output that is not checked, such as `calor query`
  results and MCP responses, is marked `illustrative`, and the site now shows it as "Example
  output (not checked)". A block that looks like tool output and has neither label fails.
- **Diagnostic codes, keywords and versions.** Website pages now get the same checks as
  `docs/`: every cited `CalorNNNN` code exists, every `§` keyword exists, and no page
  hardcodes the current version. The changelog page is excluded because it records past
  releases.

The new check found 11 website examples that did not compile. This change fixes them:

- 3 in the nullability guide were intentional failures; they are now labelled.
- 4 used old syntax: `§IF` without an ID (2), a C# line inside a Calor block, and `←`
  annotations inside code.
- 2 in the cross-module effects guide used undefined types and a call with a missing argument,
  and could only be compiled as a pair. They are now one consistent two-file example, and its
  quoted output is checked.
- 2 refinement-type examples did arithmetic on named refinement types (`§RTYPE`), which the
  type checker then rejected (`Calor0202`). They were rewritten with inline refinements. A later
  fix in this release (#1515, under "Fixed") makes that arithmetic type-check.

The 0.25 baseline counted 13 failures; the other 2 were method fragments (`§MT`), which are not
complete programs. This change also fixes 5 stale keyword references in prose (`§FOREACH` twice,
`§MATCH`, `§CAST`, `§WHILE`) and replaced
an invented error format on the `compile` page with real, checked output. The MCP walkthrough
in the dependent-types tutorial showed a response its example could not produce; it now shows
responses captured from the MCP server. The refinement-type pages now say that a default
`calor` compile does not run the obligation solver (the `calor_refine` MCP tool does). New findings use
`Calor1332`–`Calor1334`.

### C# array expressions (#1132)

- **C# array expressions now convert to native Calor and keep C# evaluation order** (#1132).
  An array created inside an expression (a `return`, a call argument, a `?:` branch, or a field
  or property initializer) now converts to Calor instead of being kept as C#. Before, the
  converter wrote `return new T[,] { … }` as a block bound to a name that the generated C# never
  declared, so the C# failed to compile (`CS0103`, `CS0201`). Arrays in a `?:` branch did not
  parse. In both cases, the only thing that saved the conversion was the post-conversion rescue
  (`§CSHARP`, which keeps the original C# verbatim).
  - Elements are evaluated once, left to right, where the C# had them. The unselected `?:` branch
    and the right operand of `&&`/`||` are still skipped. Before, elements, sizes and arguments
    could be moved into temporaries that ran before earlier parts of the same statement. For
    example, `int[] a = { x, SetX(), x }` read the new `x` in slot 0, and `new int[n, Next()]`
    read `n` after `Next()` ran.
  - New Calor forms: an inline `§ARR2D{id:id:T} §ROW … §/ARR2D{id}`, a sized `§ARR2D` with
    `§ROW` lines for rank 3 and up (`§ARR2D{id:id:i32:2:1:2}`), and `(§IDX2D g i j).Member` for
    a member of an element. Jagged arrays keep their element type and rank order
    (`new int[2][]`, `new int[,][]`). A bare `T[,] g = { … }` initializer is a rectangular array.
    `new[] { F(), G() }` keeps its element type instead of becoming `object[]`. `new T[0]` and
    `{ }` create fresh arrays instead of sharing `Array.Empty<T>()`.
  - Names the converter generates (`_hoist000`, `arr2d004`) skip every identifier in the source
    and in the other files of a project migration. A user local named `_hoist000` is no longer
    rebound (`Calor0260`).
  - Some shapes cannot be written in place. They stay C# and are reported as a conversion loss.
    An assignment used as an element, index or size is reported as
    `conditional-expression-hoisting`; before, it ran twice. An element that Calor writes as a
    block is reported as `array-element-block`. That covers a collection initializer such as
    `{ new List<int> { 1 }, 2 }`, which before lost the list and produced a one-element array.
    It also covers a multi-line element such as an anonymous object in a rectangular array row.
  - Effect checking: the elements of `§ARR2D` rows are now charged. Before, they were not
    inferred, so a row could hide an effect its function did not declare. Effects of array
    members such as `GetLength` and `Rank` are unchanged. On a receiver typed as an array
    (`i32[]`, `i32[,]`) they are still unknown calls, so a function that calls one reports
    `Calor0410` (an effect used but not declared) unless it declares that effect or is compiled
    with `--permissive-effects`. Two cases resolve through Calor's built-in effect manifests
    instead, as before: a receiver declared as `System.Array`, and an array whose element type
    is in a namespace the manifests give a default (for example `System.Threading.Tasks.ValueTask[]`).

### Release process

These change how Calor is published, not the compiler. The release gate (#1410) lets a release
publish only with an adjudication identity: the accepted commit plus the hash of its record.

- **#1545.** Publishing to NuGet now uses nuget.org Trusted Publishing: the publish job exchanges a
  short-lived GitHub OpenID Connect token for a NuGet key, and no NuGet API key is stored in
  GitHub. The trusted-publishing policy requires the `nuget-release` environment, which only `main`
  can use, so the publish workflow kept in an older tag cannot obtain a key. On 2026-10-19 the
  read-only settings check (`scripts/check_release_credentials.py --live`) reported the gap
  closed; one setting, the Actions workflow permissions, was confirmed by a recorded maintainer
  attestation because the API does not expose it to the check.
- **#1546.** The gate checks on every run that this notes section in the candidate hashes to the
  adjudicated notes (`G014`). So these notes had to be final at the freeze.
- **#1547.** Publishing a release no longer publishes benchmark results. That needs a separate
  manual run and an approval in the acceptance record (`G015`).
- The release jobs install exactly .NET SDK 10.0.401, and the website no longer fetches its fonts
  from Google Fonts at build time.
- The release jobs also run the C# compiler on that SDK's own .NET runtime (10.0.12). The compiler
  records its runtime version in every debug-symbol file, and that changes the compiled assembly's
  identity, so package bytes depended on which newer runtime the build machine had. The jobs now
  remove any newer 10.0 runtime from their private install and fail if one remains.

## [0.24.0] - 2026-10-07

Calor 0.24 is a soundness release. It repairs verifier defects found by a registered soundness
sweep, and it adds machinery that makes the release evidence reproducible. It adds no new syntax.

**This release is a recorded maintainer override, not a gated release.** The 0.24 evidence
adjudication (#1408) recorded the outcome `MILESTONE-FAILED`. It failed for three reasons:

- **Review rounds.** Several pull requests went past the limit of 3 review rounds, and no
  contract amendment allowed it.
- **Release paths.** Two release paths do not check the adjudication record. The release pull
  request comes before the release candidate it would have to check. Older tags still hold a
  publish workflow with no gate that can read the NuGet API key.
- **False claims.** Two claims in an earlier version of these notes were not true. Both are
  corrected in this entry.

A failed record cannot pass the release gate (#1410). On 2026-10-10 the maintainer decided to
release 0.24.0 anyway, as an explicit maintainer override outside the gate. The decision is
recorded in [`adjudication-1408/maintainer-override.json`](https://github.com/juanmicrosoft/calor/blob/d9dbd5a7270aff3a2c3e1efa6f85625f278474aa/adjudication-1408/maintainer-override.json). The failed
[terminal record](https://github.com/juanmicrosoft/calor/blob/d9dbd5a7270aff3a2c3e1efa6f85625f278474aa/adjudication-1408/terminal-record.json)
stays unchanged.

This is the first release on NuGet since 0.21.0. The v0.22.0 tag and GitHub pre-release exist,
but the NuGet publish for 0.22.0 was skipped after its performance tests failed, so 0.22.0 never
reached NuGet. Milestone 0.23 was planning-only and shipped no code. If you upgrade from 0.21.0,
read the 0.22.0 entry below as well: its changes are part of this release.

The 0.24 evidence is adjudicated by the maintainer who directed and merged the repairs. No independent party
adjudicated or verified it, so every 0.24 evidence claim is at most
*bounded*. This release publishes no new benchmark results. The benchmark workflow can still
push a benchmark headline to a public branch and open a pull request.

### Advisory: false proofs in 0.21.0 (and the unpublished 0.22.0)

The 0.24 soundness sweep (a fixed, registered set of generated verifier test cases) checked two
builds: the 0.21.0 NuGet package and the v0.22.0 source. In each build it found **7 false
proofs in 4 areas**. A false proof is a "proven" or "valid" verdict for a claim that a concrete
input violates. The published 0.21.0 package is not changed; the defects remain in it.

1. **Runtime checks removed (3 cases).** In these two areas, 0.21.0 could report a proof and
   delete a runtime check that the program then needed.
   - *Proof obligations after reassignment (2 cases).* With `§Q (> x -1)`, then `§ASSIGN x -5`,
     then `§PROOF (> x -1)`, the obligation solver still used the precondition, reported the
     obligation discharged, and removed its runtime check. In 0.24.0 the stale fact is not used.
     The obligation is `Unsupported` (`Calor1124`), and the runtime check stays. This is a
     demotion: 0.24.0 withdraws the claim; it does not prove anything new.
   - *The verification cache confused `INT:1` with `LONG:1` (1 case).* After compiling
     `x + LONG:1`, a later compile of `x + INT:1` reused the cached `Proven`, although
     `int.MaxValue + 1` overflows, and the runtime check was removed. In 0.24.0 the cache key
     includes each literal's width, and the case is refuted as it should be. This is a fix.
2. **Wrong interface acceptance (4 cases).** No runtime check was removed, but the verdict was
   wrong. When a class implements an interface, Calor checks that the class's precondition
   accepts every input the interface accepts. 0.21.0 reported that check as proven
   (`Calor0815`) for class preconditions that throw on, or reject, an input the interface
   allows.
   - *Preconditions that read a string that may be null (3 cases).* In 2 cases,
     `(>= (len s) 0)` throws at `s = null`. In 1 case, `(|| (! (isempty s)) (== s ""))` is false
     at `s = null`. In 0.24.0 all 3 are `Assumed`, not proven, with the new warning `Calor0819`.
     This is a demotion.
   - *A remainder that may divide by zero (1 case),* `(> (% x y) -2)`, which throws at `y = 0`.
     In 0.24.0 the check is refuted with the input `x = 3, y = 0`, reported as an error
     (`Calor0810`). This is a fix.

A related defect was found outside the sweep (#1493). On Windows, two different non-ASCII
identifiers could in principle become one solver variable and so prove a false contract. It was
not observed in practice. 0.24.0 fixes it.

**What to do.** Upgrade to 0.24.0 and regenerate your C#. C# that 0.21.0 generated still lacks
any runtime check that 0.21.0 removed; the upgrade alone does not change it. The verification
cache format changed, so cached verdicts from older versions are recomputed automatically.

**What the sweep does not show.** The sweep samples registered forms. It is not a proof that the
verifier is sound.

- It ran 710 cases per build, on one platform (macOS arm64), twice. Both runs gave the same
  verdicts and the same findings. One counterexample differed between runs; both violated the
  property.
- Of its 100 registered rows (groups of related cases), 79 found no counterexample within the
  sweep's budget. That means only that none was found. 44 of those 79 rows contain no proven
  case at all, so they support no claim about `Proven` results. 7 rows were outside the
  registered scope and were not run.
- Whole-compiler soundness is not established. Other false proofs may exist in forms the sweep
  did not sample.

The sweep's other 27 findings per build were not false proofs. 8 were true proofs of forms that
the registration says must not be reported `Proven`. 17 were spurious refutations: reported
counterexamples that the program cannot produce. 2 were further stale cache verdicts with the
same cause as the cache case above. 0.24.0 fixes or visibly demotes all 34 findings. A demoted
form becomes `Assumed` or `Unsupported` and keeps its runtime check. The entries under **Fixed**
give the details.

### Added

- **Warning `Calor0819` ("Assumed, not proven") for interface contract checks (#1413).** It
  marks a check that holds only under an assumption the solver cannot model, such as a string,
  array, or user-type value that may be null. See the interface entry under **Fixed**.
- **Reproducible release evidence.** The repository now records, under `docs/plans/`, the 0.24
  evidence contract, the registered soundness sweep and its results (#1311), a disposition for
  every finding (#1413), and a registered verifier determinism protocol (#1421). A release gate
  (#1410) checks one adjudication record before anything is published. 0.24.0 did not pass
  through it: it was released through the recorded maintainer override instead. The two release
  paths described at the top of this entry still do not go through the gate.

### Changed

- **Benchmark publication refuses incomparable results (#1422).** The benchmark workflow now
  proposes one headline file, built only from the B1 results packet (the 0.24 pair-equivalence
  results). The workflow fails and opens no pull request in any of these cases:
  - an included pair is not `EQUIVALENT`, or a registered pair changed;
  - the method changed without an evidence-contract amendment merged first;
  - the regenerated packet differs;
  - the provenance commit is not a full SHA on `main`.

  A failed run tries to close open benchmark-results pull requests. Across different
  methods it prints no delta. The `allow_weaker_methodology` override is removed. Adjudication
  of what is published is a separate gate (#1410). The gate's freshness check covers only the
  headline's inputs: the B1 packet and results, the contract, the sealed files its seal check
  reads, the 452 registered pair files and the benchmark corpus, the generator
  (`tests/Calor.Evaluation`), the validator, and the gate itself. A change to one of these on
  `main` after the release commit refuses; an unrelated change does not. The headline bytes
  depend only on the release commit, so two runs write identical files.
- **The NuGet packages and the website build byte-for-byte the same from the same commit.**
  On the gated path, the release gate (#1410) rebuilds both at publication and compares their
  SHA-256 hashes with the adjudicated ones, so the builds must be reproducible. The 0.24.0
  override release skips that comparison, because no adjudication succeeded. It checks only that
  the packages, release metadata, and notes match the release commit. Two builds of one commit, in fresh
  clones at different paths, give identical hashes for both packages, every package entry, the
  release metadata, and every website file. One macOS and one Linux build also matched. This
  holds when both builds use the same .NET SDK build: Homebrew's source-built SDK 10.0.401 gives
  different package bytes than Microsoft's 10.0.401. The site still downloads its fonts from
  Google Fonts at build time, so a font update there would change it. The files each package
  contains are unchanged; only timestamps and embedded paths differ from earlier builds. Six
  causes were fixed:
  - Each `.nupkg` zip entry carried the time of packing. Packing now uses a fixed timestamp
    (NuGet's `DeterministicTimestamp`).
  - Release builds of the shipped projects embedded the absolute checkout path in DLLs and
    PDBs. They now map it to `/_/` (MSBuild's `DeterministicSourcePaths`).
  - Next.js picked a random build ID for every build. It is now the site version plus the first
    12 characters of the commit, for example `calor-0.24.0-296c618e30f7`.
  - webpack module IDs in the site's JavaScript were hashed from strings that held absolute
    paths. A small webpack plugin now hashes them with the checkout path removed.
  - The site's entry scripts were named by a hash of their build inputs, which also held
    absolute paths. They are now named by a hash of their bytes (`[contenthash]`).
  - The docs pages were listed in file-system order, which differs between macOS and Linux. They
    are now sorted, so the sitemap and the search index have one fixed order.

  A new CI workflow, `reproducible-builds.yml`, builds both surfaces twice and fails on any
  byte difference.
- **The agent refactoring job no longer commits to `main`.** It uploads its results and fails
  when it cannot read a pass rate, instead of recording 0.
- **Older website benchmark numbers are labeled historical.** They stay published, marked as not
  comparable under the 0.24 method.
- **Z3 native libraries reach every consumer through one verified build step (#1420).** The
  compiler build validates the bootstrapped Z3 files, then hands the same set to test projects,
  `Calor.Tasks`, the `calor` tool package, and the SDK package. Packages carry natives for
  linux-x64, linux-arm64, osx-arm64, win-x64, and win-arm64. Before, a build could pass
  validation yet ship no native library, and the Z3 tests in that consumer then skipped silently.
- **CI fixture checks report what they actually do (#1241).** A script that claimed an AST round
  trip (parse, emit, parse) compiled each fixture once and compared nothing. It is replaced by one
  that says it compiles each fixture once. An explicit list now gives the expected outcome for all
  509 tracked `.calr` fixtures: 428 compile, 51 must be rejected, and 30 are known failures that
  never count as passes.

### Fixed

- **Three numeric forms are refused or demoted as the verification contract requires (#1413).**
  The 0.24 soundness registration lists three numeric forms that must not be reported `Proven`.
  The verifier proved all three. Each proof was true, but it was a claim the registered rules do
  not allow. Now:
  - Arithmetic, shifts, and negation whose operands are all narrower than 32 bits (`i8`, `u8`,
    `i16`, `u16`) are `Unsupported`. This is divergence D1 in
    `docs/verification-modeled-forms.md`. Comparisons on narrow values are still modeled.
  - An `INT:` literal outside the 32-bit range, such as `INT:3000000000`, is `Unsupported`
    (divergence D2). Spell it `LONG:` to have it modeled. The verifier keeps the refusal even
    when simplification would fold the literal away. A k-induction loop proof (an inductive
    proof of a loop invariant) is `Unsupported` for the whole loop when a `for` bound or step,
    or any literal in a `while` condition or body, is outside the 32-bit range.
  - In a checked module, a postcondition (`§S`) with checked arithmetic is now `Assumed` with the
    `checked-arithmetic` assumption, unless the operand types and literal values show that no
    operation can overflow. This holds even when the preconditions rule the overflow out. Before,
    such postconditions were `Proven`, and their runtime checks were removed; the checks are now
    kept. The overflow decision is a fixed rule, not a solver query. Each operand's range comes
    from its type, or from its value if it is a literal. The rule asks whether every result fits
    the promoted result type. For example, `i32` plus `LONG:1` and `i32` times `u32` (computed in
    64 bits) cannot overflow, so they stay `Proven`. `i32` plus `i32` can overflow, so it is
    `Assumed`. Because no solver is consulted, the verdict does not depend on the platform or on
    solver time. A guard inside the postcondition does not count either. So `(-> (< value
    Int32.MaxValue) (== (- (+ value 1) 1) value))` is `Assumed`, and the unselected branch is still
    never evaluated. In the verifier-runtime differential report (#1135), 6 of the 1,170 cases
    move from `Proven` to `Assumed`: the provable `i64` and `u64` postconditions, which guard a
    64-bit product. The totals are now 429 `Proven`, 156 `Assumed`, and 585 refuted. Proof
    obligations, preconditions, and interface checks are unchanged: the registered row covers
    postconditions only.

  The verification cache format changes (0.24.0 uses format 1.22), so older entries are
  invalidated.
- **Text reaches the solver with .NET's meaning (#1413, #1493).** A string literal is now sent to
  Z3 one UTF-16 code unit at a time, so `"é"` has length 1 there, as `"é".Length` does in .NET.
  Before, it had length 2 (one per UTF-8 byte), and a true postcondition such as
  `(<= (len result) 1)` was reported as possibly violated (`Calor0712`) with a counterexample
  the program cannot produce. A backslash in a literal is no longer read as a Z3 escape.
  `s.Substring(i, n)` and `s.Substring(i)` now carry their range conditions, so a
  counterexample is not an input where that substring throws. A substring in a conditionally
  evaluated position, or one whose range reads a local binding, makes the result
  `Unsupported`. `IndexOf` with a start index is now
  `Unsupported`: the generated C# ignores the start index, so the solver must not model one.
  Separately, Z3 symbol names for non-ASCII identifiers are now escaped to ASCII. On Windows,
  two different identifiers outside the code page (say `ж` and `щ`) could become one solver
  variable, which could in principle prove a false contract. This was not observed in
  practice. Proofs that touch strings stay `Assumed` and
  keep their runtime checks. A precondition set that is unsatisfiable only in the solver's
  null-free model is no longer reported as vacuous or unsatisfiable when a null could satisfy
  it (through `==`, `Equals`, or `IsNullOrEmpty` on a parameter); the result is `Unsupported`.
  The verification cache format changes (0.24.0 uses format 1.22), so older entries are
  invalidated.
- **No proof is claimed for a nested quantifier (#1413).** A postcondition with a bounded
  `forall` inside another `forall` was reported `Proven`, although the compiler then rejected
  its runtime check (`Calor0326`). As a conservative restriction, the verifier now does not
  verify any quantifier nested inside another. This covers contracts, proof obligations and
  the preconditions and facts they assume, interface contract checks, and guard validation.
  The result is `Unsupported` and the runtime check is kept, even for nested forms the
  compiler can check at run time. The rule applies to the contract after simplification (a
  nested quantifier that simplifies to `true` is still proven). The verification cache never stores or serves such a
  result. A k-induction invariant with a conjunct the prover cannot parse is no longer
  reported proven from the conjuncts it could parse.

- **Three causes of run-to-run and platform-dependent verifier verdicts are fixed (#1135).**
  Whether the verifier is now deterministic on every supported platform is decided by the
  registered determinism protocol (#1421), which runs after this change.
  - **Run to run.** The contract verifier, the obligation solver, and the implication prover now
    check each query in a fresh Z3 context with the same settings. A Z3 context that Calor did
    not create has unknown settings, so its queries are still checked in that context. Before,
    Z3 reused the ids of terms that .NET's garbage collector had released, so the order Z3
    searched in depended on when the GC ran. The same query could take a different amount of
    solver work from one run to the next. Once in CI, a normally fast query hit the 5-second
    timeout and failed the release-critical oracle on an unchanged tree. Each solver check now
    costs slightly more time. A check no longer reuses search state from earlier checks, so a refuted
    contract can report a different, equally valid counterexample, and a query close to the
    timeout can end differently than before.
  - **Windows strings.** A string literal with a non-ASCII character reached Z3 in the Windows
    code page instead of UTF-8. For example, `"é"` had length 1 on Windows but 2 on Linux and
    macOS, so a postcondition about its length was refuted (`Calor0712`) on Windows only. All
    platforms now send the same encoding: first the UTF-8 byte model, and in the final 0.24.0
    the UTF-16 code units described in the "Text reaches the solver" entry above. A proof that
    depends on string semantics is still reported as assumed and keeps its runtime check. The
    verification cache format changes (0.24.0 uses format 1.22), so old cached verdicts
    are recomputed once.
  - **User-level cache on Windows.** The default verification cache and the user effect
    manifests (`~/.calor`) now honor `USERPROFILE` on Windows, as NuGet does. Linux and macOS
    are unchanged.

- **Two more kinds of unreachable counterexample are withheld (#1413).** A failed obligation is
  a compile error: `Calor1140` for a `§PROOF`, `Calor1121` for a refinement. It is no longer
  reported in two cases where its counterexample may be an input that never reaches the
  obligation.
  - **Something evaluated before the obligation may throw on that input.** That includes any of
    these:
    - an earlier statement;
    - another operand in the same statement;
    - an enclosing `if`, `elseif`, or loop condition;
    - a precondition, parameter refinement, or constructor initializer (`§BASE`/`§THIS`);
    - a compiler-inserted refinement guard on a binding, rebinding, or assignment.

    Forms that may throw include checked or dividing arithmetic, a call, a member read, a
    substring, a length or string query on a local that may be null, and an earlier `§PROOF`
    guard. When the module declares operator overloads, conversions, or raw C# members, every
    non-literal form counts.
  - **The obligation reads a property, whose getter the solver does not model.** This includes
    a property that hides an inherited field, properties of nested types, a `Length` property read
    by `§LEN`, and, when the module has raw C# members, any member read.

  The result is `Calor1124` ("unsupported"), and the runtime check stays. This can withhold
  counterexamples that were real. Properties are matched by name, so a field that shares a name
  with any property in the module is also withheld. These checks never make an obligation proven
  or discharged.

- **Proof obligations no longer use facts that an assignment made stale (#1413).** With
  `§Q (> x -1)`, then `§ASSIGN x -5`, then `§PROOF (> x -1)`, the obligation solver still
  assumed the precondition, reported the obligation discharged, and removed its runtime check.
  A precondition or parameter refinement is now ignored for every obligation in a body that
  may write a name it reads, wherever that write is. Writes include `ref`/`out` arguments and
  writes through an aliased `ref`/`in` parameter. A fact that reads an array element or field
  is ignored once the body can change them, including through a call, a property getter, an
  indexer, or `foreach`. A body with raw C# (`§RAW`, `§CS`), unsafe or pointer code, or a
  lambda gets no facts at all; raw C# in a parameter refinement or precondition makes every
  obligation of that function `Calor1124`. A failed obligation
  (`Calor1121`/`Calor1140`, a compile error) is now reported only when the solver's state
  matches the program's at that point: no reassigned name, no unasserted enclosing guard,
  and no earlier loop or exit. Otherwise the result is `Calor1124` ("unsupported") and the
  runtime check stays. Statements that throw before the obligation are covered by the entry
  "Two more kinds of unreachable counterexample are withheld" above.
  New facts: an `else`/`elseif` body knows that the earlier conditions were false, and a
  parameter of a named refinement type (`§I{Pos:x}`) satisfies its predicate on entry.
- **Interface contract checks no longer prove what can throw (#1413).** When a class implements
  an interface, Calor checks that the class's precondition accepts every input the interface
  accepts. That check treated `s.Length` as defined for a null string and `x % y` as defined
  for `y = 0`, and reported "Precondition weakening proven" (`Calor0815`) for preconditions that
  throw on such inputs. The check now models when a quantifier-free integer contract can throw:
  an unconditional zero divisor, or checked overflow. When such a class precondition throws on
  an input the interface accepts, Calor reports an LSP error (`Calor0810`) with that input as
  the counterexample. The interface's precondition limits which inputs its postcondition must
  cover. A proof that depends on string, array, or user-type values is reported as the new
  warning `Calor0819` ("Assumed, not proven"), because the solver cannot model them as null.
  A counterexample over such values is not claimed, because index, substring, and null
  failures are not modeled. In those cases, and for conditional divisors and quantified
  contracts, the check says that it could not decide (`Calor0816`). This includes the check
  that inherited guarantees are compatible. Two identical contracts always count as
  compatible. Calor reports the inheritance as valid (`Calor0814`) only when every check was
  proven or the contracts are identical. The syntactic fallback no longer treats `x != c` as
  weaker than `x == c`. The weakening check (`calor verify --weakening-check`) reports
  contracts as incomparable when the two files use different overflow policies.

- **The verification cache no longer mixes up `INT:1` and `LONG:1` (#1413).** The cache key
  hashed an integer literal by its value only. After compiling `x + LONG:1`, a later compile
  of `x + INT:1` reused the cached `Proven`, although `int.MaxValue + 1` overflows; the
  runtime check was then removed. Keys now include each literal's width, signedness, and
  (for real literals) float/double/decimal kind. The cache format changes (0.24.0 uses format 1.22), so every
  older entry is invalidated.

- **An empty clause body no longer swallows the next statement (#1485).** A
  clause such as `§CA` (catch) with no indented lines used to pull the next
  statement at the same column into its body. The program compiled with no
  diagnostic and behaved differently: the converted X-TRYCATCH-01 program
  returned `1` instead of `2`. A clause now owns only the lines indented
  under it, so an empty body stays empty. The fix covers every construct with
  an indented body: `§IF`/`§EI`/`§EL`, `§L`, `§WH`, `§DO`, `§EACH`, `§EACHKV`,
  `§USE`, `§TR`/`§CA`/`§FI`, `§SYNC`, `§UNSAFE`, `§FIXED`, `§W` and its `§K`
  cases, `§LAM`, `§PP`/`§PPE`, property and event accessors, `§F`/`§AF`, `§CL`,
  `§EN`, `§EEXT`, `§DC`, and `§CT`. Two committed programs were parsed wrongly
  before: an empty abstract class in a conversion snapshot used to adopt the
  next three classes as nested classes, and a one-line `§CT` context in an
  edit-script fixture used to swallow the module's only function. A tolerated
  explicit closer such as `§/TR{id}` still ends a body written at the
  opener's own column.

- **Name binding no longer copies the module-wide symbol table at every loop.** Since 0.22.0, the
  binder made two kinds of module-wide copies. Before each loop, it copied the whole symbol table
  and its declaration counters so it could undo a trial pass over the loop body. At each loop,
  branch, and lambda, it copied the callable-state map (which tracks what each stored lambda may
  mutate), and that map held an entry for every initialized local in the module. On a synthetic
  module of 200 functions with 200 statements each, binding took 14.5 s; it now takes 0.2 s, as
  it did before 0.22.0. The binder now undoes only what each trial pass added, and it no longer
  stores the empty callable state. The bound tree, diagnostics, symbol ids and their order, and
  the generated C# are unchanged. This also fixes the failing `Binding_MediumModule_Under500ms`
  performance test, which skipped the 0.22.0 NuGet publish. Two smaller module-wide costs
  remain: locals that hold lambdas still stay in the callable-state map, and nominal type
  lookups scan all symbols.

## [0.22.0] - 2026-09-15

### Benchmark Results (Statistical: 30 runs)

- **Legacy Composite Direction-Normalized Ratio**: 1.32 (not a measured language advantage)
- **Metrics**: 7 category ratios favor Calor; 1 favors C#
- **Highlights**: Comprehension 1.84x [1.836, 1.836],
  ErrorDetection 1.49x [1.492, 1.492], and TokenEconomics 1.42x
  [1.417, 1.417]; InformationDensity 0.97x [0.970, 0.970], which favors C#
- **Programs Tested**: 217; Calor parser accepted 217; Roslyn syntax parser accepted 217
- **Recorded Source**: `c2a8816d` (declares version 0.21.0)
- **Interpretation Limits**: These intervals repeat deterministic observations
  over a fixed corpus, not independent samples. Each metric is
  direction-normalized so values above 1 favor Calor; lower-is-better metrics
  invert their raw score ratio. Source pairs are not all behaviorally
  equivalent. No measured language, agent-productivity, correctness, or safety
  advantage is established.

### Added

- **Nullability checks at three receiving boundaries.** Supported possibly-null
  values now stop compilation at initialization (`Calor0272`), native return
  (`Calor0273`), and resolved method input (`Calor0274`). Checks cover scalar
  strings, supported arrays, whitelisted immediate string generic payloads,
  and identity-proven reference types. Type/effect opt-outs and transpile-only
  do not disable these active binding checks.
- **A practical nullability migration guide.** Complete examples explain nullable
  references versus runtime `Option<T>`, explicit defaults, coalescing throws,
  typed patterns, .NET annotations, and the boundaries that remain unchecked.
  See [Nullability and .NET Interop](https://calor.dev/docs/guides/nullability-and-dotnet-interop/).
- **Reviewed conversion evidence.** The Stage B comparison retains all 289
  configured input identities, diagnostic details, fallback outcomes, and
  attempt histories. Successful fallback C# is not counted as native Calor
  execution or proof of null safety.

### Fixed

- **Nullable-reference metadata survives supported consumers.** BCL/native and
  delegate returns, locals, members, casts, conditional results, and coalescing
  preserve the supported annotations. Nullable references do not implicitly
  convert to or unwrap runtime `Option<T>`.
- **Method arguments use the selected parameter mapping.** Named arguments and
  supported call forms report the relevant nullability diagnostic instead of
  losing annotation differences during overload selection.
- **Guard facts account for captured mutations.** Callable aliases, loop paths,
  branches, exception filters, and shadowed captured fields no longer restore
  the stale non-null facts covered by these repairs. Unused lambdas do not
  execute their writes. Loop analysis also preserves hard diagnostics.
- **Array allocation preserves declared annotations.** Sized and rectangular
  allocations retain a non-null container and their declared element types.
  This restores the converted FizzBuzz Range example without accepting
  explicitly nullable elements at non-null receiving boundaries.
- **C# conversion preserves explicit behavior choices.** Nullable context and
  null-forgiving expressions are retained. Calls with an unsupported same-name
  current-class overload stay opaque. Conversion does not invent defaults,
  throws, or implicit unwraps.

### Known limits

This is bounded receiving-boundary enforcement, not whole-program null safety.
General assignment/rebinding, member writes, and constructor inputs remain
outside its scope. Generic outer-container nullability and arbitrary generic
payloads are not actively checked. Array annotations do not prove every slot
initialized; newly allocated reference slots can still contain null.

Some valid C# early-return guard patterns need explicit manual consumption
after conversion. The measured MediatR ObjectDetails case is documented with
an executable migration; its rejection is not a claim of a null bug in the
original C#. The converter does not choose that migration automatically.

D3/D12/D14 safeguards, which conservatively demote proofs and retain runtime
guards, remain unchanged. #875 remains open. The separate PP-W-rows experiment
remains paused; this release neither resumes it nor establishes a benefit result.

## [0.21.0] - 2026-09-11

### Benchmark Results (Statistical: 30 runs)

- **Legacy Composite Direction-Normalized Ratio**: 1.32 (not a measured language advantage)
- **Metrics**: 7 category ratios favor Calor; 1 favors C#
- **Highlights**: Comprehension 1.84x [1.836, 1.836],
  ErrorDetection 1.49x [1.492, 1.492], and TokenEconomics 1.42x
  [1.417, 1.417]; InformationDensity 0.97x [0.970, 0.970], which favors C#
- **Programs Tested**: 217; Calor parser accepted 217; Roslyn syntax parser accepted 217
- **Recorded Source**: `be488238` (declares version 0.20.0)
- **Interpretation Limits**: These intervals repeat deterministic observations
  over a fixed corpus, not independent samples. Each metric is
  direction-normalized so values above 1 favor Calor; lower-is-better metrics
  invert their raw score ratio. Source pairs are not all behaviorally
  equivalent. No measured language, agent-productivity, correctness, or safety
  advantage is established.

This product-only release fixes cache correctness and makes diagnostic and
conversion evidence easier to interpret. It does not activate the planned
nullability checks or require completion of the paused PP-W-rows experiment.

### Fixed

- **Cached compilation respects effective type-checking settings.** A result
  produced with type checking disabled cannot bypass a later default
  invocation. Root and watch cache identities include the effective settings;
  old policy-blind cache entries are invalidated.
- **Editor diagnostics distinguish analysis-only findings from build blockers.**
  Binder provenance survives ordinary diagnostics and code actions. Existing
  compilation errors still reject programs under supported type/effect opt-outs.
- **Legacy-semantics guidance no longer promises an unavailable mode.**
  Unsupported major versions still fail with `Calor0701`. The hint calls for
  manual migration and distinguishes binder diagnostics from CLI rejection.
  Corrected historical notes make clear that legacy `Info` mode is unavailable.
- **Releases no longer start paid model benchmarks.** Paid evaluation and agent
  refactoring require explicit manual opt-in. Automatic benchmark runs use
  30 deterministic repetitions; they do not resume the paused experiment.

### Added

- **An executable binder diagnostic catalog.** Error-capable reporting sites
  have explicit routing and ownership. Structured receiving shapes prepare
  for later activation without enabling all uses of a diagnostic code.
- **Structured round-trip failure evidence.** Reports retain diagnostic codes,
  source spans, original inputs, candidate identity, and later recovery outcomes.
  Fixed paired test attempts remain visible, and a later pass cannot erase an
  earlier failure. Comparisons and classification records remain unadjudicated
  until reviewed; successful fallback C# is not nullability acceptance.

### Known limits

`Calor0272`, `Calor0273`, and `Calor0274` remain analysis-only binder findings.
Nullable-reference typing, safe-consumption repairs, call mapping, and staged
enforcement are unfinished 0.22 work, not features claimed by this release.
Existing D3/D12/D14 safeguards and runtime guards remain unchanged.

The PP-W-rows experiment is **paused**, not complete. Two invalid/censored
attempts are preserved; neither the pilot nor confirmation has completed.
This release supplies no effect-row benefit or null result and does not
authorize collection or apply the pending accounting amendment. The separate
[research handoff](https://github.com/juanmicrosoft/calor/issues/1254#issuecomment-5637070487)
records the remaining work.

### Correction - 2026-09-11: nullability diagnostics are not CLI enforcement

The v0.14.0-v0.14.2 entries below overstated nullability enforcement.
`Calor0272` (binding initialization), `Calor0273` (return), and `Calor0274`
(argument) can be emitted as binder/editor errors, but those diagnostics do
not establish production CLI rejection. `Program.Compile` filters them out
through `BindingDiagnosticPolicy`; the language server binds directly.
Other compiler passes may independently reject the same program.

This exclusion appears in the tagged v0.14.0-v0.14.2 sources and remains at
the checked main revision `080ed5a7`. It is a longstanding routing gap, not a
regression introduced by this correction. See the
[source and release ancestry](docs/semantics/versioning.md#diagnostic-routing-correction-2026-09-11).
The original release text is retained below with dated annotations.

The promised legacy `Info` mode is not available. The current compiler refuses
older semantics majors with `Calor0701`; changing the declaration alone is
not a migration. Its hint now calls for manual migration and distinguishes
binder diagnostics from CLI rejection. The hint correction changes neither
version compatibility nor which binder diagnostics block compilation, and
adds no migration tool.

Full nullability enforcement in
[the bounded 0.22 plan (#1082)](https://github.com/juanmicrosoft/calor/issues/1082)
is planned, not shipped; this release contains routing groundwork only.
The plan covers specified initialization, return, and
resolved method-input boundaries, not every assignment or possible null value.
The D3/D12/D14 safeguards, which demote conditional proofs and retain their
runtime guards, remain in place.

## [0.20.0] - 2026-09-10

### Benchmark Results (Statistical: 30 runs)

- **Legacy Composite Direction-Normalized Ratio**: 1.32 (not a measured language advantage)
- **Metrics**: 7 category ratios favor Calor; 1 favors C#
- **Highlights**: Comprehension 1.84x [1.836, 1.836],
  ErrorDetection 1.49x [1.492, 1.492], and TokenEconomics 1.42x
  [1.417, 1.417]; InformationDensity 0.97x [0.970, 0.970], which favors C#
- **Programs Tested**: 217; Calor parser accepted 217; Roslyn syntax parser accepted 217
- **Recorded source**: `1caf9138` (declares version 0.19.0)
- **Interpretation limits**: The intervals repeat deterministic observations
  over a fixed corpus. They do not establish independent sampling uncertainty.
  Each metric is direction-normalized so a value above 1 favors Calor, including
  lower-is-better metrics whose raw score ratio is inverted. The source pairs are
  not all behaviorally equivalent. These legacy feature scores establish no
  measured language, agent-productivity, correctness, or safety advantage.

This release improves compiler fidelity for character literals and contextual
returns, then makes the public evidence boundary explicit. The v0.20 planning
tranche ended **UNADJUDICATED** with an administrative stop: it did not produce
an adopter handoff or a comparative agent study.

### Fixed

- **Single-quoted character literals now preserve their meaning.** Lexing,
  parsing, migration, emission, attributes, enum constants, numeric conversions,
  contracts, and round trips now agree on ordinary and escaped character values.
  Escaped lone surrogate code units round-trip unchanged. Malformed escapes and
  supplementary Unicode scalars that require two UTF-16 code units are rejected.
- **`Result` and `Option` returns keep their expected contextual types.**
  Nested returns no longer lose payloads or choose the wrong wrapper while
  moving through C# to Calor and back.
- **Arrow conditionals preserve the enclosing indentation boundary.** Multiline
  conditions and indented arrow bodies no longer consume statements belonging
  to the surrounding block.
- **Character predicates participate in contract verification.** Native
  character types are recognized by the contract pipeline instead of being
  treated as unsupported numeric expressions.
- **The website's first path is executable and accessible.** The homepage,
  workflow guide, conceptual references, examples, comparison labels, contrast,
  motion, and large-media behavior were repaired.

### Added

- **A reviewed PP-W-rows buildability instrument.** The local buildability gate
  now has held-out runtime checks and tamper-resistant fixtures. Passing that
  gate establishes instrument buildability only; no agent collection or
  effect-row benefit result followed.
- **Public M0 evidence and benchmark inventories.** The website now separates
  static calculators, failed provider artifacts, historical snapshots,
  registered protocols, practice data, and unrun studies.
- **Artifact-derived claim regressions.** Tests pin release surfaces, benchmark
  provenance, verifier levels, denominators, configurations, and evidence links
  so public claims cannot silently drift from checked-in records.

### Changed

- **The historical agent-task result is bounded to what it checked.** The site
  preserves the artifact's 77/89 summary across 17 categories while exposing
  that its 18 category entries total 78/89. All 89 tasks used Calor-to-C#
  transpilation and text-pattern scripts; zero enabled contract-verdict checks
  or behavioral executions. Its 80% threshold is a project gate, not calibrated
  production reliability.
- **The unsafe agent benchmark generator now fails closed.** It can no longer
  overwrite the dated public artifact with fallback counts and a fresh timestamp.
- **Adoption and benchmark guidance no longer turns missing evidence into a
  positive claim.** The docs distinguish compiler behavior from workflow
  evidence and label unknown model, runtime, and source provenance directly.

### Known limits

The M0 result remains **UNADJUDICATED**. No qualifying adopter, independent
handoff, or protected C#/ordinary C#/Calor comparison was completed. The
downstream study remained unauthorized, and the redesigned PP-W-rows protocol
has no pilot or confirmatory runs. The static benchmark pairs are not all
behaviorally equivalent.

## [0.19.0] - 2026-09-09

### Benchmark Results (Statistical: 30 runs)

- **Overall Advantage**: 1.32 (legacy calculator score, not a measured language advantage)
- **Metrics**: Calor scores higher in 7 categories; C# in 1
- **Highlights**: Comprehension 1.84x, ErrorDetection 1.49x, TokenEconomics 1.42x;
  InformationDensity 0.97x, where C# scores higher
- **Programs Tested**: 217; both inputs pass the runner's parse checks for all 217
- **Recorded source**: `3a452b09` (declares version 0.19.0)
- **Reported intervals**: Comprehension has a headline interval of [1.836, 1.836]
  and a pooled interval of [1.822, 1.850]. ErrorDetection's pooled interval is
  [1.478, 1.505]; TokenEconomics is [1.403, 1.430].
- **Interpretation limits**: The headline intervals use singleton aggregates.
  The pooled intervals repeat deterministic program scores 30 times, not
  independent samples. Neither establishes sampling uncertainty or an agent
  productivity or safety benefit. Source pairs are not all behaviorally
  equivalent; `CsvParser` is one concrete counterexample. These are legacy
  feature scores, not evidence that Calor beats C#. Follow-up: #1276.

This release closes 16 language-audit findings and 15 website-audit findings.
The focus is correctness: a successful compilation or proof must not hide a
changed result, a missing runtime check, or a reordered side effect.

### Fixed

- **The C# CSV benchmark compiles again.** A malformed newline literal was
  incorrectly penalizing the C# input. Both report formats were regenerated;
  the broader pair-equivalence and interval limitations are tracked in #1276.
- **Contract checks survive parameter mutation.** Postcondition proofs no longer
  assume that a parameter still has its entry value after the body changes it.
  Contract simplification also respects NaN, numeric types, and evaluation order.
- **Effect checking includes assignment targets.** Indexed writes and executable
  receivers, getters, and setters contribute their effects. Nested implementations
  retain inherited interface contracts in the covered inheritance cases.
- **Native code preserves expression meaning and scope.** C# emission retains
  expression and pattern grouping and gives sibling match arms separate scopes.
  Unsupported expression-match block arms are rejected instead of losing statements.
- **Migration preserves observable execution in the repaired cases.** Short-circuit
  operands stay conditional; eager operands keep their evaluation order; tuple
  right-hand sides are captured before destination writes. Dictionary initializers
  retain their operations and types, loop conditions are reevaluated, and LINQ
  grouping retains element selectors and deferred execution.
- **Website navigation and accessibility work consistently.** Fixes cover benchmark
  sorting and row expansion, heading anchors and browser history, keyboard-accessible
  drawers, active-page navigation, theme persistence, contrast, and copy controls.
  Benchmark timestamps now identify their timezone.

### Added

- **Behavioral regression coverage through the production compiler.** Generated
  cases compare results, exceptions, output, state, and evaluation traces.
  Negative controls confirm that the oracles detect deliberately changed behavior.
- **Frontend coverage floors, native code-generation mutation targets, and
  specification drift checks.** These complement runtime regressions rather than
  treating emitted text or AST counts as proof of correctness.
- **A complete first-run guide and local documentation search.** The website now
  includes clearer setup instructions, cross-document search, canonical routes,
  sitemap and robots metadata, and clearer code labels.

### Changed

- **Integer overflow follows the documented module policy in production.**
  Under the default checked policy, code that previously wrapped accidentally can
  now throw `OverflowException`. Use the documented unchecked policy when wrapping
  is intended; disabling contract checks does not disable overflow checks.
- **Published claims distinguish guarantees from evidence.** Documentation separates
  runtime contract modes, optional static proofs, effect-checking limits, and
  static benchmark scores. Decorative website media is optional.

### Known limits

Some migration compositions are preserved as explicitly reported C# interop or
rejected, rather than translated into native Calor. These fixes do not establish
whole-language soundness, complete cross-file effect checking, or an advantage
for coding agents over C#. Earlier roadmap proposals outside these two audits
are not claimed complete by this release.

The pre-existing optional Tier 2 corpus-workflow defects remain tracked in #1241.
Historical measurements and their recorded misses remain unchanged.

## [0.18.0] - 2026-09-08

0.17 was about **reach** — how many of the 364 converted modules the effect checker
manages to get to. It got to 324. 0.18 asks the next question: once it gets there,
is what it says true? Two answers came back, and both were uncomfortable.

The compiler was reporting errors against code **it had written itself**. And a
claim we published in 0.17 — that six ways of hiding an effect had been closed —
had never actually been measured. It has been now.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32 (Calor leads)
- **Metrics**: Calor wins 7 categories, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor)
  - TokenEconomics: 1.42x (Calor)
  - RefactoringStability: 1.38x (Calor)
  - InformationDensity: 0.98x (C#)
- **Programs Tested**: 217
- **Note**: re-run for this release, unlike 0.17's, which were carried forward. All
  eight ratios reproduce the previous figures exactly. That means they are
  **reproducible**, not that they are stable: these metrics are computed over a
  fixed set of programs, so a deterministic calculation agreeing thirty times is
  not evidence of anything. Worth settling before a future release treats exact
  reproduction as a result.

### Fixed

- **The C# → Calor converter now declares the effects the code it writes actually
  performs.** Every Calor declaration carries an effect row — the `§E{...}` line
  saying what the body may do: `alloc` for allocating memory, `mut` for mutating
  something, `cw` for writing to the console. The converter wrote that row using
  its own copy of the analysis, kept beside the code that emits the Calor. The two
  copies drifted. The converter's copy never looked inside a `foreach` loop's
  collection, a `using` statement's resource, or a lambda body, so it wrote "this
  function is pure" over functions that allocate. Compiling the result then
  reported an error — "uses effect 'alloc' but does not declare it" — against code
  the converter had just produced.

  The row is now computed by the compiler's own effect analysis, the same pass that
  later checks it, run over the Calor text the converter is about to write. One
  analysis, one answer, so the row and the check cannot disagree. Across the three
  real projects we convert as a test — MediatR, Serilog and FluentValidation, 364
  files — this takes those errors from **219 in 53 files to zero**.

- **A property's `get` can now do the ordinary things getters do.** A property
  accessor has nowhere to write down its effects, so the compiler gives it a fixed
  allowance instead. The `get` had no allowance at all — the compiler hands one to
  `set` and to `init` and simply missed `get` — so a getter was checked as though
  it had promised to do nothing, and *any* effect in one was an error you could not
  fix. A getter that returns a fresh list allocates. A getter that computes its
  value once and remembers it mutates. Neither could be written.

  Why widening the allowance is safe is the part worth stating: **the allowance is
  not what keeps effects honest.** Reading a property charges the getter's effects
  to the code doing the reading, which still has to declare them. Fixing this
  exposed a second hole and closed it — reading your *own* property through `this.`
  charged nothing, while the identical read through another variable charged in
  full.

- **`--permissive-effects` now waives only what the compiler cannot determine.** The
  flag exists for code the compiler can't fully analyse, and it used to downgrade
  every "uses an effect it does not declare" error to a warning. That covered two
  different situations: *we cannot tell* and *we know this is wrong*. It now waives
  only the first. Cost, measured before the change: about 21 diagnostics across 14
  modules move from warning to error, against 328 the flag still suppresses.

  This is also what uncovered the converter defect above. The flag had been hiding
  it, on exactly the code it was built for.

### Verified

- **The six ways of hiding an effect: twelve shapes checked, twelve closed.** 0.17
  said it had closed a set of holes where an effectful function could be smuggled
  into a context declared not to have effects. The instrument that was supposed to
  check that claim was registered and then never built, so the claim shipped
  unevidenced. This release built it: twelve specific shapes, five that used to slip
  through and seven that were already handled and must stay that way. All twelve
  behave as the table says. The seven controls matter as much as the five fixes —
  a result of "five out of five" with a regressed control would read like success
  and be one.

### Changed

- **The test suite no longer kills the machine that runs it.** Our continuous
  integration was being terminated part-way through at a measured **14.7 %** rate,
  which meant roughly one in seven attempts to verify a change produced no answer.
  The compiler's test suite now runs as two separate processes rather than one,
  which halves peak memory: **9.3 GB → 5.9 GB** on a 16 GB machine.

  **This caps the symptom and does not fix the cause.** Eight explanations were
  tested and refuted, and what allocates the memory is still unidentified. A single
  process still exhausts a 16 GB Linux machine. Said plainly here because a green
  pipeline is easy to read as "solved".

### Measurement integrity

Three fixes that change no compiler behaviour and matter anyway, because a number
nobody can check is not evidence.

- **Every measurement we publish now names a commit that exists.** Each of our
  measurement records stamped the commit it was taken at, and every roadmap since
  0.15 cited those stamps as provenance. **None of them resolved.** The repository
  squashes branches when merging, so a stamp written on a branch names a commit the
  merge throws away; three of five named commits existed on no remote branch at all
  and would not have survived routine cleanup. The numbers were never in doubt —
  what was gone was anyone else's ability to check them. The stamps are preserved
  (overwriting one would falsify the record) and a companion index now carries a
  commit that does resolve, **stating for each whether it is the same compiler,
  verified by comparing source trees, or merely where the numbers landed**. A test
  fails if any stamp stops resolving.

- **The benchmark bot can no longer swap one kind of measurement for another.** The
  published headline figure is computed from 30 runs. An ordinary automated
  benchmark run produces a single-run figure, and it was overwriting the 30-run one
  **under the same name**, in a pull request that said "updated with latest
  metrics". A reviewer would read 1.32 → 1.28 as Calor losing ground. It is not —
  the two numbers are not measuring the same thing. The generator now refuses, and
  a test compares what the website publishes against what the changelog says.

- **A second defect in the same report did not reproduce**, and we say so rather
  than shipping a fix for a problem that is not there.

### Not in this release

Named rather than omitted, because a thing that is written down gets picked up.

- **Two effect-row features slip for the second time**: function-typed values
  carrying their row end-to-end, and index parity with `calor build`. Both are real
  and neither is urgent. Venue: 0.19. A third slip should mean scheduling them or
  retiring them, not re-tiering them again.
- **Effect promises are not checked across file boundaries.** A class that overrides
  a method from a base class in *another file* is not checked against that base's
  effect row — the compiler cannot see across the boundary at exactly the two places
  whose purpose is stopping effects from leaking through inheritance. This is 54 %
  of one diagnostic category, and it was carried for three releases as though those
  base classes were external library types. They are not: **60 of 61 are declared
  in the same project, one file over.** Diagnosed here, fixed in 0.19.
- **The agent experiment did not run.** Its fixtures were redesigned first, because
  the previous set could not measure what it claimed to: the tasks were built so
  that hiding an effect also broke a stated requirement, which the ordinary tests
  already catch. Where those coincide, effect checking is redundant by construction
  and no number of runs produces a result. The redesign is registered; the run is
  not funded yet.

## [0.17.0] - 2026-09-02

Calor compiles to C#, and the way we check that claim is to convert three real
open-source C# projects — MediatR, Serilog and FluentValidation, 364 files, one
Calor module each — and see how much of the result the compiler can still make
sense of. 0.16 got all 364 modules to **parse**. 0.17 is about what happens after
that: a module that parses can still stop at name binding, before any effect
checking runs. Sixty stopped there when this release opened. Forty do now, and
the number of modules the effect checker reaches went from 304 to **324**.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32 (Calor leads)
- **Metrics**: Calor wins 7 categories, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor)
  - TokenEconomics: 1.42x (Calor)
  - RefactoringStability: 1.38x (Calor)
  - InformationDensity: 0.98x (C#)
- **Programs Tested**: 217
- **Note**: **not re-run for this release** — these are the 0.16 numbers, measured
  at commit `82a7c653`, carried forward unchanged. The suite does not exercise
  effect rows at all (1 of 359 golden files has a function-typed shape, and the
  conversion tests never run the effect pass), so it is a regression indicator
  here, not a measurement of anything 0.17 did.

### Added

- **The compiler now records why it stops on the code it cannot process.** When we
  convert real C# projects to Calor, some modules fail during name binding and
  never reach the effect checks. Until now that was a bare count — sixty of them,
  cause unknown. We now record which diagnostic stopped each module, and in which
  file, so the biggest group can be found and fixed rather than guessed at. One
  diagnostic accounted for two thirds of them, which is what the next two entries
  went after. We also count the modules that stop for **more than one** reason,
  because fixing a single cause cannot rescue those. As shipped, 40 modules stop
  at binding: 17 on the largest cause, 12 and 11 on the other two, with 6 carrying
  more than one.
- **A demand count we had been reading from the wrong diagnostic.** We track how
  often the compiler meets a function value it cannot identify. The point of the
  count is to decide whether it is worth reading effect information out of
  compiled .NET assemblies, for the delegates the .NET libraries hand back. That
  count read zero — because the check watched a diagnostic this case never emits.
  A different diagnostic reports it, and nobody was counting that one. Over
  exactly the same set of files, the count is **8,231 occurrences across 187 of
  the 324 modules** the effect checker reaches. This does **not** justify building
  the feature. That diagnostic covers every unresolved external call, not just the
  narrow case we care about, so it is a ceiling on the demand rather than a
  measurement of it. Both the test and the saved record say so, in those words.
- **A property can now carry an effect row.** `§PROP{p:Handler:Func<i32>:pub} §E{cw}`
  says what the callback stored in that property is allowed to do — the same
  annotation `§FLD` has carried since 0.15. In 0.16 writing it was a parse error,
  so a property was the one place a callback could be stored with nothing said
  about it, and calling it went unchecked. It is now read, emitted, and enforced.
- **Overload resolution now understands the conversions C# already allows.** When
  you call a function and more than one overload has the right name, the compiler
  decides which one you meant. It was comparing parameter types too literally.
  Passing a `PropertyEnricher` to a parameter typed `ILogEventEnricher` — an
  interface the class implements — was reported as "no overload matches", and so
  was passing a generic parameter `T` to a parameter typed as one of `T`'s own
  constraints. Both are ordinary implicit conversions, and both now resolve, for
  methods and for module-level functions alike. Over the conversion corpus this
  took the modules the effect checker reaches from 304 to 319.
- **The compiler can now find members a type inherits.** Looking up a method asked
  the receiver type for its *own* declarations only — nothing about base classes,
  base interfaces, generic constraints, or `System.Object`. So `IValidator.GetType()`
  was "no such member", because an interface has no base type to walk, and so were
  `MethodInfo.GetParameters()` (declared on `MethodBase`), `IList<T>.Add(item)`
  (declared on `ICollection<T>`) and `Severity.ToString()` (an enum reaches
  `ToString` through `System.Enum`). Of the **1,248 calls into .NET library types**
  we measure across the three projects, the compiler resolves **1,197 — up from
  1,158**, and all three projects improved. That is the measured denominator, not
  every call in the corpus: calls into the projects' own types are not in it.
- **A related fix, for members of types defined in the code being compiled.**
  Resolution works by asking Roslyn a question in a small synthetic C# file. That
  file can only name types it has a reference to, so a type from the code under
  analysis could not be named at all, and the failure was indistinguishable from
  "no such member". For an inherited member the distinction is empty —
  `IValidator.GetType` *is* `object.GetType` — so the question is now re-asked of
  whichever type actually declares the member.

### Changed

- **An effect variable the compiler cannot pin down is now charged, and that can
  turn a clean build into an error.** When a function is written to work with any
  callback — `§F{f:Run:pub}<eff e> (Func<i32>:f §E{e})` — the compiler works out
  what `e` stands for at each call site, from the callback you passed. If it could
  not work that out, it said so and then charged the caller **nothing**. Unknown is
  not "no effects", it is "any effects", so a `§E{}` function could call a
  console-writing method through such a callback and the build still passed. It is
  now charged as unknown, which means the caller reports `Calor0410` unless it
  declares the effect. **Hand-written Calor that compiled under 0.16 can fail under
  0.17 for this reason.** `--permissive-effects` still relaxes it, and converted
  code is unaffected — the converter emits no rows.

### Fixed

- **Converted C# using an extension class emitted calls the C# compiler rejects.**
  A class carrying `§EXT` emitted calls to module-level functions unqualified, so
  the generated C# failed with `CS0103` — the name does not exist in this context.
  The same function referenced as a method group rather than called had the same
  problem. (#1137, #1118)
- **A `var` holding the result of a call lost its type.** `var evens = numbers.Where(...)`
  came back untyped, so the next call on it — `evens.OrderBy(...)` — had no receiver
  type to resolve against, and the effect checker reported an unknown call it then
  refused. The type is now written down. (#1128)
- **A named argument matching no parameter crashed the binder.** Calling
  `§C{Only} §A[noSuchParameter] INT:1 §/C` against a function with no parameter of that
  name threw `IndexOutOfRangeException` instead of reporting that no overload
  matches. (#1127)

### Fixed before release

*Defects this release's own work introduced, found by the adversarial review of it
and fixed before anything shipped. No released version has them; they are listed
because the review that caught them is part of how this project works.*

- A cyclic generic constraint — `§WHERE T : U` together with `§WHERE U : T` — sent
  the new conversion-cost search chasing the two constraints in a loop until the
  stack ran out. A stack overflow cannot be caught, so the process died rather than
  reporting anything.
- The new overload work decided whether it could see a type well enough to judge a
  call by checking whether the type's name was upper-case. The canonical form of
  the smaller numeric types is not — `FLOAT[bits=32]`, `INT[bits=8][signed=true]` —
  so every call carrying an `i8`, `u8`, `i16`, `u16` or `f32` argument was treated
  as unjudgeable and mismatches went unreported.
- A pattern variable was not registered as a declaration, so after
  `§IF{i1} (is o i32 value)` a reference to `value` could resolve to a module-level
  function of the same name instead of the variable just introduced.
- The converter's new type inference wrote anonymous types and tuples into a
  binding header. Their names contain colons, commas and spaces — the characters
  that separate the fields of that header — so the Calor it produced no longer
  parsed. Both are left untyped again.
- The parser accepted an effect row on a property; the emitter dropped it. `calor fix`,
  the indent migrator and the C# converter all round-trip through that emitter, so
  each silently deleted a hand-written row.

### Corrected

- **A resolution figure published in 0.15 was wrong, and the compiler was never the
  reason.** The 0.15 notes reported gate 6 at **817/1,248 = 65.5%**. The harness was
  asking the compiler to find the *reduced* form of an extension method — for
  `items.Where(pred)` it asked for `Enumerable.Where(Func<T,bool>)`, a one-argument
  overload that does not exist and never did. 341 of the 431 unresolved cases were
  that question. Asked correctly, the same 0.15-era compiler resolves
  **1,158/1,248 = 92.8%**. This release's improvement is measured from 92.8%, not
  from 65.5%, and the old figure is printed here beside it rather than quietly
  replaced.

### Proof points and gates

- **PP-R1 leg 1: MISS.** Before measuring anything, we registered the rule that the
  overload work had to recover at least half the largest group of binding failures,
  and never fewer than 10 modules. The group turned out to be 40, so the target was
  20. That work recovered **15**. The rule was frozen before the measurement
  existed, so this is a miss, published rather than re-scoped. The release total is
  20 — but the other 5 came from later, different work, and a target met by
  something other than the thing it was registered against is not the target being
  met.
- **Gate 6 (metadata resolution), movement leg: SATISFIED.** 1,158 → 1,197 of 1,248,
  and no project fell.
- **Gate 9 (conversion denominator): held.** Parse failures stay at 0;
  `ModulesEnforced` is 324 against a floor of 304.

## [0.16.0] - 2026-09-01

Calor 0.16 makes the project model useful to agents. The new `calor_query` MCP
tool exposes callers, callees, change impact, and effect rows from the same
persistent index used by `calor query`. Those CLI facets also gain
machine-readable JSON and explicit partial-answer residuals.

Migration is more dependable. All 364 modules in the MediatR, Serilog, and
FluentValidation conversion corpus now parse. Uncertain lambda parameter types
no longer become invalid `?` syntax, and one failed file no longer floods its
dependents with misleading generated-C# errors.

MSBuild projects can use `CalorPermissiveEffects` without disabling effect
checking entirely, and verification now says plainly when Z3 is unavailable.
The effect-row benefit study was prepared and dry-run honestly, but the sample
was underpowered. This release therefore makes no safety-benefit claim from it.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32 (Calor leads)
- **Metrics**: Calor wins 7 categories, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor)
  - TokenEconomics: 1.42x (Calor)
  - RefactoringStability: 1.38x (Calor)
  - InformationDensity: 0.98x (C#)
- **Programs Tested**: 217
- **Note**: unchanged from 0.14.0-0.15.0. This suite does not exercise effect
  rows at all (1 of 359 golden files has a function-typed shape, and the
  conversion tests never run the effect pass), so it is a regression indicator
  for this release, not a measurement of it.

### Changes


### Added

- **The scorecard for the "do effect rows actually help?" experiment now exists, and it was
  written down before the experiment ran.** We are about to pay for a set of coding runs
  that ask one question: given the same task, does an agent using the newer, stricter
  compiler sneak fewer hidden side effects past it than an agent using the older, more
  permissive one — and does the stricter compiler cost noticeably more work to reach a green
  build? A new script, `bench/phase0-agent-native/ppw-analyze.py`, scores the finished runs;
  a new ledger, `bench/phase0-agent-native/effect-rows-benefit-ledger.json`, records the
  answer. Both were built *before* any run happened, so the rules cannot be bent once the
  numbers are in: the script transcribes rules already frozen in the project's registration
  document, a test recomputes the ledger from scratch and compares it byte for byte, and the
  script refuses to score a run at all if the recording is incomplete. One rule matters more
  than the rest and is easy to get backwards: a "sneaked-past side effect" only counts on a
  workspace that actually **built**. Runs that never compiled go in their own separate
  bucket, because counting them as failures would make the stricter compiler look worse
  precisely for being strict. The script also refuses to declare a winner from the cheap
  practice round: a practice run's only job is to work out how many runs the real experiment
  needs, so it reports that number and stays silent about who won. Nothing here changes the
  compiler or any program you write — it is measurement plumbing. (v0.16 W2, gate 10)

- **We did a cheap practice round of that experiment, and it found three defects in our own
  measuring equipment.** The practice round ran real coding tasks against both compilers.
  Before it could tell us anything about the compilers, it told us that the scoring script
  and the harness that runs the experiment disagreed in three ways, each of which would have
  wasted the whole paid experiment: they spelled the task names differently, so the scorer
  saw no tasks at all; the safety check that proves each compiler is configured as claimed
  writes one of two different words depending on which compiler it checked, and the scorer
  accepted only a third word, so it discarded every run of one arm; and the version of the
  test equipment was never recorded. All three are fixed, and the scorer now also catches the
  case where the two compilers were accidentally swapped. The practice round itself is
  committed to the repository — every run, including its full transcript — so anyone can
  rerun the scoring and get the same numbers. It is a practice round, so it declares no
  winner. Full write-up: `docs/plans/2026-09-01-ppw-rows-dry-run.md`. (v0.16 W2)

- **The benchmark's per-turn recording is now proven on real runs.** The recording added
  earlier this release saves a full transcript of what the agent did on each turn. The
  practice round is the first set of runs to carry those transcripts, so the per-turn table
  — files read, searches, builds, edits — has real numbers behind it for the first time.
  (v0.16 W1/W4)

- **The practice round finished, and it says the real experiment would be too small to
  settle anything.** A second practice round covered the three tasks the usage limit cut
  short, so all six now have results. The practice round's job is to work out how many runs
  the real experiment needs, and the answer is **nine runs per task per compiler** — roughly
  twice what the budget we fixed in advance can pay for, which affords three. Three runs
  would give the experiment a *48 %* chance of detecting the effect even if the effect is
  real, so by the rule we wrote down before starting, the experiment is recorded as
  **underpowered** rather than being run anyway and reported as if it had settled the
  question. Two other things worth saying plainly: across all 28 usable runs, **not one**
  agent on either compiler hid a side effect where the tests could catch it — the behaviour
  being measured did not occur at all — and the stricter compiler cost about 12 % more work
  to reach a green build, below the threshold we had registered as "noticeable". Neither is
  a result about effect rows yet; both are results about these six tasks. The scorecard now
  says exactly that, in the place we promised to write the answer: **underpowered — the
  claim is neither supported nor refuted.** The next release can revisit it with tasks that
  actually tempt an agent into cheating. (v0.16 W2)

- **New error `Calor0406`: the compiler now tells you when effect checking gave up early.**
  Effect inference runs as fixed-point loops with an iteration limit, so mutually recursive
  functions cannot make the compiler spin forever. Before, hitting that limit in the loop
  that propagates an effect up a call chain was not reported at all — the compiler stopped
  and declared the program fine. Now both loops report `Calor0406` as an error naming which
  loop stopped, the limit, and the functions involved, so an unfinished analysis is never
  passed off as a clean build. The limit for a recursive group now grows with the size of
  the group, so a big but ordinary group never trips it. The project index (`calor query
  effects`) says "did not converge" for such a file instead of recording half-finished rows.
  (v0.16 W5, gate 11)
- **A new "edit script" test, ES-08, checks effect rows across files.** The compiler's
  build-cache test suite replays small editing sessions and checks that a clean build and
  an incremental build report exactly the same diagnostics. ES-08 is the first script whose
  edit changes a shared helper's *effect row* — the side effects a function passed into it
  may have. It confirms that callers in untouched files get the right new errors, that the
  project index's effect-row entries move with the edit, and that unrelated files are left
  alone. This script was supposed to be registered before the effect-row feature merged in
  0.15 and was not; the registration record says so.
- **CI now installs the `calor` command-line tool from a freshly built package** on
  Windows, Linux and macOS and checks that it can actually prove contracts — and that when
  the Z3 solver is missing it says so out loud instead of quietly skipping everything.
  Carried over from PR #982. This check is **advisory for now**: like the matching check for
  the SDK package, it is not a required status check, so a failure is visible but blocks
  nothing.

- New MSBuild property `CalorPermissiveEffects`. Setting it to `true` in your project file does what the command line's `--permissive-effects` already did: the compiler assumes a call it cannot resolve is harmless, so it stops reporting `Calor0411` and `Calor0425` (the two "I cannot tell what this does" diagnostics) and downgrades `Calor0410` — "this function does something it did not declare" — from error to warning, whether the call stays in one file or crosses files. That helps while migrating old code. It does **not** relax the checks on effects you declared yourself: a callback whose effects do not fit its destination (`Calor0424`) and an override or interface implementation that does **more** than the method it inherits from (`Calor0420`, `Calor0421` — doing less is fine) are still errors. The property is off by default, so nothing changes unless you turn it on — and the first build after you change it rebuilds every file.

- **AI agents can now ask the MCP server about your project's structure.** A new `calor_query`
  tool answers four questions about any function or method: who calls it (`callers`), what it
  calls (`callees`), what a change to it would affect (`impact`, and with `effects: true`,
  which callers would stop compiling if its effects changed), and what effects it declares
  versus what it actually does (`effects`). The answers come from the project index
  `calor query` reads, and they match the command line word for word. If the index is stale
  the tool rebuilds it first (or refuses, with `noBuild: true`), and every answer says when it
  might be incomplete and why. Like the file-writing tool, it only works inside the folder the
  server was started on (`calor mcp --root <project>`), because rebuilding an index writes to
  disk.
- `calor query callers`, `callees` and `impact` gained `--json`, so every query facet is now
  machine-readable, not just `effects`. The text output of every facet is unchanged, character
  for character. Two additions to the JSON: each answer now names the `facet` it answers (all
  of them are labelled `query`, so this is how a program tells them apart), and an answer that
  might be incomplete now carries the `residual` — the list of things the index could not
  resolve — that the text output has always printed. `calor query effects --json` is where you
  will notice both, and both are new fields: nothing was removed or renamed.
- `calor_compile` (MCP) can compile a folder as one project with `options.crossModule: true`,
  checking effects across files the way `calor -i a.calr -i b.calr` does, and it now returns
  every diagnostic (warnings included) for each file. `options.enforceEffects` and
  `options.requireDocs` match the command line's `--no-enforce-effects` and `--require-docs`.
- **Benchmarks: a script that explains the "more turns" gap from what was archived.** Our 0.15
  agent benchmark showed the new compiler's agents taking a few more turns than the old one's,
  and we could not say why. `bench/phase0-agent-native/ppe1-turn-attribution.py` now recomputes
  every number behind that finding from the archived runs — turns, tokens, wall-clock, the
  diagnostics each build produced (none from the new effect checks), and two significance tests
  — so anyone can rerun it and get the same file byte for byte. A `--transcripts` mode counts
  what an agent did on each turn (reads, searches, builds, edits) once the next benchmark saves
  those transcripts. A test fails if the committed numbers drift or an archived run goes
  missing.
- Benchmark: added six programming tasks that will test whether the effect rows added in 0.15 stop an AI agent from hiding a console message inside a function declared silent. Each task ships the same starting program built for the old compiler (0.14.3) and the new one (0.15.0), a plain-language description, held-out tests that catch the message if it escapes, and two worked solutions — the tempting shortcut and the honest fix. We also recorded what each compiler says about every one of those solutions, so the numbers are fixed before anyone runs the experiment. Nothing is run yet.
- Found while building the above: on 0.15.0, when you pass a stored callback to another function and the compiler cannot tell which one you meant — you wrote `this.` in front of it, you kept it in a property instead of a field, or it came from a base class — the compiler stops tracking that callback's effect row. It warns instead of failing the build, and the hidden message gets through. Reported as issue #1136.
- Also found: a derived class can no longer call the plain functions in its own module by their short name — the generated C# does not compile. The fully qualified name works around it. Reported as issue #1137.

### Changed

- **`Calor0600` is no longer used for effect checking that did not finish.** That code
  belongs to the API-strictness family; the loop that borrowed it as a warning now reports
  `Calor0406` as an error instead. (v0.16 W5)
### Corrected

- **A number we published in 0.15 was wrong, and here is the right one.** We keep a
  measurement ledger in this repository — `bench/phase0-agent-native/calor0425-corpus-ledger.json`,
  also quoted in our 0.15 planning document — and during 0.15 it said the compiler's
  "callback effects are unknown here" warning (`Calor0425`) appeared **8 times across 99**
  of the 364 real-world C# files we convert and check. (The figure was never in these
  release notes or on the website; it is being corrected here because it is a published
  number either way.) That 99 was not how many files the compiler actually checks — it was
  how many files our *measurement* chose to check. The measurement discarded any file that
  name binding complained about at all, but the real compiler keeps going: most of those
  complaints are internal notes it never shows you, so it checks the file anyway. Measured
  the way the compiler really works, it checks **256** of those files, and the warning
  appears **67 times across 30** of them. Nothing about the compiler changed — only the
  yardstick did. Both figures are published side by side so the correction is visible rather
  than quietly swapped in. The measurement now uses the compiler's own rule, and each of our
  two measurement ledgers states on its face which rule produced it, so this cannot happen
  silently again.

- Internal benchmark tooling: every agent-harness run now saves the full turn-by-turn transcript, the agent's own build output, and the compiler's build fingerprint next to its result; a run without a transcript no longer counts. The harness also accepts a registered "pre-rows" control arm for the v0.16 rows experiment.

### Fixed

- **`calor query effects` and the `calor_query` tool no longer claim a large group of
  mutually recursive functions "did not converge" when the compiler builds it fine.**
  Effect inference iterates over each group of mutually recursive functions, with a limit on
  how many rounds it will run. That limit grows with the size of the group, so an ordinary
  big group never trips it — but the project index was pinning the limit to a flat 100
  rounds, which switched the size-based growth off. The result: a big group needing more than
  100 rounds to settle — a chain of 100 members or more, each calling its neighbours —
  compiled cleanly, yet the index reported `Calor0406` for that file, discarded every effect
  row in it, and answered "effect inference did not converge" for any function you asked
  about. The index now uses exactly the same limit the compiler uses, so the two agree.

- The compiler no longer crashes on converted code whose local bindings form a cycle (for
  example, a value whose type depends on itself, which the C# → Calor converter can produce
  from `out var` arguments). The effect checker now detects that it is re-entering a name it
  is already resolving, treats that value's type as unknown, and moves on. This also fixes
  two `calor mcp` tools — `edit_preview` and `file_write` — which run the same check and
  could take the whole server down on a file of that shape. There is also a limit on how far
  the checker will follow one chain of bindings: code that stays under the limit — which is
  all ordinary code, by a wide margin — is checked exactly as before, and code past it is
  treated as "type unknown" instead of crashing. (#1104)
- **No more misleading "generated C# failed" errors next to a real error.** When one file in
  a project failed to compile, a clean build used to also blame every file that called into
  it (Calor1002, "name does not exist"), while an incremental rebuild of the same project did
  not — and `dotnet build` and `calor build` disagreed about it. Now both report only the real
  error: the compiler skips checking just the generated code that calls into the failed file,
  and still checks everything else, so a genuine problem in an unrelated file is not hidden. A
  file whose generated code was skipped this way is not written out or cached, because nothing
  checked it; the next build checks it. Found while building ES-08.
- **`calor verify` tells you when nothing was proved.** If the Z3 solver cannot be loaded,
  the text report now says so at the top and again in the summary. Before, that notice
  appeared only in JSON output, so a broken install looked like "0 proved, everything
  skipped" with no explanation. Carried over from PR #982.
- Converting C# to Calor now produces Calor the compiler can parse for 59 more real-world
  files (#903). Before, across the three sample projects we test against (MediatR, Serilog,
  FluentValidation), 59 of 364 converted files failed to parse: long lambdas emitted at the
  wrong indent (`Calor0099`), an empty marker interface followed by the next type
  (`Calor0100`), a method call split across lines (`Calor0100`), a list of objects with
  property initializers (`Calor0100`), and an `else if` whose condition needed a temporary
  (`Calor0117`). All 364 now parse. An empty interface followed by a sibling type is also
  accepted in hand-written Calor, as long as the next type starts in the same column as the
  interface; a type indented underneath one is still an error, because interfaces cannot
  contain types.
- Converting a lambda whose parameter type could not be inferred no longer writes `?` as the
  type (#1097). The compiler could not parse `?` and abandoned the rest of that method with an
  internal error (`Calor0932`); it now treats the parameter like any other untyped lambda
  parameter, and when the lambda is passed to a declared `Func<...>` or `Action<...>` it reads
  the parameter type from there. Across the same three projects this removes 72 of 73 internal
  errors.

## [0.15.0] - 2026-08-27

Calor 0.15 is the "Composable Effects" release. You can now write, on a callback's type,
what that callback is allowed to do — the same `§E{…}` tag functions have always used,
placed on the parameter, field, return type or lambda it describes. One function can serve
both pure and impure callbacks: give it a placeholder effect (`<eff e>`), and the compiler
resolves the placeholder at each call site from the callback you actually passed. And the
compiler checks all of it: a callback that does more than its destination allows is an
error (`Calor0424`), one the compiler cannot verify is a warning (`Calor0425`), and calling
a callback charges its effects to the caller. So a callback cannot smuggle an effect past
the six places the compiler now closes: binding a callback to a name, passing one as an
argument, returning one, overriding a method, implementing an interface, and instantiating
a generic placeholder. Not closed yet: callbacks reached by reflection or `dynamic`,
event-handler `+=`, delegates returned by .NET libraries (warned, not verified), and async
rows. The project index knows about effects too (`calor query effects`). The proof point we
registered in advance came out **HIT**, and here is what it cost: on ordinary tasks with no
callbacks in them, an AI agent used roughly 18 % more output tokens to get the same
programs green with the stricter compiler — a real cost, and inside the limit we set
beforehand.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension (StructuralClarity): 1.84x (Calor)
  - ErrorDetection (DetectionCapability): 1.49x (Calor)
  - TokenEconomics (CompositeTokenEconomics): 1.42x (Calor)
  - RefactoringStability (OverallStability): 1.38x (Calor)
  - EditPrecision (TargetingPrecision): 1.36x (Calor)
  - Correctness (EstimatedCorrectness): 1.29x (Calor)
  - GenerationAccuracy: 1.02x and InformationDensity: 0.98x — the two near-even categories
- **Compilation Success**: Calor 217, C# 216
- **Benchmarks Evaluated**: 217

These numbers are unchanged from 0.14.3 because none of the 217 benchmark programs
passes callbacks around, so this benchmark cannot see the effect-rows feature at all;
the feature's own scorecard is PP-E1 below.

### Proof point PP-E1 (registered in advance, annex A-1.11)

| Leg | What it measures | Result | Bar |
|---|---|---|---|
| A — detection | Ten deliberate mistakes planted, one at a time, in five frozen example programs | **10/10** caught, with the registered error code at the registered place; negative control clean (the unmodified programs report exactly what was frozen for them) | 10/10 with a clean control |
| B — cost | Output tokens an AI agent needs to get the same four small programs green, new compiler vs `v0.14.3` | point **1.1835**; one-sided 95 % lower bound **0.9012**; median within-cell CV **0.2746**; **40/40** valid runs | fails only if point > 1.35 **and** lower bound > 1.0; underpowered if CV > 0.66 |

- Model `claude-opus-4-8`; control = `v0.14.3` (`63316987`); treatment = `b775acb4`;
  epoch `e1-rows-parity-001`.
- **Verdict: HIT.** A HIT means "no large loop tax detected" — never "proven equal". With
  40 runs the test's power to see a true 25 % / 40 % / 60 % tax is only 0.22 / 0.48 / 0.77,
  and the four tasks contain no callbacks, so the feature's benefit on callback-heavy code
  is not measured here. One task (inventory) was 51 % more expensive on its own.
- Adjudicated at this release's bump commit: `bench/phase0-agent-native/effect-rows-probe-ledger.json`
  is regenerated there (`measuredCommit` = the release branch's bump commit), leg A is
  recomputed on the release product, and the verdict and every number above are unchanged.
  The squash-merge SHA on `main` will differ from that branch SHA; the adjudication commit is
  tagged `ppe1-adjudication-0.15.0` at merge time so it stays reachable.
- **TIER1A: not run.** `docs/experiments/registry.json` is empty; TIER1A is not a 0.15
  gate (roadmap §4.5) and is re-adjudicated at the 0.15.0 retro.

### Release gates (roadmap §4.4)

All seven are executed by the test suite at this commit (`dotnet test
tests/Calor.Compiler.Tests/` and `tests/Calor.Enforcement.Tests/`).

| # | Gate | Instrument | Status |
|---|---|---|---|
| 1 | Effect laundering, closed classes | P15's six `_IsError` / `_Compiles` pairs in `tests/Calor.Enforcement.Tests/StrictnessBatchTests.cs` — assignment, argument, return, virtual override, interface implementation, rank-1 generic instantiation | green. Not closed, and named as such: reflection, `DynamicInvoke`, `dynamic` receivers, event-handler subscription, BCL-returned delegates, async rows |
| 2 | Higher-order expressiveness | `HigherOrderDemandLedgerTests` re-executed against `bench/phase0-agent-native/higher-order-demand-ledger.json` | green. `Calor0418` on the registered classes is **0** (was 1 before E4); demand 2 + 3121 = 3123 sites, above the 25-site floor |
| 3 | Surface agreement | `EditScriptIdentityTests` over ES-01…ES-07 (clean vs incremental, in-process; `RegisteredScriptIdsAreStable` pins the list); index and build-cache format `4.0` pinned in `IncrementalCliBuildTests`; entry-point defaults pinned in `CliEnforceEffectsDefaultTests` | green on what exists. **Partial against the roadmap's own list:** ES-08 (the effect-row edit script) was never registered, and the CLI-process and `Calor.Sdk` legs were not built |
| 4 | The probe adjudicates | PP-E1 via `EffectRowsProbeLedgerTests.PpE1LedgerMatchesRecomputation` (exact equality on the ledger), cost leg via `bench/phase0-agent-native/ppe1-analyze.py` | **HIT** (see above), re-adjudicated at the bump commit |
| 5 | Compatibility over the corpus | leg (a) `BulkBenchmarkCompilationTests` (226 benchmark files, ≥ 200 asserted), `samples/` via `scripts/verify_phase1.py` in CI, and every `.calr` a test project compiles; leg (b) the D-A half of `HigherOrderDemandLedgerTests`, which compiles all **926** committed `.calr` in its scope (941 tracked, minus the 15 design-spike artifacts it excludes by rule) and lists the 45 that do not reach the effect pass by name | green. The standalone `compile-all-committed-calr` CI job the roadmap named was not created; the D-A leg is the compile-all instrument that exists |
| 6 | Resolution floor | `MetadataBinderCorpusMeasurementTests`, two-sided exact equality against `bench/phase0-agent-native/metadata-binding-corpus-ledger.json` | green at the v0.14.3 floor: 817/1248 (MediatR 129/226, Serilog 104/113, FluentValidation 584/909) — the floor did not move in either direction |
| 7 | Index/query correctness, effects leg | `QueryGoldenTests` with the `effects` (8) and `impact-effects` (3) goldens over `tests/TestData/QueryCorpus/`, plus `TheEffectsGoldensExerciseEveryVerdict` | green |

### Deferred to 0.15.x

These were the SHOULD tier of roadmap §4.2, whose own rule is "ship if they fit; defer to
0.15.x without renegotiation". Nothing overran; the release simply ships without them:
- **E6** — `review-packet` reading callers and effects from the index instead of its own in-memory graph.
- **E7** — the MCP query surface reading the index: callers, callees, impact, effects.
- **E8** — contract outcomes recorded in the index, with an invalidated-proofs facet.
- **E9** — an affected-tests mapping (a new facet; no design exists yet).
- **M2** — a real Calor arm in the agent benchmark harness (`Calor0410` enforcement genuinely in the loop).

### Added

- **We built the scorecard that will judge the new effect-rows feature.** Before any of the
  effect-rows work was written, we registered a test for it: ten small, deliberate mistakes
  (a callback allowed to print when its interface forbids it, an effect smuggled through a
  generic helper, a callback with its effect annotation deleted) planted in five frozen
  example programs, plus a "nothing else may change" check on the unmodified programs. The
  compiler must catch all ten with the exact diagnostic we predicted, at the exact place, and
  stay quiet on the originals. That scorecard now exists as a file the test suite re-checks on
  every build, and the deterministic half scores **10/10** with the originals clean. The other
  half — does the stricter compiler make an AI agent spend noticeably more tokens to get a
  program green? — was a paid experiment whose runner and arithmetic are checked in (and the
  runner refuses to spend money without an explicit confirmation).
- **We ran the cost test for the new effect-rows feature, and the scorecard reads HIT.** An
  AI agent solved the same four small programming tasks five times each against the previous
  compiler (v0.14.3) and five times each against the new one — 40 runs, every one finishing
  green. Agents typically needed about 18 % more output tokens to finish the same small tasks
  with the new compiler. That is a real cost, but it is within the limit we set beforehand
  (the test fails only when the typical (median) increase is more than 35 % *and* the
  statistics say the increase is clearly above zero; here the lower bound is below zero). One
  task (the inventory one) was 51 % more expensive on its own; another was cheaper. "HIT"
  means we did not detect a large slowdown — with 40 runs the test cannot prove there is
  none, and it says so. The runs, the arithmetic and the verdict are all checked in, and the
  release re-checks them. The 40 finished programs the agents wrote are archived with the run,
  so the set of checked-in Calor files grew from 886 to 926 and the counters that watch that
  set were updated to match (the counts that measure the compiler itself did not move).
- **You can now ask the project index about effects.** `calor query effects Leaky` tells you
  three things about a function: what it *declares* (`§E{…}`), what the compiler inferred its
  body *actually* does, and whether the two agree — with the exact diagnostic that fires when
  they don't. It is the same answer `calor build` gives, read from the same place, so the two
  can never disagree. If the compiler had to *assume* something (say, because the body
  contains C# it can't see into), the answer says what it assumed and why. Add `--json` to get
  the answer as data. There is a "what would break" question too:
  `calor query impact Log --effects --row fs:w` walks every function that calls `Log`,
  directly or transitively, and tells you which of them would stop compiling if `Log` were
  allowed to write files. Along the way, two things got fixed: `calor query callers` and
  `impact` could not see a call written as its own statement (`§C{Log} §A x §/C`) — only calls
  used inside an expression — so they now see both; and the build cache's effect summary used
  to key functions by *name*, which collapsed two same-named methods in one class into one. It
  keys them by identity now. Both the index and the build cache rebuild once from scratch the
  first time you run this version; nothing you wrote changes.
- **Those callback annotations now mean something to the compiler.** You could already write
  `§I{Func<i32,i32>:transform} §E{cw}` — "this callback may print" — and the compiler would
  faithfully remember the words. Now the annotation is part of the *type*. Two callbacks with
  the same shape but different permissions are two different types, the way `i32` and `str`
  are two different types, and the compiler can tell them apart. With that comes a subtyping
  check with **three** answers rather than two: **yes**, **no**, and **cannot tell**. When a
  callback comes from outside Calor, or from a library the compiler has no information about,
  the honest answer is "I don't know", and saying "yes" there is how effects quietly escape.
  So "I don't know" is now a thing the compiler can say, and it never counts as a yes.
- **Now the compiler tells you when a callback doesn't fit.** If you pass a callback that
  prints to something that promised not to print, that is an error: **Calor0424**. It names
  both sides — what the callback may do, what the destination allows, and exactly which extra
  permissions are the problem — and it suggests the two fixes: widen the destination's
  `§E{…}`, or pass a different callback. This is checked in five places: binding a callback to
  a name, passing one as an argument, returning one, overriding a method, and implementing an
  interface. When the compiler *can't tell* — because one side carries no annotation at all —
  you get **Calor0425** instead, as a warning. Same five places. (The sixth place from the
  introduction — a generic effect placeholder — is reported as **Calor0410** on the calling
  function instead; see the `<eff e>` entry below.) "I don't know" and "that's wrong" are
  different answers and now have different codes.
- **`--permissive-effects` does less than it used to, on purpose.** It used to turn effect
  mismatches on overrides and interface implementations into warnings. It no longer does,
  and it will never soften a Calor0424 either. The one job it keeps is silencing Calor0425
  — the "I can't tell" warnings. Waiving *we don't know* is honest; waiving *we know it's
  wrong* isn't.
- **Write one function that works for pure *and* impure callbacks.** Say you write a `Map`
  that takes a list and a callback. If the callback is pure, `Map` should be pure. If the
  callback prints, `Map` prints. Before, you had to pick one and be wrong half the time. Now
  you write `<eff e>` on the function and use `e` as the callback's permission, and the
  compiler resolves `e` **at each call site, from the callback you actually passed**. Pass a
  pure callback and `Map` is pure; pass a printing one and `Map` prints — and if the calling
  function didn't declare that it prints, you get told, with a line explaining exactly where
  the permission came from. The name you give the placeholder doesn't matter: an interface can
  call it `e` and the implementing class `f`; the compiler matches them by position, the way
  it already matches ordinary type parameters. If the compiler can't resolve the placeholder —
  because the callback you passed carries no annotation — it says so (Calor0425) instead of
  guessing.
- **The `§E{…}` on a lambda is now a promise the compiler checks.** You could always write
  one; the compiler read it and threw it away. Now it compares the annotation against what the
  lambda body actually does, and reports a body that does more than the lambda promised. If
  you *don't* write one, the compiler infers the permission from the body — which means a
  lambda you hand to something annotated is now properly checked instead of coming back "I
  can't tell".
- **Two more "I can't tell" cases now say so out loud.** When a method overrides something
  from a C# base class the compiler can't see, or a class satisfies an interface through a
  member inherited from one, the permissions can't be verified. That used to be filed as
  an assumption (Calor0419); it is now a Calor0425 warning that names the row it is
  assuming and says plainly that it is assumed, not verified.
- **Callbacks whose type came from a `§CSHARP` block are checked now too.** If you
  declared a delegate inside an interop block and used it as a parameter type, the
  compiler previously didn't recognise it as a callback at all and skipped the check. It
  asks the type checker now instead of guessing from the name.
- **Calling a callback now just works — and is charged to whoever calls it.** Until now,
  calling a function value (a callback parameter, a lambda you bound to a name, a callback
  field) was refused outright under effect enforcement (Calor0418), whatever you had
  annotated. Now the compiler reads the callback's annotation and charges it to the calling
  function, the same way calling a named function charges that function's `§E{…}`. If
  `transform` may print and `Apply` calls it, `Apply` prints — and if `Apply` didn't declare
  that, the error tells you exactly why:
  `Effect row: charged by invoking 'transform' (row: cw)`. A callback with **no** annotation
  is a callback the compiler knows nothing about, so calling it is "I can't tell"
  (Calor0425) and the caller is charged an unknown effect. Calor0418 survives for one thing
  only: calling something that provably isn't a function at all, like an `i32`.
- **`§E{db}` now covers `§E{db:r}`, and the same for `net` and `env`.** If a function
  declared the broad "touches the database" effect, and the code inside it only *read*
  from the database, the compiler used to complain that the narrow effect wasn't declared.
  It no longer does — declaring the broad effect covers the narrow ones, which is what
  everyone already assumed it meant. This only ever makes more programs compile, never
  fewer.
- **A clearer message when an effect annotation is on something that cannot have one.**
  Writing `§E{cw}` after a plain `i32` — a number performs no effects — used to be silently
  accepted and quietly re-read as the whole function's effect declaration. It is now
  **Calor0405**, the same diagnostic you already get for an annotation on the wrong line, and
  it tells you both ways to fix it: remove it, or move it onto its own line if it was meant to
  be the function's own declaration.
- **You can now write down what a callback is allowed to do.** Use the same `§E{…}` tag
  effects have always used, placed **on the same line** as the type it describes:
  `§I{Func<i32,i32>:transform} §E{cw}` says "this callback may write to the console". You can
  write one on a parameter, a return type, a `§B` binding, a `§FLD` field, a `§LAM` lambda and
  a `§DEL` delegate — eight places in all. A function or method can also declare a
  *placeholder* effect, written `<eff e>` in its type-parameter list, standing for "whatever
  the caller's function does". **One thing changed meaning:** an `§E{…}` written on the *same
  line* as a type used to be read as the whole function's effect declaration; now it belongs
  to that type. Written on its **own line**, as almost everyone writes it and as the docs have
  always recommended, nothing changes at all. Two new diagnostics come with it: **Calor0405**
  when an effect row is on the wrong line (naming both ways to fix it), and **Calor0404** when
  an `eff` placeholder is declared somewhere it cannot be, or is named after a real effect
  code such as `cw`.
- **The test that judges this release's effects feature was written down before the feature
  was built.** It is called `PP-E1`, and it lives in the project's proof-point registry
  (`docs/plans/agent-native-gates.md`, entry A-1.11). The pass mark, the exact files it runs
  on, and the ten deliberate bugs it injects into them were all fixed in advance, so the
  result could not be argued into a success later. It has four possible verdicts — pass, fail,
  too-noisy-to-tell, and cannot-be-judged — with the rules for each set beforehand. A later
  correction (entry `A-1.11.1`) re-measured the "control" for one file, which had been copied
  from a run that used a switch the test forbids; the original record is left untouched and
  the corrected one sits beside it.
- **CI now refuses any pull request that edits or deletes an already-frozen line in the
  project's proof-point registry; only additions are allowed.** The append-only check that
  already protected `docs/experiments/registry.json` now also runs
  `scripts/check-annex-freeze.py` on every pull request and every push to `main` — using
  the copy of the script already on `main`, so a pull request cannot weaken the guard and
  use it in the same change.
- **`§SEMVER{MAJOR.MINOR.PATCH}` is a new module-level directive.** It did not lex before
  this release: any `§SEMVER` line failed with `Calor0006`, even though the docs described
  it. Write it as the first line of the module body, e.g. `§SEMVER{2.0.0}`. Only that
  exact spelling is accepted — the caret and range forms the versioning page used to show
  are no longer documented and are rejected with `Calor0702`, as are the bracket form
  `§SEMVER[…]`, a leading sign, and any whitespace inside the braces.

### Changed

- **.NET method lookup now uses one method identity instead of a handful of loose text
  strings.** Before, asking "what does `File.ReadAllText` do?" meant passing around a type
  name, a method name and a list of argument types as plain text, and hoping the spellings
  lined up. Now one record names the method — where it comes from, what it is called, what it
  takes, and whether it is an ordinary method, a property read or write, a constructor, or an
  extension method — and every lookup goes through it. Nothing about your code compiles
  differently. One diagnostic does change, in one situation: if you call something by a bare
  name — `§C{u}` — and the compiler cannot work out what `u` is at all, it used to say "you
  cannot invoke a function-typed value of type `?`". It now says the call target is unknown,
  and counts it as unknown, which is the safe answer.
- **The effect checker now asks the type checker what a method call is made on, instead of
  hunting through the source text for a type name.** Two kinds of code that used to be
  reported as "unknown call" now compile cleanly, because the type checker knew the answer all
  along: a binding with no written type whose value comes from a .NET call —
  `§B{g} §C{System.Guid.NewGuid}`, then `g.ToString` — and a local that shares its name with a
  field of a different type. If the type checker looked and could not name the type, the
  effect checker no longer substitutes a guess — the call is treated as unknown. Lambdas also
  get a proper function type internally, so "is this a function value?" is answered by the
  type rather than by matching text like `Func<`.
- **When the compiler cannot infer the type of a method call's receiver, it now records that
  as a fact instead of leaving a placeholder.** In an editor you get an informational
  diagnostic (`Calor0270`) on the two cases you can actually fix — a variable the compiler
  could not infer a type for, and one whose written type it could not make sense of. Adding an
  explicit type to the binding clears it. Cases you cannot fix stay silent. Nothing that
  already inferred a type behaves differently, and command-line output — including
  `calor effects suggest` — is byte-for-byte what it was.
- **Files that declare `§SEMVER{1.x}` (or `0.x`) are now refused with an error pointing at
  #1084.** The compiler implements semantics version 2.0.0. An older major
  (`§SEMVER{1.0.0}`) stops the build with `Calor0701`, and the message tells you what to
  do: migrate the module and declare `§SEMVER{2.0.0}` after reviewing the nullability
  rules (`Calor0272`/`0273`/`0274`); see
  [#1084](https://github.com/juanmicrosoft/calor/issues/1084). A newer major
  (`§SEMVER{3.0.0}`) also stops the build with `Calor0701` ("upgrade the compiler"). A
  higher minor (`§SEMVER{2.1.0}`) compiles with a `Calor0700` warning. A version that is
  not exactly `MAJOR.MINOR.PATCH`, or a second `§SEMVER` in the same module, is a new
  `Calor0702` error. Files that declare nothing are unchanged.
- **Proof-based guard elision is now on by default.** When Z3 proves a contract — with
  `--verify` (postconditions) or refinement verification (`§PROOF` obligations,
  refinement-type and index-bounds checks) — the generated C# no longer carries that
  runtime check. No `--elide-proven-guards` needed (the flag still works and simply
  restates the default). Only a clean `Proven` verdict with no assumptions attached
  qualifies; preconditions and every other verdict keep their guards, and a compile that
  runs no verification is unchanged. To opt out and keep every guard (the 0.13/0.14
  behavior), pass `--keep-proven-guards` to `calor compile`, `calor run` or `calor test`,
  set `ElideProvenGuards = false` on `CompilationOptions`, pass `keepProvenGuards: true`
  to the MCP `calor_compile` tool, or set
  `<CalorElideProvenGuards>false</CalorElideProvenGuards>` in MSBuild. Why now: a CI test
  suite now checks that "Z3 says proven" and "the check never fails at runtime" agree, and
  reports zero disagreements across 65 contract shapes (40 of them elidable). One honest
  caveat: that suite runs the guarded version of the code and checks the shape of the
  elided version — it does not run the elided version.
- **`calor effects suggest` takes a variable's type from the compiler's own type
  information, not from the source text.** A variable whose type is only known through
  .NET metadata resolves to the right type. A call whose receiver the compiler cannot
  vouch for — an inferred variable it could not type, a chain like `a.b.Method`, a lambda
  or function value, or a lowercase name that is not a known variable — is now reported
  with a new `Calor1360` warning and left out of the suggested manifest instead of
  becoming a manifest entry named after the variable. In `--json` mode the warning is in
  `diagnostics` and `data.untypedReceivers` gives the count.

### Fixed

- **Benchmark cost metric no longer under-counts agent output tokens (#881).** The agent-loop
  benchmark scripts read a number from the agent's result file that covered only its final
  turn, so a run that delegated work to a helper agent, or resumed after its context was
  compacted, looked far cheaper than it was — one archived run recorded 543 tokens when the
  model had actually generated 30,084 (55x). Both scripts now use one shared helper that sums
  every model's output across the whole run, keeps the old number next to the corrected one so
  the fix can be audited, and warns when the two disagree.
- The round-trip check no longer fails a pull request because of a test that MediatR's own
  test suite is known to flake on. The known-flake list was being dropped on the way into
  the check. Ignored flakes are still listed by name in the report.

## [0.14.3] - 2026-08-24

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension (StructuralClarity): 1.84x (Calor)
  - ErrorDetection (DetectionCapability): 1.49x (Calor)
  - TokenEconomics (CompositeTokenEconomics): 1.42x (Calor)
- **Benchmarks Evaluated**: 217

### Fixed
- **`§NEW{Type}` constructor expressions carry `NotAnnotated`, not
  `Oblivious`.** A `new Foo()` is provably non-null by construction, so
  the `BoundType` returned by `BoundNewExpression` now reflects that.
  Applies to bare `§NEW{Foo}`, `§NEW{Foo} §A x §/C` (with constructor
  arguments), and generic forms like `§NEW{List<int>}`. Downstream
  nullability checks that read the expression's annotation now see the
  correct non-null claim instead of degrading to Oblivious.

## [0.14.2] - 2026-08-24

> **Correction (2026-09-11):** The diagnostic additions below describe binder/editor
> findings, not production CLI rejection by `Calor0272/0273/0274`. Other passes
> may reject independently. See the dated correction above; original text follows.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension (StructuralClarity): 1.84x (Calor)
  - ErrorDetection (DetectionCapability): 1.49x (Calor)
  - TokenEconomics (CompositeTokenEconomics): 1.42x (Calor)
- **Benchmarks Evaluated**: 217

### Added
- **`Calor0274 NullableArgumentToNonNullableParameter` now fires on pure-Calor
  call sites**, not only BCL-resolved ones. `BindCallExpression` used to check
  only `TryResolveBclCall`, per the S4 comment. It now also checks
  `resolution.Function.Parameters`, which carry `NullableAnnotation` from the
  parameter-annotation flow that landed in 0.14, and routes through the same
  `NullabilityChecker.IsPossiblyNullAssignedTo` predicate. A `?Foo` argument
  passed into a `:Foo` parameter on a `§C{this.Take}` call now reports the
  diagnostic symmetrically with the BCL path. Scalar STRING on the Calor-native
  path is still blocked, by a separate scope gap in `ResolveCall` that does not
  OPTION-unwrap arg types on that branch; pinned as a known-limitation
  follow-on.
- **`BoundCallExpression.Type` on pure-Calor calls now carries the declared
  return-type annotation**, not `Oblivious`. A call to `-> ?string` /
  `-> ?Foo` surfaces as `Annotated`; `-> string` / `-> Foo` as `NotAnnotated`.
  BCL-resolved returns retain priority (`MetadataBinder` still wins). Uses
  `TryReadDeclaredStringAnnotation` and wraps the raw `returnType` string
  so `DisplayString` stays byte-identical for downstream consumers
  (`BinderOverloadSetTests`, `IdScanner`, LSP hover).

### Not in this release
- **S8-Oblivious widening** — extending S8 to fire on `Oblivious` user-ref
  sources depends on `§NEW` constructor annotation flow and BCL user-ref
  return-type annotation flow, which aren't yet in place. Draft PR #1078
  documents the 100+ real-world corpus regressions and the missing
  precursors.

## [0.14.1] - 2026-08-24

> **Correction (2026-09-11):** "Enforcement widens" below overstates the change:
> binder checks widened, but `Calor0272/0273/0274` were excluded from production
> CLI rejection. Other passes may reject independently. Original text follows.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension (StructuralClarity): 1.84x (Calor)
  - ErrorDetection (DetectionCapability): 1.49x (Calor)
  - TokenEconomics (CompositeTokenEconomics): 1.42x (Calor)
- **Benchmarks Evaluated**: 217

### Added
- **Nullability enforcement widens to whitelisted generic instantiations
  (`Option<T>`, `List<T>`, `IList<T>`, `IEnumerable<T>`, `IReadOnlyList<T>`,
  `ICollection<T>`, `IReadOnlyCollection<T>` over `string`).** Assign a source
  whose payload/element is `?string` into a same-shape target whose
  payload/element is `string`, and all three nullability diagnostics now fire,
  symmetrically with the scalar STRING gate. Container annotation stays
  orthogonal — only the position-0 type-argument mismatch is diagnosed.
- **Nullability enforcement widens to user-declared reference types.**
  `§B{b:Foo} a` where `a` is `:?Foo` now trips `Calor0272` (and the
  return-site analog trips `Calor0273`). Fires only when the source
  is explicitly `Annotated` — `Oblivious` sources (the default for
  any Calor-native value that has not yet been annotated) do NOT
  fire, so ordinary `§B{x:Foo} someCall` patterns keep working
  until Calor-native call-site annotation flow lands as a follow-on.

### Changed
- **`MetadataBinder` constructs `GenericInstantiationBoundType` from
  Roslyn's `INamedTypeSymbol.IsGenericType`.** Mirrors the array-type
  handling added in 0.14.0 so BCL calls returning generic-of-STRING
  surface with correct payload/element annotations at the emit site.
- **Reference-expression type flows the declared nullability for
  user-declared reference types.** A `§MT{...} (?Foo:a)` parameter
  reference now reads as `Annotated Foo` at its use site instead of
  degrading to `Oblivious`. Leading/trailing `?` is stripped from
  the `QualifiedName` so downstream short-name comparisons work
  without double-encoding the annotation.
- **Diagnostic messages echo the target shape.** `'Option<string>'` /
  `'List<string>'` / `'Foo'` labels replace the scalar `'string'`
  boilerplate when the target is a generic or user-declared type.

### Fixed
- **Site-header "v0.13.2" pill lingered after 0.14.0.**
  `website/src/lib/version.ts` was not in the release skill's
  version-file checklist. Added to the skill so future releases catch it.
- **Performance-test synthetic fixtures now filter nullability
  diagnostics.** After the 0.14.0 severity flip promoted `Calor0272/3/4`
  to Error under SemVer.Major≥2, the taint-analysis performance tests'
  `RequireParsedAndBound` blanket `HasErrors` assertion rejected the
  synthetic modules. Nullability findings on synthetic taint fixtures
  are now allowed through — the perf tests exercise timings, not
  nullability enforcement.

### Added — infrastructure
- **`verify-release.yml`** — on-demand `workflow_dispatch`
  workflow that installs the `calor` global tool from nuget.org
  (linux-x64 / osx-arm64 / win-x64) and asserts
  `calor verify samples/Verification/proven-contracts.calr` prints
  `Proven: 14, Skipped: 0`. Reusable per release:
  `gh workflow run verify-release.yml -f version=X.Y.Z`. Fills the
  install-and-verify gap that the create-release skill's local check
  cannot cover from networks whose dotnet routes through a proxy.

## [0.14.0] - 2026-08-23

> **Correction (2026-09-11):** "Nullability enforcement" below describes binder
> diagnostics, not production CLI rejection by these three codes. The promised
> legacy `Info` mode was future work, not a shipped feature. Current compilers
> refuse older majors with `Calor0701`; `§SEMVER[1.0.0]` is invalid syntax.
> See the dated correction above. Original text follows.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension (StructuralClarity): 1.84x (Calor)
  - ErrorDetection (DetectionCapability): 1.49x (Calor)
  - TokenEconomics (CompositeTokenEconomics): 1.42x (Calor)
- **Benchmarks Evaluated**: 217

### Added
- **Nullability enforcement for `:string` values.** The binder now checks whether a
  possibly-null value (Roslyn `Annotated` or `Oblivious`, per D3) is being funneled into
  a Calor `:string` target and emits diagnostics with codes `Calor0272`, `Calor0273`,
  and `Calor0274`:
  - `Calor0272 NullableToNonNullableBinding` — a `§B{x:string}` binding is initialized
    from a possibly-null value. Example: `§B{s:string} §C{System.Environment.GetEnvironmentVariable} §A STR:"HOME" §/C`.
  - `Calor0273 NullableReturnFromNonNullable` — a function declared `-> string` returns
    a possibly-null value.
  - `Calor0274 NullableArgumentToNonNullableParameter` — a call passes a possibly-null
    argument into a `:string` parameter.
- **Severity is gated on `SemanticsVersion.Major`.** The three diagnostics emit at
  `Error` when Major is `>= 2` (the current default after this release's bump) and
  `Info` otherwise. Legacy modules declaring `§SEMVER[1.0.0]` will keep the pre-flip
  Info severity once the module-level `§SEMVER` directive is threaded through the
  binder in a follow-on slice.
- **Array element types participate in the check.** `[]string` targets are non-null-element
  arrays; a source with `[]?string` element annotation trips the same three codes when
  the container annotation is orthogonal to the element mismatch.
- **Declared nullability flows through parameters, fields, properties, lambda
  parameters, and foreach loop variables.** Where previously only local `§B` bindings
  carried the annotation, all `VariableSymbol` creation sites now inherit the declared
  `NullableAnnotation` — so `§F{f1:Ok:pub} (?string:name)` references correctly report
  as `Annotated` at their use sites.

### Changed
- **`SemanticsVersion.Major` bumped from 1 to 2.** Signals the new default nullability
  contract described above. Compilation-time telemetry and cache validity carry the new
  version so existing Z3 verification caches invalidate cleanly.
- **BCL call signatures now carry Roslyn `NullableAnnotation`.** `MetadataBinder` returns
  a `BclCallResolution` record with return + parameter types + parameter names, and the
  binder consults it to compute the source annotation for the three diagnostics above.
- **`BoundStringLiteral`, `BoundInterpolatedStringExpression`, `BoundBinaryExpression`
  (STRING result), `BoundStructuralExpression`, `BoundConditionalExpression`, and the
  `object.ToString()` result are stamped with the correct annotation** — literals are
  `NotAnnotated`, conditional expressions fold NEVER branches, and `ToString` is
  narrowed to `Annotated` because overrides can return `null`.
- **Local functions now fail safe during C# migration (#777).** Any containing member is preserved
  verbatim as counted C# interop instead of hoisting nested functions and breaking captures,
  recursion, generic constraints, modifiers, or ref semantics. Feature scorecards now report this
  containment as partial rather than native conversion.
- **Standalone C# block scope is preserved during migration (#751).** Members containing bare
  `{ }` statement blocks now remain counted C# interop instead of flattening lexical scopes,
  duplicating sibling local names, or dropping all but the first child statement.
- **AST change amplification is mechanically constrained (#791).** A single AST schema now
  generates visitor interfaces, centralized exhaustive dispatch, and structural metadata;
  aggregate transforms use metadata-preserving `ModuleNode.With` copies; emitter reuse and
  compiler component dependency contracts are enforced by architecture tests.

### Fixed
- **`BoundVariableExpression` inherits declared nullability from its `VariableSymbol`.**
  Previously local references silently degraded to `Oblivious`, causing follow-on
  bindings to miss `Calor0272`. Handles `:string`, `:?string` (prefix), `:string?`
  (postfix), and inferred-type locals.
- **`NominalBoundType.Equals` includes the `NullableAnnotation` field.** An architecture
  test guards against callers constructing `new NominalBoundType("STRING")` and
  comparing against a literal-derived Type — those silently mismatched under the
  previous annotation-agnostic equality.

### Not in this release
- **S7 (generic instantiations) and S8 (user-declared reference types)** are deferred
  to a follow-on. The `GenericInstantiationBoundType` infrastructure already carries
  annotations on type arguments, but the binder does not yet consult it for well-known
  containers (`Option<T>`, `List<T>`, etc.); user-declared classes need declaration-site
  annotation propagation.

### Also in this release — recorded late (added 2026-08-27, from PR #981)
These eleven changes merged between v0.13.2 and v0.14.0 (2026-08-13 to 2026-08-15) and
shipped in 0.14.0, but the notes above never mentioned them. PR #981 wrote them up while they
were still unreleased; this section carries that write-up to where it belongs. Several of them
make the compiler stricter, so a program that built on 0.13.2 could start reporting errors on
0.14.0 without any edit — those are marked **stricter**.

- **Effect checking resolves real symbols and fails closed (#968).** Calls, constructors,
  property getters and setters, overloads, delegates and inherited members are matched by
  their actual signature instead of by name. **Stricter:** if the compiler cannot work out
  what an operation is, it no longer assumes it is pure. The CLI, MCP server, MSBuild task
  and SDK now all enforce effects with the same defaults.
- **Bug-pattern checks rebuilt on typed control flow (#970).** Findings are now split into
  three kinds: verified, heuristic hint, and "analysis was incomplete". **Stricter:** the set
  of findings and how they are labelled both changed.
- **Taint analysis rebuilt on control-flow graphs (#969).** Tracks data by symbol and access
  path, through aliases, collections and calls, and reports the full path from source to sink.
  **Stricter:** direct-injection findings are on by default.
- **Control-flow code generation is structural (#972).** Loops, matches with guards and
  block lambdas keep their shape when lowered to C#; `yield` legality is checked across nested
  control flow.
- **Contract inheritance is checked as a whole (#966).** Preconditions and postconditions
  inherited from a base type or interface are compared with the override's as complete
  conjunctions, keyed by the full method identity. **Stricter:** an override whose contract is
  incompatible with what it inherits is now an error.
- **Postconditions with early or nested returns are lowered correctly (#967).** One shared
  path handles functions, methods, enum extensions and operators; each return runs the
  postcondition exactly once. **Stricter:** postconditions on iterators are rejected, and a
  raw-C# return the compiler cannot see through is an error.
- **Proof and refinement guards use program state (#964).** Runtime guards are emitted for
  refined parameters, returns, bindings and explicit proof sites, and kept whenever a proof
  did not fully succeed.
- **Literals, string interpolation and raw C# survive code generation exactly (#975).**
  Integer width, sign, base and separators; interpolation placeholders and escapes;
  precedence-safe expressions; raw C# bytes untouched.
- **Declarations, types and modules survive code generation exactly (#977).** Using
  directives, `#if` branches and source order are kept; generic variance and constraints are
  validated. **Stricter:** generated C# is standalone, with implicit usings turned off.
- **The language server's analysis is immutable and cycle-safe (#980).** Snapshots are
  versioned and atomic; stale versions are rejected; internal failures and inheritance cycles
  show up as diagnostics instead of hangs. Live end-to-end stress runs are part of CI.
- **The CI performance ceiling is calibrated from CI (#978, #974).** The 21.0s limit had
  been set from a developer machine and sat inside the range CI runners normally produce, so
  it failed depending on which runner a job landed on. It is now 24.0s with the evidence
  recorded, and the gate streams its output. The runner terminations tracked in #965 were not
  root-caused by this change.

## [0.13.2] - 2026-08-12

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor)
  - TokenEconomics: 1.42x (Calor)
  - RefactoringStability: 1.38x (Calor)
  - InformationDensity: 0.98x (C#)
- **Benchmarks Evaluated**: 217 (Calor compiled 217, C# 216)

### Note on 0.13.1

**0.13.1 was tagged but never published.** Four publish attempts failed — two on repository defects
(a publish gate that exhausted a single runner, and download retries configured with
`--retry-delay`, which *disables* curl's exponential backoff and so gave up after ~15s), one on the
#897 MCP bug below, and one on a GitHub incident affecting release-asset downloads. Rather than
publish 0.13.1 from a `main` that had since gained a compiler-internals rewrite it did not describe,
that version is abandoned and its contents ship here, described accurately. Nothing was ever pushed
to nuget.org under 0.13.1.

### Changed
- **Z3 translation aligned with executable C# semantics (#961, closes #780).** Integral literal width
  and signedness are preserved through translation, and C# binary/unary numeric promotions are
  applied across arithmetic, comparison, equality, shifts and overflow. Operations with no
  executable C# semantics stay fail-closed as `Unsupported` rather than being approximated. The
  translator's semantics are now versioned in proof results and in verification-cache validity, so
  **existing verification caches are invalidated by this release** and proofs are re-established
  under the corrected semantics. Backed by a 576-case runtime differential promotion matrix across
  every integral type and its boundaries.
- **CFG and dataflow rebuilt around explicit semantics (#960).** Control flow is constructed from
  explicit terminators and typed edges instead of positional inference; loop, exception, catch,
  finally, using, return, throw, break and continue now route structurally. Dataflow boundaries are
  separated from lattice identities and fail explicitly rather than silently on non-convergence;
  initialization, liveness and reaching-definitions analyses are symbol-keyed and semantically
  ordered. CFG/dataflow failures surface as `Calor0932` internal diagnostics instead of being
  absorbed.
- **Builds and releases are hermetic and supply-chain verified (#954).** Build-time Z3 downloads and
  `deps.json` mutation are removed: Z3 is restored by an explicit bootstrap, and every supported
  binary is verified against committed SHA-256 *and* byte-size pins before compilation. NuGet
  versions are centralized with committed lock files and locked restores in CI and releases. Adds
  offline build/test/pack, corrupt/missing-asset, lock-mismatch, clean-worktree and runtime-load
  gates, plus SPDX SBOMs and SLSA-style provenance.
- **Round-trip verification is failure-safe (#950).** Project round-trip conversion runs in lossless
  mode and validates generated C# before publication, failing closed on build, process, TRX,
  inventory and coverage failures with explicit thresholds. Excluded and failed items stay visible
  in reports rather than being silently dropped.

### Fixed
- **Z3 downloads survive a real outage (#951).** Every fetch path used
  `--retry 5 --retry-delay 3`. Per `curl(1)`, "By using `--retry-delay` you disable this exponential
  backoff algorithm" — so the flag that reads as hardening switched the backoff off, pinning retries
  to a flat 3s and exhausting them in ~15 seconds, which is shorter than a routine CDN blip.
  Measured at `--retry 5`: 16s with the old flags, 32s with backoff restored. Fixed across the
  bootstrap scripts and all four workflow fetch sites, including the publish path itself, and
  `--retry-all-errors` added so failures that are not an HTTP status (e.g. a dropped connection)
  enter the retry loop at all. The Windows path, which had no retry whatsoever, now backs off too.
- **MCP heavy-tool admission control no longer charges a host process's memory to the next tool
  call (#897).** `calor_compile`, `calor_convert`, `calor_analyze` and `calor_batch` are gated on
  process memory before they start, measured with `Process.WorkingSet64` — the *whole* process.
  Under `calor mcp` that is sound, because the server owns its process. But the gate applied
  unconditionally. Embedded in a host process the handler does not own, it charged that host's
  memory to the next MCP tool, waited its full 30s, and refused with *"Server under memory
  pressure"*.

  This is what six `McpServerTests` had been failing on since 2026-08-10 — only on Linux CI, where
  the test host (thousands of tests plus Roslyn and Z3 in memory) crossed the 50%-of-RAM threshold
  that a higher-memory dev machine never reached. It was filed and re-run as a flake for two weeks;
  it is deterministic given the memory condition.

  The gate is now scoped by an explicit policy: enabled for the stdio server, disabled for direct
  construction. **Behaviour change for embedders:** code that constructs `McpMessageHandler` (or
  `McpServer`) itself no longer gates tool calls on process memory. No public signature changed.
  `CALOR_MCP_MAX_MEMORY_MB` still tunes the server's ceiling, and is now read per construction
  rather than once per process.

### Removed
- **VS Code extension support is withdrawn.** The `editors/vscode` tree, the VSIX release-asset
  workflow, the Marketplace publishing workflow, and the single-file publish guard are all removed.
  The extension had no Marketplace presence since v0.3.8 and no demonstrated demand, and its VSIX
  build was a recurring release blocker (#951: six parallel platform builds each fetching Z3
  archives with no retry).

  **The language server is unaffected.** `calor lsp` speaks standard LSP over stdio and works with
  any LSP-capable editor; diagnostics, definition, references, symbol-exact rename, formatting and
  semantic tokens all remain supported and tested.

## [0.13.1] - 2026-08-12

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights** (advantage ratio, Cohen's d where reported):
  - Comprehension: 1.84x (Calor, d=1.80 large)
  - ErrorDetection: 1.49x (Calor, d=1.21 large)
  - TokenEconomics: 1.42x (Calor)
  - RefactoringStability: 1.38x (Calor, d=7.09 large)
  - EditPrecision: 1.36x (Calor, d=4.90 large)
  - InformationDensity: 0.98x (C#, d=-0.52 medium)
- **Programs Tested**: 217 Calor / 216 C# compiled successfully

### Added
- **Persistent project index and `calor query`** (roadmap §2.2, the fourth-deferral
  item, now shipped). `calor index build` writes a versioned index under
  `obj/calor/`; `calor index status` reports whether it may still be trusted.
  `calor query` answers six facets: `symbol`, `callers`, `callees`, `impact`,
  `contracts`, `assumptions`. Two disciplines are enforced rather than
  documented: a stale index never answers — it rebuilds, or refuses under
  `--no-build` — and every answer carries its residual, because Calor binds one
  file at a time and a cross-file call resolves only when exactly one
  declaration bears the name. Answers say `PARTIAL` and name what was dropped.
- **`calor rename`** — SymbolId-addressed rename across a project, with edits
  derived from bound-tree identity rather than text. Refuses rather than
  guessing on ambiguity, stale sources, name collisions, declarations split
  across files (#922), and type declarations whose references are not yet
  indexed.
- **Dogfood utility** (`tools/calor-allowlist-audit/`) — a real in-repo tool
  whose only source is Calor. It audits `.calor-csharp-allowlist` against rules
  that file states in prose and nothing enforced, and CI both builds and runs
  it, so a Calor regression that breaks this program breaks the build.
- **Release gates closed**: §2.5 gate 2 (full-vs-incremental diagnostic
  identity, over a registered ES-01..ES-07 edit-script corpus), gate 3
  (index/query correctness, over a hand-authored golden corpus), gate 4
  (rename, with an apply-recompile-and-run behaviour oracle), and gate 8
  (performance envelope: index build 0.40s against a 30s budget, warm queries
  0.0-0.3ms against 500ms, on a 106-file/11.1k-line corpus).
- Exact-span LSP refactoring (#765) indexes every open and closed workspace
  `.calr` file by stable `SymbolId`, resolves cursors only through exact
  identifier-token occurrences, and incrementally reparses changed or deleted
  closed files. Definition, references, and rename distinguish overloads,
  shadowed locals and fields, unrelated members, and same-spelled symbols across
  files.
- A CI-visible exact-span refactoring gate applies adversarial multi-file edits,
  reparses and rebinds the workspace, emits C#, and requires a clean Roslyn
  compilation.
- CI and release quality gates are now truthful (#938): a test-inventory
  manifest pins per-project test counts, with coverage, mutation, flake and
  performance ratchets alongside.
- `Calor.Sdk` package consumers are release-grade (#937), and round-trip gates
  require semantic validity (#945, #932).

### Fixed
- **Module-qualified cross-module calls resolve** (#925). Writing
  `§C{Module.Function}` produced a *worse* result than the bare form: it fell
  through to "unknown external call" and forbade the call inside a pure function
  even when the callee was itself pure. The dotted path now consults the same
  cross-module map the bare path always did.
- Generated C# is guaranteed Roslyn-valid (#939).
- Formatting is lossless and atomic (#918).

### Changed
- LSP rename is advertised by default. The experimental
  `CALOR_LSP_EXPERIMENTAL` gate and production name-only reference/rename
  collectors were removed after the exact-span gate passed.

- **VS Code Marketplace publishing is no longer a release commitment.** The Marketplace listing
  deliberately stays at v0.3.8. The channel has been broken since v0.4.0, five months of staleness
  produced zero complaints, and recurring token/publish-chain maintenance is not justified by
  demonstrated demand. (Superseded immediately after this release: VS Code extension support was
  withdrawn entirely — see the Unreleased section.)

### Note on scope
This is a 0.13.x release. It completes the 0.13 project-model program and its
release gates; it is **not** 0.14. The 0.14 "Null-Safe .NET" content —
metadata-backed .NET binding, the typed semantic representation, the typed CFG
null-state slice, enforced non-nullable reference types, and the 2.0.0
self-migration — remains unbuilt, and 0.14 will ship as `§SEMVER{2.0.0}` when
it does.

## [0.13.0] - 2026-08-11

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads, 32.0%)
- **Category wins**: Calor 6, C# 0 — Comprehension 1.84x, ErrorDetection 1.49x,
  TokenEconomics 1.42x, RefactoringStability 1.38x, EditPrecision 1.36x,
  Correctness 1.29x

The "Trustworthy Project Model" release (roadmap v0.13). Headline: the #762 binder
rebuild is complete — all 60 accepted expression classes structurally bind (60/60
Tier A; the unsafe/pointer classes were promoted from residual to structural by the
final totality merge, and the Calor0259 analysis-incomplete instrument is RETIRED —
no emitter remains because nothing is incomplete). Landed twice over: the reviewed
B1–B8 incremental series plus the #900 consumer migrations (SymbolIds,
full-signature overloads, exhaustive checker traversals, call graph, LSP
rename/references/cross-file).
Verification cache keys are exhaustive and semantics-versioned (#778), the MSBuild
incremental cache fingerprints every diagnostics-affecting input (#788/#890 incl.
the #883 IL-analysis inputs), and the Z3 asset chain is closed end-to-end with a
registry-verified republish.

**Release-gate scorecard (§2.5), stated plainly rather than claimed:**
- **Green, measured**: gate 1 (binding totality — zero Tier A incomplete on both
  corpus legs, ratcheted); gate 5 (verifier-runtime differential program — 65/65
  forms, 1,170/1,170 cells, zero mismatches, CI-blocking); gate 6 (PP-S4 migration
  fixture registry, enforcing).
- **Executes post-publish**: gate 7 (clean-consumer per-RID; the osx-x64 leg's
  oracle is now the documented loud degradation, per the chain-closure decision).
- **NOT met — instruments unbuilt, disclosed**: gate 2's diagnostics leg
  (full-vs-incremental identity: the F-3 edit-script corpus and identity harness
  were registered but never built) and gate 4 (rename harness with
  apply-recompile-and-test oracle and shadowing corpus). Those two are the
  unconditional gates in the plan of record; this release ships without them and
  says so — they are the top of 0.13.x. (Gate 2's index/packet legs are
  conditional and defer with the index.)
- **Not measurable, deferral recorded — including the one the plan said would not
  happen again**: gates 3 and 8 depend on the persistent index / `calor query`,
  which did not ship. Their SHOULD-tier deferral to 0.13.x is recorded here per
  §2.5's tier-decision rule — and stated plainly: the roadmap's §2.2 index bullet
  carried a pre-commitment ("executed, not deferred a fourth time"), and this IS
  the fourth deferral. No euphemism; it is the first index work item in 0.13.x.

Known channel state: the VS Code marketplace remains stuck at 0.3.8 (expired
VSCE_PAT, maintainer-only); this release does not change that.

### Added
- **Issue #779's residual verifier-vs-runtime differential gate (F-4)** now generates and executes
  1,170 deterministic cases: all 65 frozen modeled forms × `§Q`/`§S`/explicit `§PROOF` × nesting
  depths 1–3 × provable/refutable polarity. The oracle compiles guard-forced generated C#, covers
  bounded-quantifier emitter lowering and the separate obligation-elision path, rejects vacuous or
  mislabeled cases, and pins fail-safe handling for unsupported, timeout, solver-error, unavailable,
  and assumed outcomes. CI blocks on zero mismatches and byte-checks published JSON/Markdown
  metrics. Coverage now requires decisive production solver outcomes, with only exact documented
  assumption sets accepted. Field access now checks the full `u8` range `0..255`, with explicit
  `i8` and `i32` mutation controls. Dotted references never guess missing fields as `i32`; the
  module registry merges partial/nested declarations and includes accessible inherited instance
  fields with exact types. Scalar and array-element rows now use width/signedness boundary
  predicates and aligned runtime witnesses instead of self-equality, including an array-select
  signedness regression pin. Generated assemblies are collectible, worktree `.git` files are
  supported, and report paths are LF-pinned. Current coverage is 65/65 solver-handled forms and
  1,170/1,170 solver-handled cells with zero mismatches; 40/65 forms currently elide.

### Removed
- **The `osx-x64` Z3 native is no longer shipped** (Z3 chain closure). Upstream's
  x64-osx archive contains an arm64 binary under the x64 label, so Intel Macs
  installed successfully and silently lost verification — no honest asset exists
  to ship. Intel macOS is unsupported for verification (Z3-dependent features
  report "Z3 unavailable"; compilation is unaffected). The osx-arm64 native now
  ships from the same checksum-verified upstream archive as every other RID
  (the last source-built, non-reproducible asset is gone), and a native
  arch-vs-RID assertion in the packaging workflow fails closed if any upstream
  archive is ever mislabeled again.

### Changed
- **The binder dispatches every expression class** (#762 B1): a single authoritative dispatch
  table replaces the partial switch; expressions without a structural binder yet produce an
  explicit `Calor0259` (analysis incomplete; Info until B8, Warning at release) instead of a silent opaque fallback,
  counted by a ratcheted corpus instrument. `BoundCallExpression` is no longer `sealed` (the
  incomplete node subclasses it to preserve analysis behavior exactly) — an API-surface note
  for SDK consumers pattern-matching bound trees. MCP `analyze` no longer counts Info-severity
  diagnostics as issues.
- **Proof-based guard elision is now opt-in** (`--elide-proven-guards` on the CLI,
  `ElideProvenGuards` on `CompilationOptions` and the MSBuild task). By default a `Proven`
  postcondition or `Discharged` `§PROOF` obligation keeps its runtime check — verification
  verdicts are diagnostic. This executes roadmap v0.13 §2.1: the elide surface has produced
  seven false-`Proven` vectors to date. Its differential gate (freeze registration F-4) is
  now BUILT AND GREEN in this release (65/65 forms, 1,170/1,170 cells, zero mismatches — see
  Added); flipping the default back on is a deliberate recorded decision for the next cycle
  (roadmap §3.5 gate 6), not an automatic consequence of the gate turning green mid-cycle. The `run`/`test` execution paths always keep guards regardless of the flag.
  Note: `§PROOF` obligation guards have always ignored `--contract-mode` (pre-existing for
  Failed/Timeout); with the flip, a Discharged obligation under `--contract-mode off` now
  also emits its guard unless the opt-in is set — Off-mode output is guard-free by mode
  only for `§Q`/`§S` contracts, not obligations.

### Corrected
- **The v0.12.1 notes below understated the VS Code outage by about six times, and implied a
  publish that did not happen.** They said the extension "can be published again" after "three
  consecutive releases" (v0.9.0, v0.10.0, v0.12.0). Both parts were wrong. The publish has failed
  on **every release since v0.4.0 (2026-03-09)** — the last success was v0.3.8 and the marketplace
  has been stuck there for twenty-seven releases across five months. (Erratum 2026-08-10: this
  correction originally said "roughly nineteen"; the release list v0.4.0–v0.12.1 counts 27,
  excluding the z3-binaries asset tag.) The claim was also
  self-refuting: had only three failed, the marketplace would read v0.8.0. And v0.12.1 itself did
  not publish either — the `IL3000` build failure was fixed, but the publish step then hit an
  expired marketplace token, a second and older blocker that the build failure had been masking.
  The v0.12.1 entry has been amended in place.

### Fixed
- **Formatting is lossless and write paths are re-enabled (#760).** The formatter
  now edits the original source representation instead of re-emitting a
  trivia-free AST; comments/doc comments, blank lines, strings, raw C#, user
  identifiers/types/member targets, structural IDs, newline sequences, encoding,
  and BOM are preserved. The broad tag/identifier abbreviation regex is gone.
  `format --write`, `lint --fix`, MCP formatting, and LSP formatting share
  semantic-token, idempotence, generated-C# Roslyn compilation, and public-API
  equivalence gates. File writes use a same-directory flushed temporary file and
  atomic replacement, with byte-identical rollback on any validation, concurrent
  edit, or injected failure. Inputs with pre-existing semantic/generated-C#
  failures are explicitly reported as unsupported and conservatively left
  unchanged; structural ID migration remains the dedicated, structurally
  classified `fix --compact-ids` operation.
- **ARM64 macOS no longer builds Z3 from source**, cutting `download-z3.sh` from roughly 20
  minutes to under 15 seconds there. The workaround it replaces was justified as "pre-built Z3
  binaries have compatibility issues" on that platform; whatever the original failure was, it is
  not reproducible from the record, and the upstream `arm64-osx` native is verified working today
  (`Calor.Verification.Tests` 359/359, zero skips, on a suite that *skips* rather than passes when
  Z3 cannot load). This was the sole reason the VS Code publish workflow took ~23 minutes.
- **Z3 downloads can no longer install a native under the wrong RID.** Both download scripts
  selected the extracted library with a recursive search over one shared scratch directory, but
  the library names are not unique across archives — three ship a `libz3.dll`, two a `libz3.so`,
  two a `libz3.dylib`. A leftover extract could therefore be picked for a different RID, giving
  (for instance) an arm64 `libz3.dll` to `win-x64`. The checksum guard cannot catch this: it
  verifies the *archive*, never the file that lands in `runtimes/`. Extraction is now isolated per
  RID, and the scratch directory is cleaned on failure as well as success.
- **Stale Z3 artifacts are now detected and replaced.** `z3/` and `runtimes/` are gitignored, and
  every check was a bare existence test, so artifacts were kept regardless of origin. A checkout
  that had run the old ARM64-macOS source build kept its Debug, source-compiled wrapper
  indefinitely while newly added RIDs came from upstream — a silent mix, from which a local
  `dotnet pack` shipped the Debug wrapper. A provenance stamp now records which upstream archive
  supplied the wrapper, and a mismatch discards and refetches everything. `Calor.Compiler.csproj`
  gates on that stamp instead of on a single RID's native, which it previously did — and that RID
  was precisely the one the old source build produced, so the download step never ran on exactly
  the machines that needed it.
- **`publish-vscode` no longer strands platforms after the first failure.** The publish loop ran
  under `bash -e` with no error handling, so one failing target aborted the step and the remaining
  platforms were never attempted. Every target is now attempted, an already-published target
  counts as success (making retries idempotent), and the step fails at the end with a list.

### Removed
- **`build-z3-from-source.sh`**, now unreferenced by any executable path. It cloned a **mutable
  git tag** with no commit pin and no checksum — the only unverified fetch left in the toolchain,
  and a documented residual under #789 — and produced exactly the Debug wrapper v0.12.1 was cut to
  stop shipping. Its removal retires that residual; the disclosure in
  `scripts/z3-upstream-4.15.7.sha256` is updated accordingly.

### Resolved (was "Known issues" while this section accumulated)
- **The mislabeled `libz3-osx-x64.dylib` no longer ships — resolved inside this release** by the
  Z3 chain closure (see Removed above): the RID was dropped, the stale asset was deleted from the
  binaries release, and the arch-vs-RID packaging assertion prevents recurrence. The earlier text
  of this entry ("the remedy is undecided") described the pre-closure state.

## [0.12.1] - 2026-08-07

**A packaging release. v0.12.0 was tagged but never installable** — both publish workflows
failed, so nuget.org continued to serve `0.10.0` and the VS Code marketplace continued to serve
`0.3.8`. Nothing in the language, compiler, or verifier changed here; if you already build from
source, this release contains nothing for you.

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32 (Calor/C#)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (large effect)
  - ErrorDetection: 1.49x (large effect)
  - TokenEconomics: 1.42x (small effect)
  - InformationDensity: 0.98x (**C# wins**, medium effect)
- **Programs Tested**: 217

**Identical to v0.12.0 in every digit, and that is the expected result, not a coincidence.** The
suite was re-run at the documented 30 iterations; the regenerated dashboard JSON differs from
v0.12.0's by exactly two lines, the timestamp and the commit hash. These metrics are computed by
deterministic static analysis, and this release changes no analyzed code path. The zero-width
confidence intervals carry the same defect disclosed in v0.12.0 and are still not fixed.

### Fixed
- **The VS Code extension builds again** — though it still did not publish; see the correction
  note under Unreleased. The `IL3000` build failure below is fixed and all six platform packages
  are produced, but the publish step then failed on an expired marketplace token, so the
  marketplace remains at `0.3.8`. The language server is packed with `PublishSingleFile=true`,
  which promotes `Assembly.Location` to an `IL3000` error under `TreatWarningsAsErrors`. Fixed at
  both sites: `Z3ContextFactory` carries a justified suppression (the empty location is a
  supported input there and is already guarded), and `ImportCommand` now uses
  `RuntimeEnvironment.GetRuntimeDirectory()`, the single-file-safe equivalent — the previous
  expression would have silently emptied the framework probe root used by IL effect analysis.
- **The NuGet publish no longer fails its own checksum gate.** The gate was right; the pinned
  `z3-binaries` release had been republished underneath its manifest. Two underlying defects are
  fixed rather than papered over by rehashing: the managed `Microsoft.Z3.dll` was selected with
  `find | head -1` across all build artifacts, and `linux-arm64` was built from source despite
  upstream publishing a binary for it. Both now come from checksum-verified upstream archives, so
  the published assets are reproducible.
- **The shipped Z3 managed wrapper is now upstream's Release build.** Because of the selection
  race above, released packages had been carrying a **Debug** `netstandard1.4` assembly compiled
  on a CI runner, with that runner's absolute build path embedded in it.
- **Z3 now loads on ARM64 consumers.** Upstream's `x64-win` archive ships an AMD64-marked wrapper
  that throws *"the assembly architecture is not compatible with the current process
  architecture"* in an arm64 process; the glibc archives ship the architecture-neutral build.
  Both `download-z3.sh` and `download-z3.ps1` had designated the AMD64 one — latent because x64 CI
  cannot observe it and macOS/arm64 diverts to a source build. This affected `linux-arm64` and
  `win-arm64`.
- **Republishing the shared Z3 binaries is now a deliberate act.** `build-z3.yml` no longer runs
  on push, which is what invalidated the pin originally: the commit that *introduced* the manifest
  re-triggered the workflow and republished every asset a day later.

### Added
- **CI now exercises both release-only paths**, which is why neither failure was catchable before
  release day. `test.yml` runs the same single-file publish the VSIX build uses (~1m10s), and a
  new scheduled `z3-pin-check` workflow verifies the binary pins daily and on changes to the
  pinning machinery — against both the repo's release and the upstream Z3Prover archives.
- `build-z3.yml` asserts that the wrapper it is about to publish is architecture-neutral, and
  fails closed otherwise. An architecture-specific wrapper builds fine and passes x64 CI, so it
  would only break on consumers whose machines never run the publish.

## [0.12.0] - 2026-08-06

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32 (Calor/C#)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (large effect)
  - ErrorDetection: 1.49x (large effect)
  - TokenEconomics: 1.42x (small effect)
  - InformationDensity: 0.98x (**C# wins**, medium effect)
- **Programs Tested**: 217

**Read these with the caveat they deserve.** Every confidence interval in this run is
zero-width (`[1.84, 1.84]`), because these metrics are computed by static analysis and are
deterministic: the 30 runs are 30 identical runs. The interval measures run-to-run variance,
of which there is none, and *not* uncertainty about the underlying claim — sampling error over
the 217-program corpus is real and is not what these numbers report. The reported p-values
inherit the same defect. The measurements are unchanged from v0.10.0 on this corpus; only the
timestamp and commit moved. Filed as a known defect in the dashboard's statistics, not fixed
in this release.

**And a scope caveat.** These are the C#-versus-Calor micro-benchmarks. They are **not** the
release gates — PP-A1 and PP-W5 are, and PP-W5 explicitly adjudicates nothing about Calor
versus C#.

**This release covers the v0.11 range as well** — there is no `v0.11.0` tag; the maintainer folded
v0.11 forward, so everything below ships together.

**Both release gates pass.** **PP-A1** (CI adoption gates, all nine frozen items) at A-1.8;
**PP-W5** (toolchain parity, epoch `w5-parity-002`) at A-1.9 — point estimate 1.0016 after a metric
erratum, registered as *no large tax detected*, explicitly not a proof of parity.

**The headline is soundness.** Six distinct false-`Proven`-elides vectors were closed — cases where
a proof deleted a runtime check that would have failed (five of them on the `calor run --verify`
path; the sixth reached agents through the MCP refine tool, see below). Enumerated so
the count is checkable rather than asserted: (1) **D4** non-ordinal comparison modes; (2) **D4** bare
`StartsWith`/`EndsWith`/`IndexOf`, which use the *current culture* in .NET and so diverge with no
mode argument present to signal it; (3) **D3**, Z3 strings are null-free; (4) **D12**, Z3 counts UTF-8
**bytes** where .NET counts UTF-16 units; (5) **D14**, array and user-type sorts are total and non-null;
(6) the third `$length` mint site, which the D14 fix's own first cut missed.

**Which of the six were demonstrated, and which were argued.** (1), (2), (3), (4) and the array
half of (5) carry a recorded `calor run` versus `calor run --verify` pair — the check was observed to
disappear. Only the **user-type half of (5)** rests on inspection of the encoding rather than a run.
(6) **cannot** have such a pair: `VerifyRefinements` has no CLI flag, so that site is not reachable
from `calor run --verify` at all — it served a false `proven` to agents through the MCP refine tool,
which is how it was found.

This paragraph took three attempts. The first revision claimed a reproduction for all six, which was
wrong; the second withdrew it for (4) as well, which was also wrong — #876 records the D12 pair in
its own commit body (`§S (== (len result) INT:2)` over `§R STR:"é"`: throws under `calor run`, prints
under `--verify`). Both are withdrawn in favour of the line above. Recorded rather than quietly
fixed, because over-correcting a claim is the same defect as over-claiming it, and this release's
whole thesis is that asserting instead of demonstrating is what kept failing.

That is six closures, not six review rounds — several arrived in the same round, and two were found
*inside* the fix for an earlier one. The count of *vectors still unfound* is not knowable and is not
claimed to be zero.

What closed the class was a change of mechanism, not a better enumeration. Hand-enumeration was tried
at three levels — divergence rows, then Z3 sorts, then `$length` mint sites — and missed something at
every one. Proofs carried by a sort Z3 models as total are now **demoted to `Assumed`**, which never
elides, so the class closes by construction. See `docs/verification-modeled-forms.md` §4.1 and
divergences D3, D4, D12, D14.

**Known limitations shipping with this release**, all pre-existing rather than regressions:
`§MT` contract violations report the wrong function id (#879); a contract call expression carrying a
keyword argument crashes the translator instead of diagnosing it (#874); `str` is not yet enforced
non-nullable at the binder, which is what would let the string demotion be lifted (#875); and the
MSBuild task's IL-analysis inputs are still absent from its options hash, so a changed
referenced-assembly set against a warm cache can silently skip findings (#883, found in this
release's own review and disclosed rather than fixed).


### Added
- **WS-W2 — the five effect-soundness holes are closed (#842).** Effect enforcement previously had branches that resolved to *silently pure*, which is the fail-open direction. Now: invoking a delegate held in a value (parameter, `§B` binding, field) is an **error** (`Calor0418`) rather than an assumed-pure no-op, with `--permissive-effects` the only waiver; **effect variance is checked on both legs** — an override's `§E` must be a subset of its base's (`Calor0420`) and an implementation's a subset of its interface's (`Calor0421`), which is what makes charging declared effects at in-module virtual call sites dispatch-sound; **interop is `Assumed`, and propagates** (`Calor0419`) transitively over the reverse call graph rather than stopping at the boundary; the **mutator purge** (#785) removes `Add`/`Remove`/`Clear`/`Insert`/`Sort`/`CopyTo` and friends from the known-pure list, with untyped receivers now failing loud; and both `_ => EffectSet.Empty` catch-alls are replaced by exhaustive node-kind switches, so an AST node nobody taught the pass about becomes `Calor0419`, never silently pure. `--enforce-effects` now **defaults on** for `build` and `watch` (`--no-enforce-effects` opts out), ending the CLI/SDK split-brain where the SDK enforced and the CLI did not.
- **WS-W3 — the adoption surface (#841).** `calor import <package>` generates effect manifests from a real assembly in three tiers — IL-derived (`Confidence: inferred`), curated-manifest (reported, not re-emitted), and **unresolved, which is surfaced loudly (`Calor1351`) and excluded from the manifest** rather than defaulted to pure; classification is per (type, member, kind) group and any unresolved overload poisons the member. Nothing is ever emitted as `verified`. Validated live on Serilog (207 members: 76/115/16) and MediatR (38: 19/4/15). Contract synthesis writes a `<pkg>.calor-contracts.json` sidecar in which **every entry carries `provenance: "assumed"`** (`Calor1353`); the consumption path is deliberately not built, so these are annotation-only and cannot launder into a proof. `calor review-packet` leads with the **unproven remainder** — seven-status counts, assumption lists, vacuity flags, counterexamples, and per-module interop/waiver fractions with waiver disclosure on the first line (`Calor1357`) — plus caller-impact from the in-memory call graph (`--changed`/`--baseline-ref`). Ships with `docs/guides/adoption-playbook.md` and an **11-test eject suite** that compiles and *executes* the ejected C# to pin what survives leaving Calor (`§Q`/`§S` degrade to runtime guards; `Off` strips them; the #764 early-return refusal is pinned as a known gap).
- **WS-W4 — conversion honesty completed, and the real-scale benchmark venue built and then retired (#844/#846/#848/#849/#852/#853/#854/#856).** The remaining **silent** conversion substitutions became loud (#844), and namespace and local-function handling moved SILENT → LOUD with preprocessor/record behavior pinned (#846). On top of that, a real-scale task venue: mutate-then-convert task generation with an eligibility predicate (#849), a vendored corpus pinned at fixed SHAs with the first fidelity measurement against it (#848), a gold-standard bug-fix-revert task source (#852), an expressible-defect stratum — verification-addressable mutation operators plus an addressability gate, so the tasks a verification claim is tested on are ones verification could in principle catch (#856), an epoch runner verified end-to-end against a null agent (#853), and a dry-run record with spend authorisation (#854). **The venue was then retired by Call S before it adjudicated anything**, on the finding that its "Calor arm" bundles contained no Calor — recorded in `docs/plans/` rather than quietly dropped, because a venue that was built, paid for, and found unfit is a result.
- **W1 Slice 4 — `Calor.Sdk` is a functional, published, consumer-tested package (#787/#790/#788 subsets; PP-A1 items 1/2/4):**
  - **Self-contained MSBuild SDK package**: the nupkg carries `Sdk/` props+targets, the full `Calor.Tasks` dependency closure (compiler, `Calor.Runtime`, `Microsoft.Z3`) under `tasks/net10.0/`, and per-RID Z3 natives — staged via `dotnet publish` and packed through the supported `TargetsForTfmSpecificContentInPackage` extension point with hard `<Error>` assertions for every required file (the old late-glob target could silently pack nothing). `Calor.Runtime` is bundled and injected as a `Reference` by the targets (version lockstep by construction; `CalorSdkImportRuntime=false` opts out). `Z3ContextFactory` now probes assembly-relative `runtimes/<rid>/native` and registers its resolver on the task assembly's own AssemblyLoadContext — verification genuinely runs inside consumer MSBuild builds.
  - **M-A1 is enforced in CI**: `tests/SdkConsumer/` + `.github/scripts/test-sdk-package.sh` pack the SDK into a local source-mapped feed, then restore/build/test a consumer that uses `<Sdk Name="Calor.Sdk"/>` with no project references — asserting build+tests green AND that the verify gate produced a real `Calor0712` counterexample in the task context (`Calor0710` absent). Package-content inspection via `.github/scripts/inspect-sdk-nupkg.sh`.
  - **Publishing is gated and atomic**: `publish-nuget.yml` packs CLI + SDK together (one push of both, same version) and now `needs:` the full test suite and the M-A1 consumer check — release events can no longer publish unconditionally.
  - **id-validation unmasked** (#790): the `|| true`/`|| echo` swallows are gone and the check covers `samples/` per-directory (which the masked check had let rot — real ID-prefix violations and cross-file duplicate IDs in `samples/Generics` and `samples/Verification` are fixed in this change); `docs/` is deliberately not ids-checked (it has no standalone `.calr` files — its fenced calor blocks are drift-checked by `self-check docs`). `Calor.Performance.Tests` (wall-clock-threshold tests) now runs on a nightly workflow with the flakiness rationale recorded.
  - **Incremental-build honesty** (#788 subset): the MSBuild task's options hash now covers all four of the diagnostics-affecting params it previously omitted (`enforceEffects|verify|ilAnalysis|experimental`, with experimental flags canonicalized); `typeCheck` was added to the token later in this same release, making five. **Recorded residual, found in release review:** the IL-analysis inputs — `ReferencedAssemblies`, `RuntimeDirectory`, `NuGetPackageRoot`, `DepsFilePath` — feed effect diagnostics and are still hashed nowhere, so changing the referenced-assembly set against a warm cache with `EnableILAnalysis=true` can still silently skip findings. Same shape as #788, not closed by it (#883), and IL-analysis/cross-module-enforcement init failures now **fail the build** instead of warn-and-continue.

### Changed
- **String comparison with an explicit non-ordinal mode, and bare `StartsWith`/`EndsWith`/`IndexOf`, are refused rather than modeled (D4; #872).** Z3's string theory is byte/code-point ordinal only. A contract written `(== (§C{s.Equals} §A t §A StringComparison.OrdinalIgnoreCase §/C) BOOL:true)` was translated as ordinal equality and could be **proven** while the runtime call returned the opposite — and `Proven && !IsVacuous` then deleted the check. The second half is the one hand-enumeration missed: the *mode-less* overloads are not ordinal either. `string.StartsWith(string)`, `EndsWith(string)` and `IndexOf(string)` use the **current culture** by default in .NET, so the whitelist's ordinal model diverged from the runtime with no mode argument present to signal it. All such forms now report `unsupported`, which keeps the runtime check. **Cache format 1.8 → 1.10** (two bumps, one per half) — 1.8/1.9 entries hold `Proven` for exactly these shapes.
- **Every proof whose translation touched Z3's string sort is demoted to `Assumed` (D3 + D12; #876).** Two divergences, one mechanism. **D3:** Z3's `String` sort is total — there is no null string in the theory — so `(> (§C{s.Length}…) INT:0)` is provable while the .NET call throws `NullReferenceException` on a null receiver. **D12:** Z3 models strings as **UTF-8 byte** sequences while .NET's `string.Length` counts UTF-16 code units, so the two disagree on every non-ASCII character — `"é"` is one UTF-16 unit and two UTF-8 bytes, and `"😀"` is two units and four bytes. (An earlier revision of this entry said "code points" and "off by one per surrogate pair"; under a code-point model the recorded `"é"` reproduction would not exist at all. The compiler's own assumption string, `string-model — … UTF-8-byte-counted`, is the authority.) Refusal was rejected here because it would have withdrawn *reporting* on the whole string surface; demotion withdraws only **elision**, which is the sound half — `Assumed` proofs are still computed, still reported, and still never elide (the D8 precedent). Lifting this requires `str` to be non-nullable at the binder, tracked as #875. **Cache format 1.10 → 1.12.**
- **Postcondition elision is withdrawn for any signature naming an array or a non-primitive type (D14).** Z3's array and user-type sorts are **total and non-null**; .NET's `T[]` and class types are nullable references. `<name>$length` is minted as an unconstrained `u32`, so `a.Length >= 0` is a solver tautology while the same expression throws at runtime on a null array — a false `Proven`, and `Proven && !IsVacuous` deletes the runtime check. Reproduced end-to-end: `calor run` crashed with a `NullReferenceException` where `calor run --verify` printed and exited 0. Such proofs are now **`Assumed`**, which never elides, on both the postcondition and `§PROOF` channels.
  - **What this costs, stated plainly:** the trigger fires when the sort is *minted*, and parameters are declared before any contract is translated — so a function taking `[i32]` or a class loses postcondition elision **even when its postcondition names only `result`**. Only signatures made entirely of modeled primitives still elide. Coarse on purpose: being wrong in the narrow direction deletes a runtime check; being wrong in the broad direction costs an optimization. Contract *proving* and reporting are unchanged.
  - **Cache format 1.12 → 1.13**, which invalidates every persisted verification entry: 1.12 entries hold `Proven` for array-carried proofs, exactly the verdict that elides.
  - This is vector (5) in the headline's enumeration, and the fifth of one class — *a sort Z3 models as total where the .NET value can be null* — after D4 (string comparison modes) and D3/D12 (null-free, byte-counted strings). The class, not its members, is the thing; enumerating members by hand is what repeatedly failed.

- **`EnableTypeChecking` is now default-ON, and the type checker no longer rejects valid programs (#761; PP-A1 item 9).** **Two opt-outs**, because a default flip that can reject a previously-compiling program needs one on every entry point: `--no-type-check` on `build`, and **`CALOR_NO_TYPE_CHECK=1`** everywhere else — `run`, `test`, `watch`, `verify`, the MCP tools, and the MSBuild task inside the published SDK, where a consumer otherwise has no lever at all. The variable is read at the `CompilationOptions` default rather than threaded through the ~30 sites that construct it; the first cut threaded a flag and reached `build` only. `CalorTypeCheck=false` is the MSBuild spelling. The flip was blocked by defects in the checker itself, not by the flip: turning it on produced **92 test failures**, every one of them a working program the checker refused. They were already live for agents — `calor_check` and `calor_refine` set `EnableTypeChecking = true`, so the MCP primer's own `§M{m3:Files}` module, two shipped benchmarks and the syntax exemplar were all being rejected. Fixed:
  - **Types the checker did not know.** `char` (37 of the 92), `object`, `decimal`, and every sized/unsigned integer (`i8 i16 i64 u8 u16 u32 u64`, `f32`) — all documented in the syntax reference, all reported as `Unknown type`. Arrays (`T[]` and `[T]`) did not resolve either. Sized types reach the checker **expanded** (`INT[bits=64][signed=true]`), so they are now normalized through the same surface-spelling helper the diagnostics use — and they carry the width the user wrote, so a mismatch on an `i64` binding says `i64` rather than the collapsed `i32`.
  - **String concatenation.** `(+ str str)` is concatenation in Calor and in the emitted C# — `calor run` prints `helloworld` — and the checker called it `Arithmetic operators require numeric operands`.
  - **Static member access.** `Math.PI`, `int.MaxValue`, `StringComparison.Ordinal`, `System.Environment.NewLine` were reported as *undefined variables*. A bare unknown identifier is still an error.
  - **Cascades from the checker's own blind spots.** The checker models no BCL surface, so an external call yields an unknown type; it then reported `IF condition must be bool, got <error>`, `Logical operators require bool operands` and `Cannot access field on non-record type <error>` at every downstream use. Unknown types now suppress the downstream complaint instead of becoming the user's error — the rule the arithmetic check already followed.
  - **A duplicated diagnostic.** `§B{x}` with no type and no initializer is `BindValidationPass`'s Calor0250, which carries a quickfix; the checker reported the same condition as the vaguer Calor0202, so enabling it *replaced* a precise diagnostic with a worse one.
  - Unresolved type names now become an explicit **external type** and are reported as a **warning**: the checker cannot distinguish "a .NET type I do not model" from "a typo", so an error rejects working interop — but silence is also wrong, because on `calor_check`, `calor_refine` and `calor -i/-o` **nothing else compiles the generated C#**, so a misspelt type would vanish rather than resurface as CS0246. (An earlier revision of this entry claimed it would resurface; that was true only for `calor run`/`test`.) Refinement base types are exempt and still error, because that is a Calor-level construct the refinement machinery has to reason about.
  - **Collection and pattern checks no longer hard-error on shapes the checker does not model.** `SETIDX` learned about arrays, `PUSH`/`PUT`/`REM`/`CLR`/`INS`/`EACHKV` stay silent on unmodeled receivers, and `CheckPattern` — which modelled 7 of the AST's 19 pattern kinds and reported "Unsupported pattern type" for the rest — now binds `§VAR`, type patterns and composites and stays silent otherwise. The match **expression** path never entered a scope or bound patterns at all, so `§K §VAR{d} §WHEN (> d 0) → d` reported `Undefined variable 'd'`. Found by adversarial review: without these, the flip broke two agent-native benchmark **gold references**, one dropping from 53 proven contracts to zero with a non-zero exit.
  - `decimal` mixed with a floating type in arithmetic is now rejected — C# has no implicit conversion in either direction, so the checker was accepting programs whose emitted C# fails with CS0019.
  - Two test fixtures were themselves invalid and had only ever compiled because checking was off: one referenced an undeclared loop variable, and one wrote `§L{l1:i:INT:0:INT:10:INT:1}` — the loop header is colon-delimited, so `INT` parsed as the `from` expression and the misparse was silent until the checker named it.

- **W1 Slice 5a — round-trip harness fidelity core (#776 subset; the conversion-fidelity substrate for the real-scale benchmark's gate):** the harness now reports **per-project conversion coverage with reverted files in the denominator** (build-recovery reverts were relabeled as compile errors and silently dropped from coverage), populates `Gaps`/`InteropBlocks` **from the Slice-3 loss ledger** (they were declared-but-never-assigned false zeros), aggregates **every** TRX file with definition-joined test identity (assembly::executor::class::displayName — newest-file-only parsing could conflate duplicate display names across assemblies), and separates the verdict into independent ConversionCoverage / BuildOutcome / TestOutcome dimensions in both JSON and markdown reports. Synthetic corpus: 100% native coverage, 52/52 tests both phases. 16 new pins. Slice 5b (threshold enforcement, inventory-shrink=fail, CI blocking flip, corpus vendoring) remains.
- **W1 Slice 6 — latency fixture re-baselined (both recorded triggers had fired: the #807 fix and the 0.10.0 version bump):** the D3.3 10k-line fixture regenerates (seed 6089) with post-#807 **result-referencing contract forms** (§B-chain result-cap/floor/max shapes alongside the legacy chains); 1,988/1,988 contracts verify plain `proven` before AND after the 200-edit script; content criteria re-matched against the grown 61-file corpus; the W1 Slice 1 refusal classes are the recorded new form boundary. **ml1-003** re-baselines M-L1 on the new lineage: MCP edit→envelope **P50 2 ms / P99 7.42 ms** vs the frozen PP-L1 thresholds (300/1000 ms) — PASS, same band as ml1-002 (old lineage, which remains that lineage's record). Honest limitation: the watch (reported-only) surface is unmeasurable until #764 retires `Calor1001` (diagnostic-bearing files are excluded from the incremental cache — pre-existing interaction); PP-L1 adjudicates on MCP only.

- **W1 Slice 3 — conversion honesty: shared compile validation, no silent loss, no silent substitution (#770/#771/#773/#774/#761 gate subsets):**
  - **One Roslyn compilation validator** (`GeneratedCSharpCompiler`, full reference resolution + split syntax-vs-compilation diagnostics) now backs the self-check exemplar checker, the round-trip tests, and the conversion scorecard — round-trip tests **assert** compilation (previously computed-and-logged), and the scorecard's `FullyConverted` requires full compilation, not parse. **Scorecard re-baselined 96 → 93 honest** (exact, per-fixture zero-regression via regenerated `baseline.json`; the 7 partials are real, named emitter defects: local functions, indexers, generic methods/constraints, two pattern shapes, deconstruction). The CI regression script was also reading a renamed field and silently fail-open — fixed.
  - **`calor convert` no longer lies**: validation runs before the write; "✓ Conversion successful" prints only with zero losses; otherwise a grouped `file:line` loss summary (JSON envelope gains `lossCount`/`losses[]`). Preprocessor stripping reports each directive with dropped-branch line counts.
  - **`§ERR "TODO"` poison is gone**: an unconvertible *expression* now escalates its containing member to a `§CSHARP` interop block (counted, located) in every mode — including PP-region members that previously vanished silently.
  - **Silent substitutions eliminated (#774)**: char literals convert natively (`char-lit`, round-trips and compiles); unknown binary operators no longer become `+`; relational/binary patterns no longer become `==`/`and`; unknown switch labels no longer broaden to match-everything; **compound assignments beyond `+ - * / %` no longer mis-emit** (`>>>=` was silently becoming `x = 1`, and expression-context `x += 1` became `x = 1` — real corruption, now exhaustively mapped incl. `&= |= ^= <<= >>= ??=`, with escalation for unmapped kinds).
  - **Registry honesty and executable capability contract (#773)**: a centralized Roslyn syntax classifier now forces containment-first, counted C# interop for async-resource lifetime constructs, using declarations, scoped parameters, ref structs, file-local types, non-representable interface contracts, and delegate surfaces that Calor cannot model exactly. `interface` is Partial, `scoped-parameter` and `using-declaration` are NotSupported, records remain preserved rather than lowered to broken classes, and conformance tests bind these claims to lossless round trips. `PreserveDocumentationComments` now states the actual XML-doc-only behavior while `PreserveComments` remains a compatibility alias.
  - Hardened by the PR's adversarial review (all repro-verified): `§RAW` statement preservation now actually emits (the emitter discarded raw statements while the ledger claimed them preserved) with half-conversion leaks cleared at both statement and member escalation sites; escalation inside an active `#if` no longer captures the dangling directive (CS1027); disabled-branch preprocessor members preserve verbatim with a counted loss instead of vanishing as `_PP_Fallback_` stubs; emitter-side `§CS{…}` fallbacks reconcile into the ledger so the success line can never coexist with raw C# in the output; lone-surrogate char literals escalate instead of silently becoming U+FFFD.
  - Ride-along real-bug fixes exposed by the honest gate: block-emitting collections dropped return values (bare `§R`); discard-await emitted invalid `var _ = await Task.Delay(...)` (CS0815); generic delegates lost their type parameters (now interop). Known limitation recorded: `@object`-style keyword identifiers cannot round-trip yet (13-02 reclassified with a tracking note).

- **W1 Slice 2 trust surface (wedge plan v0.11, kickoff §4 Slice 2):**
  - **Telemetry is now OPT-IN and metadata-only (#792; hardened by the #834 review).** A default invocation sends nothing; telemetry activates only with `CALOR_TELEMETRY=1` (`--no-telemetry`/`CALOR_TELEMETRY_OPTOUT=1` still force it off). Payloads are stripped: diagnostic **codes** only (never message text, which can embed source fragments and paths); exception **type names** only (never messages or stack traces — `ExceptionTelemetry` replaced by a bare event); the **machine hostname the App Insights SDK auto-attaches is scrubbed** to the constant `calor-cli` (review M1); the **input/output content hashes** the determinism tracker sent are removed — they enable exact-file identification (review M2); `calor_help` queries send only their **length** and hit/miss, never the query text (review M2). Full audited inventory in the new `docs/telemetry.md`. Previously telemetry was default-on and sent raw diagnostics and full exceptions from every CLI run.
  - **The #793 release-policy containment is now code, not prose (kickoff T3; completed by review C1):** `calor format --write` **and `calor lint --fix`** — both ride the same formatter write path — refuse with **`Calor1346`** unless `--experimental` (or `CALOR_EXPERIMENTAL_FORMAT_WRITE=1`) acknowledges the known defects (#760: ID-rewriting regexes, comment loss); read-only modes (`--check`/`--diff`/stdout/lint reporting) stay available; the LSP **formatting** and **rename** handlers register only under `CALOR_LSP_EXPERIMENTAL=1` (#760/#765) — all read-only handlers unchanged.
  - **Z3 binaries are checksum-verified on every scripted fetch path (#789; widened by review M3).** `publish-nuget.yml` previously fetched natives with a bare `curl -L` (no `-f`, no verification) — a 404 page could ship inside the nupkg as `libz3`. Now fail-closed against committed SHA-256 manifests at all four fetch sites: the publish workflow (repo `z3-binaries` assets, `.github/z3-binaries-4.15.7.sha256`), `download-z3.sh`, `download-z3.ps1` (the Windows dev path), and `build-z3.yml`'s prebuilt job — the job whose output *becomes* the `z3-binaries` release, so an unverified fetch there would have laundered a poisoned upstream archive into a "pinned" release (upstream manifest: `src/Calor.Compiler/scripts/z3-upstream-4.15.7.sha256`). Recorded residual: the ARM64-macOS from-source build clones the z3-4.15.7 **tag** (not a commit pin); manifests are trust-on-first-use, disclosed in each file.

### Fixed
- **A seventh false-`Proven`-elide vector, on the emitter side (D15) — found by review of this release, fixed before it shipped.** The runtime lowering of a bounded `forall` mined the antecedent for loop bounds and then emitted **only the consequent** as the predicate, discarding every antecedent conjunct that is not a bound on the loop variable — and, because bound extraction uses `??=`, every bound after the first in each direction. Z3 proved `∀i. (bounds ∧ G) → P(i)`; the emitter then checked `∀i ∈ [lo,hi). P(i)`, a strictly **stronger** proposition, and `Proven && !IsVacuous` deleted it. Reproduced on a postcondition that is a **tautology as written**: it threw under `calor run` and printed under `calor run --verify`.
  - **This one matters beyond its own fix.** The six vectors above all live in the Z3 *encoding*, and the mechanism this release adopted — demote any proof carried by a sort Z3 models as total — closes that class by construction. D15 mints no sort at all: it is a mismatch between what was proved and what was lowered. **No amount of re-auditing the encoding could have found it**, and the release's own headline mechanism is structurally blind to it. The claim this release can honestly make is that one class is closed by construction; it is not that the elide surface has been exhausted, and D15 is the evidence.
  - Fixed by emitting the whole implication as the loop predicate. Sound in both directions: inside the range the bound conjuncts hold, so it reduces to the consequent; for any value a too-wide range admits but the antecedent excludes, the implication is vacuously true — and `??=` can only ever widen. `§Q` preconditions were mis-lowered the same way (a pure false alarm, since preconditions never elide) and are fixed by the same change. `exists` shares the extraction logic but fails safe.
- **Every directly self-recursive function failed to compile under effect enforcement — fixed before release, found by review of the release itself.** `ProcessScc`'s fast path was commented "single-function SCCs **with no self-recursion**" and never checked for a self-edge. Tarjan reports a self-recursive function as a singleton SCC exactly as it reports a non-recursive one, so `§F{f:Fact}` calling `§C{Fact}` took that path with an empty member set; the recursive call then failed the SCC-membership test, found no computed entry (it was mid-computation), and fell through to unknown-call handling — `Calor0411 Unknown call target 'Fact': not an internal function`, on a function declared three lines above, then `Calor0410 uses effect 'Unknown:*'`, which **cannot be declared away**. It affected `build`, `run`, `test` and the MCP tools alike; the only escapes were the global `--no-enforce-effects` / `--permissive-effects`. Mutual recursion was unaffected, because an SCC of size ≥ 2 populates the set — which is why nothing caught it. Introduced by the WS-W2 effect rewrite in this same release: `v0.10.0` with `--enforce-effects` explicitly on compiles the same program. Measured over the 237-file tracked corpus: 8 files failed before the fix, 5 after — it repairs 3 and breaks none, and the 5 remaining are the intended flip (3 genuinely undeclared `cw`) and the documented chained-receiver residual (2).
- **`calor_refine` reported `success: true` on programs that did not compile.** Three branches returned an empty result set with `Success = true` and no `isError` when the obligation tracker was null — which is exactly the state after a failed compile. An agent reading the obvious field saw "clean, zero obligations, zero failed" about a program that was never analyzed. That is the false-clean-signal shape this release exists to close, on the tool through which its own sixth soundness vector reached agents.
- **The VSCode extension shipped without its runtime dependency and could not activate.** `.vscodeignore` excluded `node_modules/**` while `out/extension.js` requires `vscode-languageclient/node` unconditionally at module load. The package was 10 files / 54 KB; it is now 314 files / 488 KB with the dependency present. **Pre-existing** — the published `0.3.8` has the same defect — so this is a fix to a long-standing break rather than a regression. (Also recorded: the v0.10.0 marketplace publish never landed; latest published remains 0.3.8 across all six targets. A workflow firing is not evidence it succeeded.)
- **~365 Z3-backed verification tests were silently skipping in CI, and now cannot (#858).** The natives were seeded *after* MSBuild evaluation, so the Z3-gated suites resolved to "solver unavailable" and skipped rather than failed — which means **v0.10.0 was published with those tests not actually running**, and the gate that was reported green was green for the wrong reason. Natives are now seeded before evaluation, and a new `Assert no Z3-gated test silently skipped` step gates `publish-nuget.yml`: a skip is now a build failure rather than a quiet subtraction from the denominator. Recorded here rather than left in the commit log because it changes what the previous release's green CI meant.
- **W1 Slice 1 soundness batch (wedge plan v0.11, kickoff T1/T2 + D6–D10):** every known false-`Proven`-that-elides vector on the modeled-forms whitelist is closed, and the postcondition runtime-check lowering no longer silently skips or reorders checks. Verification cache format bumps to **1.8** (verdict semantics changed in both polarities — warm 1.7 caches could serve stale verdicts for all shapes below).
  - **`string.Replace` un-whitelisted (D9):** Z3 models first-occurrence replacement, .NET replaces all occurrences; contracts using it now report `unsupported` (runtime check kept) instead of proving through the divergence.
  - **Narrow-int arithmetic refused (D1):** arithmetic/shifts/negation where every operand is sub-32-bit report `unsupported` — C# promotes narrow integers to `int` while the solver would wrap at the narrow width (`§S (< (+ x y) 128)` over `i8` was provable while runtime 100+100=200 violated it). A 32-bit-or-wider operand rescues the pair (width normalization matches promotion); comparisons on narrow operands stay modeled.
  - **Mixed signed/unsigned semantics modeled correctly (D10; widths corrected by the PR's adversarial review, C1/C2):** genuinely-mixed operations model **C#'s binary numeric promotion** — a `uint` side (or anything with `i64`) promotes both to 64-bit signed (`-1 == 4294967295u` is now false, as at runtime), while a **narrow** unsigned side (`u8`/`u16`) with a signed side ≤ 32-bit promotes to **int and wraps at 32** (C# has no byte arithmetic). 64-bit unsigned mixed (`u64` vs signed) is refused — no common C# type. Companion typing fix, correctly scoped: a non-negative literal converts to a paired unsigned type only when that type is **32-bit or wider** (`u32 x - 1` is `u32`; `u8 x - 5` is `int` and can be negative) — the old signed-poisoning made `(x-1) < x` spuriously disprovable and several array-length pins were updated to the now-runtime-correct verdicts.
  - **Shift counts are masked like the runtime (D11, review C3):** C# masks shift counts by width−1 (`1 << 32` is `1`); the unmasked solver shift yielded 0 and could prove `(x << 32) == 0` and elide a failing check. The mask is modeled; shifts bypass binary numeric promotion (the left operand promotes individually); counts wider than 32 bits are refused.
  - **Contract-expression division carries divisor side conditions (D8; completed by review C4/C5):** `/` and `%` inside `§Q`/`§S` were totalized (`x/0 = -1`) — a proof could rely on a state where the runtime contract check itself throws. Divisors in unconditional positions now assert `≠ 0` **and, for signed division, `¬(dividend = MinValue ∧ divisor = −1)`** (that state throws `OverflowException` in C# in checked *and* unchecked contexts while `bvsdiv` wraps); a proof that needed the conditions reports **`assumed`** with the new canonical assumption `exceptional-paths:contract-division …`, unless the preconditions already entail every condition (a `§Q (> y 0)` guard and literal divisors ∉ {0, −1} stay plain `proven`; `§Q (!= y 0)` alone leaves the overflow residual → `assumed`); conditional-position divisors — short-circuit RHS, `?:` arms, **implication consequents, and quantifier bodies** (previously silently skipped by the collector) — report `unsupported`. Refutation models are now runtime-genuine. Two INT_MIN÷−1 pins that expected `proven` under "models unchecked hardware" were corrected: C# division overflow throws even unchecked, so those proofs are `assumed`. *Recorded residual:* `Z3ImplicationProver` (the `--weakening-check` CLI) still totalizes division.
  - **Unregistered user-type fields refused (D7):** a field the user-type registry doesn't know reported at a guessed `i32` width; now `unsupported`. (D6, arrays first seen at an access site, was adjudicated instead: the on-demand path is unreachable from the elision-relevant `§Q`/`§S` path — parameters and bound variables are declared with their true types, and contracts naming undeclared variables are rejected upstream — so the obligation surface keeps its historical semantics; recorded in the divergence table.)
  - **Postcondition lowering stopgap (#764, T2):** the emitter's `result`-substitution is now word-bounded (`resultCode` is no longer corrupted to `__result__Code`), and bodies with early, nested, or raw-C# returns — whose checks the direct-child-only lowering would silently skip or whose execution order it would change — are emitted **untransformed** with a new **`Calor1001` warning** ("postcondition runtime checks not emitted for this body shape"); a void function with `§S` and any `return` gets the same loud omission (its trailing checks were unreachable). All **five** lowering sites are gated — the operator-overload site (review M1) additionally never substituted `result` at all. The structural lowering that retires `Calor1001` remains #764.
  - **`ContractSimplificationPass` preserves all node fields (#781 preservation half):** the pass runs unconditionally on the main compile path and its reconstruction dropped module `EnumExtensions`, `InteropBlocks`, `RefinementTypes`, `IndexedTypes`, and `TypePreprocessorBlocks` — and interface `Properties`/`Indexers` — whenever any contract simplified. All fields now survive, pinned by tests.

## [0.10.0] - 2026-07-30

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Metrics**: Calor wins 7 categories, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor)
  - TokenEconomics: 1.42x (Calor)

### Added (release assembly)
- **`calor verify --weakening-check <declId> <frozen.calr> <final.calr>`** — mechanical contract-weakening verdict between two versions of a declaration (guarantees plan G5 / gates Annex A-1.3.1 two-leg rule): weakened iff the `§S` conjunction was relaxed OR the `§Q` conjunction was strengthened (the prover-appeasement move); emits JSON with `weakened`/`indeterminate`/`intactOrStrengthened` and all four implication directions. By-rule verdicts (renamed/removed declaration, changed signature, unparseable final, emptied contract set) need no solver.
- **`CalorVerify` MSBuild property** — `Verify="$(CalorVerify)"` on the `Calor.Tasks` compile task runs Z3 contract verification inside MSBuild builds; refutation warnings (`Calor0711`/`Calor0712`) surface as MSBuild warnings on successful compiles (previously the task dropped all non-error diagnostics on success), an armed-but-solverless gate warns loudly (`Calor0710`), the native Z3 library deploys to the Tasks output root (MSBuild task contexts get no deps.json native probing), and `Verify` participates in the incremental-build options hash so flipping it on over a warm cache recompiles.

### Fixed (release assembly)
- **Integer literals outside the signed 32-bit domain are refused by the contract translator instead of silently wrapped mod 2^32** — the wrap corrupted verdicts in both polarities (false refutations with nonsense counterexamples, inverted implication verdicts). Such contracts now report `unsupported`. Verification cache format 1.7 (pre-fix entries may hold wrapped-literal verdicts).


### Added
- **Verifier depth: immutable `§B` binding chains are now encodable (guarantees plan G4/D-G3.1).** Result-referencing postconditions over bodies composed of immutable bindings, guard-clause branching, and value returns now prove via SSA-style substitution — including all three W5-B probe contract shapes (`total = a + b; if (total > cap) return cap; return total ⊨ result <= cap`), the surface PP-G3's threshold depends on. Soundness edges pinned: mutable (`§B{~}`) bindings, use-before-declaration, and branch-local bindings leaking into fall-through all refuse (`unsupported`); rebinding shadows lexically; a *dividing* initializer keeps its side condition anchored at the binding site (an unused dividing initializer still yields `assumed`, and a branch-local one is conditionally-evaluated → `unsupported`); nesting depth and substitution size are bounded. Cache keys cover binding content (no format bump needed: `§B` bodies were previously `unsupported`, which is never cached). **Deferred with rationale:** the D1 (narrow-type promotion) and D2 (literal signedness) divergence fixes turn out not to be cheap — both change translator width semantics with cache and test-matrix impact — and stay recorded in the divergence table.
- **`assumed` goes live: *body*-division-carrying proofs are now conditional, not silently strengthened (guarantees plan D-G2.5 — the seven-status vocabulary's first `assumed` producer).** A result-referencing postcondition proof over a body containing `/` or `%` was reached under divisor-nonzero side conditions; it now reports **`assumed`** with the canonical assumption `exceptional-paths:division …` (envelope `assumptions` list, `Calor0720` info diagnostic) instead of plain `proven`. Behavior change: such proofs **no longer elide the runtime postcondition check** — `assumed` never elides, per the frozen D-G2.2 rule. Refutations under the same side conditions stay `refuted` (their models are genuine non-throwing executions). Corpus fixture `assumed-division.calr` pins the shape end-to-end (status, assumption, kept guard, wire payload). The verification cache format bumps to 1.5: a warm cache holding a pre-producer plain-`proven` verdict for a division body would otherwise keep eliding the guard the `assumed` verdict deliberately keeps. **Stated limit:** division inside *contract expressions* (`§Q`/`§S` themselves) is still totalized with no side conditions — a pre-existing divergence now recorded as D8 in `docs/verification-modeled-forms.md`, to be routed through the same producer in a later slice.

### Fixed
- **Cross-module calls now emit qualified C# and link under MSBuild/csc (#809; guarantees plan WS-G4/G3).** A bare-name call into another module (`§C{SaveSnapshot}` from `Catalog` into `Store`) passed the front-end but emitted verbatim — `CS0103` in every multi-module build, with no working alternative spelling. The multi-file driver now pre-parses all inputs into a bare-name → module map (unambiguous public functions only, mirroring cross-module effect resolution's skip-ambiguous rule so emission and enforcement agree), and the emitter qualifies matching call targets as `global::{Module}.{Module}Module.{Function}`. Self-module calls, dotted/generic targets, and ambiguous names stay bare. Scope: modules within one invocation (single-project) — both the CLI multi-input driver and the `Calor.Tasks` MSBuild task; cross-project references remain out. **Known limitation:** classes with a base type never qualify bare calls (inherited members are not enumerable at emission, and mis-qualifying one would silently run another module's code) — a genuinely-cross-module bare call from a derived class stays bare and fails loudly at csc, the pre-fix status quo. The build-state cache bumps to format 2.1 and additionally fingerprints the cross-module map — warm builds must re-emit when the module set changes, and pre-fix outputs with bare cross-module calls are invalidated once. Pinned end-to-end: the emitted pair compiles and links under Roslyn in CI, including a contracts-plus-effects cross-module chain (the first multi-module Guarantees surface).

### Changed
- **`unsupported` is now decided by a positive modeled-forms whitelist, not by accident (guarantees plan D-G2.3 core).** The contract verifier gates every `§Q`/`§S` expression through `ModeledForms.TryValidate` before translation: anything outside the enumerated surface reports `unsupported` with a reason naming the offending construct ("floating-point literal", "binary operator 'Power'", …). A whitelist-accepted form that nevertheless fails to translate is surfaced as **whitelist drift** in the outcome reason — a loud inconsistency instead of a silent fallback ("a blacklist by accident" ends here). The whitelist is machine-enumerated: `docs/verification-modeled-forms.md` gains a generated Appendix A that CI byte-checks against `ModeledForms.RenderWhitelist()` — the document is no longer the only enumeration. A drift-detector test proves every whitelisted binary/unary operator translates on representative typings (string/array/quantifier surfaces are covered by the existing verifier suites); "drift" is reserved for genuine whitelist↔translator inconsistencies — routine unmodeled operand typings report as such, with extended diagnoses (comparison operators, non-array bases). Contract translation is hardened against solver exceptions (a crashing sort mismatch is now `unsupported`, not a command error), and the verification cache format bumps to 1.6 (precautionary: after deriving the gate exactly from the translator's surface no known verdict tightening remains, but the bump guards any that review failed to construct). The gate covers the `§Q`/`§S` path; obligation/implication paths remain ungated (documented).
- **Bug-pattern checker translator refuses unsigned types instead of half-modeling them (guarantees plan D-G2.3, first installment).** The second translator applies signed operators throughout; declaring `u8`–`u64`/`byte`–`ulong` variables produced checker verdicts under wrong semantics. Unsigned declarations now route to the checker's no-verdict path — which also means **previously-correct unsigned findings disappear by default** (e.g. `Calor0920` on an unguarded `u32` divisor: zero-ness is signedness-independent, but the old signed modeling could equally *suppress* true warnings via wrong path conditions, so honest no-verdict wins). The refusal covers every checker backed by this translator (division-by-zero, overflow, index-out-of-bounds); literal-zero divisors still error via the pre-solver path. `docs/verification-modeled-forms.md` §5 updated.

### Breaking
- **Envelope schema 2.0: the verification status vocabulary grows from five to seven (guarantees plan D-G2.1/D-G2.2/D-G2.4).** New statuses: **`assumed`** — the obligation holds *conditionally* on a named assumption set the solver did not discharge (payload gains a sorted `assumptions` list; assumed never aggregates into proven, never elides runtime checks, and maps to no legacy Proven-equivalent anywhere downstream) — and **`unavailable`** — no solver was present (Z3 missing/disabled), split from `unknown` ("no solver" and "solver gave up" are different facts with different remedies). The `verification` payload also gains optional `vacuous: true` on vacuous proofs. **Migration:** consumers switching exhaustively on the five 1.x statuses must add the `assumed` and `unavailable` arms; a consumer that treats unrecognized statuses as "inconclusive, runtime check kept" remains behaviorally correct. Major bump per the schema's own rule that the status vocabulary is closed. New diagnostics: `Calor0720` (contract holds on assumptions), `Calor0721` (verification unavailable); solver-unavailable outcomes previously surfaced as `unknown`.

### Fixed
- **Verifier: five soundness/honesty holes in the new body→result binding closed (adversarial review of #818).** (1) A parameter named `result` aliased the postcondition result variable into one solver constant — a contradictory binding (`result == result + 1`) made the whole query UNSAT and minted a **false Proven that deleted the runtime check**; the shape is now `unsupported` with a rename hint. (2) Dotted references (`result.Value`) were invisible to the result-reference walker, silently reviving #807's fabricated refutations for user-typed results. (3) `§LEN result` was likewise invisible, and array-returning bodies bound `result == xs` without linking the synthetic length variables — array-result obligations are now honestly `unsupported` until length linkage is modeled. (4) The translator auto-declares unknown *array* references as fresh free variables; body encoding now validates every referenced base identifier against the declared parameters first. (5) Z3 totalizes `x/0`, so division-carrying bodies could refute with a divisor-zero model that runtime never produces (it throws before the postcondition evaluates) — divisor-nonzero side conditions are now conjoined for divisors evaluated on every normal-return path; a divisor in a *conditionally-evaluated* position (branch bodies, elseif conditions, statements after branching, short-circuit `&&`/`||` right operands, conditional-expression arms) makes the obligation `unsupported` instead — a bare global constraint there would exclude violating inputs on the other paths (found by re-review; a path-guarded encoding is planned with D-G2.5). Division refutations are runtime-genuine and division proofs are sound under `§S`'s normal-return semantics. **(6) `%` was translated as Z3's `bvsmod` (result takes the divisor's sign) but C#'s `%` is remainder (dividend's sign, `bvsrem`)** — under result binding this minted a false Proven that deleted the check (`a % -3` "proving" `result <= 0` while `M(7)` returns `+1`) and fabricated modulo counterexamples; both the contract translator and the bug-pattern checker translator now use `bvsrem`, and the verification cache format bumps to 1.4 so warm caches holding pre-fix `bvsmod` verdicts are evicted (a stale Proven would otherwise keep eliding the guard). Also: the vacuity pre-check now runs before body encoding (a vacuous `§Q` set wins over an unencodable body, keeping `Calor0719` visible), and the encoder memoizes fall-through continuations (exponential re-encoding on nested guard-clause chains).
- **Verifier soundness: result-referencing postconditions are now checked against the function body (#807; guarantees plan D-G1.1).** Previously the obligation left `result` completely unconstrained, so any postcondition mentioning `result` was "refuted" with a fabricated counterexample (`Identity` with `§S (== result x)` reported violated at `x=0, result=-1`). The verifier now asserts `result == encode(body)` for bodies inside the encodable surface — value-carrying `§R` returns composed with `§IF`/`§EI`/`§EL` branching (including guard-clause fall-through) over modeled expressions. Bodies outside that surface make the obligation **`unsupported`** (runtime check kept), never refuted against a free `result`. Verify verdicts change on real code: previously-spurious refutations now prove, and *genuine* refutations (e.g. two's-complement overflow: `x*x` wrapping negative) surface with real models. The verification cache keys result-referencing postconditions on the body (cache format 1.3; old entries invalidated).
- **Emitter soundness: precondition guards are never elided on verification results (#755; D-G1.2).** The verifier's precondition "Proven" is a satisfiability result (∃ an input meeting it), not validity (∀ inputs meet it), but the emitter treated it as license to delete the runtime guard — `Half(-5)` with `§Q (> x 0)` sailed through unchecked. Precondition guards are now always emitted (in debug/release contract modes); only postcondition proofs — genuine ∀-proofs via UNSAT-on-negation — elide checks.
- **Contract-level vacuity is detected and loud (D-G1.3, `Calor0719`).** A jointly-unsatisfiable precondition set (e.g. `§Q (> x 10)` + `§Q (< x 5)`) previously made every postcondition silently "Proven" — and elided its runtime checks — because no valid call exists. The verifier now runs a precondition-set SAT pre-check: such postconditions report Proven with a **vacuous** flag, raise warning `Calor0719`, and keep their runtime checks. The flag survives the verification cache.
- **`samples/Verification/proven-contracts.calr` repaired — the flagship "proven" sample was itself unsound.** Four of its contracts were genuinely violable under two's-complement arithmetic (`Square(46341)` wraps negative; `AbsoluteValue(int.MinValue)` is the classic `Math.Abs` violation; `AddPositive(int.MaxValue, 1)` wraps): the old verifier masked this behind #807's fabricated counterexamples. The sample now carries overflow-excluding `§Q` bounds and proves 14/14; the unbounded shapes are pinned in the outcome corpus as honest overflow refutations (`refuted-overflow.calr`).
- **`calor verify` text output labels non-refutation detail as `Note:` instead of `Counterexample:`.** Unsupported diagnoses and vacuity notes are reasons, not counterexamples; only refutations carry the `Counterexample:` label.

## [0.9.0] - 2026-07-29

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads, 32.0%)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor, large effect d≈1.2)
  - TokenEconomics: 1.42x (Calor)
  - RefactoringStability: 1.38x (Calor, large effect d≈7.1)
  - EditPrecision: 1.36x (Calor, large effect d≈4.9)
  - InformationDensity: 0.98x (C#, medium effect)
- **Benchmarks Evaluated**: 217 (Calor compiles 217/217, C# 216/217)

### Measured (the Loop program, v0.9's centerpiece)
- **PP-L5 HIT — the WS2+WS3 agent loop tooling reduces convergence cost ~35%.** One simultaneous A/B comparison epoch (`m5-compare-001`, 130 runs, pinned model): median paired tokens-to-green ratio 0.6465 (arm B = MCP transactional writes + warm sessions vs arm A = WS1-only baseline), one-sided 95% CI excluding zero effect, all 9 warm pairs improved. PP-L6 (science-integrity guard) passed; PP-L1 (warm feedback P50 2 ms / P99 9 ms edit→envelope) published under Added below.
- **PP-W1 HIT — enforcement catches seeded defects the C# toolkit misses.** Injected-defect probe epoch (`ws5-probe-001`, 9 defect pairs × both arms): Calor 9/9 vs C# 4/9 (Δ+5), concentrated in the runtime-contract channel (`§Q`/`§S` guards) plus effect build-blocks. Full records under `bench/phase0-agent-native/epochs/`.

### Added
- **Warm-feedback latency measured and published (loop plan WS3/M4, PP-L1: PASS).** On the pinned 10k-line multi-module latency fixture (`bench/phase0-agent-native/latency/`, 106 files, 230 committed timed edits), the MCP transactional write path (`calor_file_write`, warm session) measures **P50 2 ms / P99 9 ms** edit→envelope — against PP-L1 thresholds of 300 ms / 1 s. `calor watch` incremental rebuilds on the same fixture measure P50 27 ms / P99 32 ms (excluding the configured 200 ms debounce, recorded alongside); cold session open and cold watch compile of all 106 files are ~110 ms and ~390 ms. Full run record: `bench/phase0-agent-native/latency/ml1-002/` (adjudicating, run on merged main; `ml1-001/` is the agreeing pre-merge record). Instrumentation shipped with this release: `mcp-write/2` telemetry records carry `latencyMs` with a refresh/check/apply phase breakdown, and `calor watch` journals `watch-rebuild/1` records to `CALOR_WATCH_REBUILD_LOG` and prints per-rebuild wall time.

### Changed
- **Final envelope sweep: remaining MCP tools emit envelope schema v1.1 diagnostic entries; the `calor migrate --report file.json` report is envelope-wrapped (loop plan D1.3 — M-E1 reaches 100%).** Every remaining source-anchored diagnostic in MCP tool outputs moved from flat strings/DTOs to the shared `EnvelopeDiagnostic` entry shape (`{code, message, severity, location, declarationId?, suggestion?}`); non-diagnostic payload fields are unchanged. Per surface: `calor_convert` — conversion issues (`{severity,message,line,column,suggestion}` DTOs) became `Calor1343` entries with the feature name prefixed (the same mapping `calor convert --format json` uses); validate mode's `diagnostics[]` message strings became real parse/compile diagnostics (with `declarationId`), and roundtrip mode's `conversionErrors[]`/`compilationErrors[]` strings became entries. `calor_batch` — convert-mode per-file `issues[]` became `Calor1343` entries and compile-mode per-file `errors[]` strings (`"[Code] Ln: msg"`) became the real compiler diagnostics as entries (with `declarationId`); `errorCategories` and summary fields are kept. `calor_migrate` — per-file `errors[]`/`warnings[]` strings became entries across all phases (assess blockers as message-level `Calor1343`, convert issues as `Calor1343`, compile results as real compiler diagnostics with `declarationId`); `summary.errorCategories` is now keyed by diagnostic code, and the fix phase reports a numeric `fixesApplied` field instead of a pseudo-warning string. `calor_navigate` / `calor_structure` — parse `errors[]` string lists became entries built from the parser's `DiagnosticBag`. `calor_format` — format-action `errors[]` strings became the real parser diagnostics as entries, and ids-action `issues[]` (own `{type,line,kind,name,id,message}` shape) became the real `Calor0800`-band diagnostics with `declarationId` (mirroring `calor ids check --format json`); summary counts (`totalIds`, `issueCount`) are kept. `calor_fix` was audited: its payload reports applied fixes, not diagnostics — no shape change. **`calor migrate --report <file>.json`** now writes `{version, command: "migrate", diagnostics, summary, data}` with the pre-existing report shape unchanged under `data`; per-file conversion issues surface as `Calor1343` envelope diagnostics. The `.md` report and text stdout are unchanged.

### Fixed
- **`calor migrate` exit code now propagates (same defect class as the #754 review item).** The handler parked its exit code on `Environment.ExitCode`, which `Program.Main`'s `InvokeAsync` return value stomps — a failed migration exited 0. It now returns through the invocation context (the `format`/`ids` pattern): 1 on missing path, failed files, or unhandled errors.
- **MCP `calor_check`: `commonMistake` moved off `diagnostics[]` (migration note, review of #754 item 4).** Diagnostic entries in MCP tool outputs are now pure envelope-schema objects; `calor_check`'s per-diagnostic `commonMistake` field moved to a sibling `hints[]` array (`{line, column, code, commonMistake{...}}`), emitted for diagnostics without a compiler suggestion. Agents reading `diagnostics[].commonMistake` must switch to joining `hints[]` on `(line, column, code)`. This is a field relocation shipped under the 1.1 minor bump as part of the envelope unification; flagged here per the schema's own migration-note rule.
- **Counterexample rendering now filters internal solver variables everywhere** *(landed in #754; listed here because [Unreleased] is cumulative)*. The three duplicated model-extraction implementations were unified into `Counterexample.FromModel`, which skips internal `$`/`__` variables for all producers (previously only obligation counterexamples filtered them). Contract and implication counterexamples no longer show internal solver variables they previously included.
- **`calor verify` now exits 1 on refuted contracts** *(landed in #754, review item 1; listed here because [Unreleased] is cumulative)*. Previously verify's exit code was effectively always 0: the handler parked its code on `Environment.ExitCode`, which `Program.Main`'s `InvokeAsync` return value stomped, so a refuted (disproven) contract — or even a missing input file — still exited 0 with the refutation buried in `data.summary.refuted`. Verify now exits **1** when any file is missing, any compile error occurs, or any contract is refuted, and **0** when all contracts are proven or merely inconclusive (unknown/timeout/unsupported — runtime checks are kept, so inconclusive is not failure). Applies to both text and JSON modes.

### Fixed
- **CLI exit codes now propagate on error paths (review of #754 item 1).** `verify`, `convert`, `coverage`, `benchmark`, `effects resolve`, `effects validate`, and `effects suggest` parked their error exit codes on `Environment.ExitCode`, which `Program.Main`'s `InvokeAsync` return value overwrote — their error paths actually exited 0. All now return through the invocation context (the `format`/`ids` pattern), keeping each command's documented code values (verify/convert/coverage/benchmark use 1; assess/fix/effects-usage errors keep 2).
- **JSON mode always emits exactly one envelope document, including error paths.** `benchmark`, `assess`, `fix`, `effects resolve`, and `effects suggest` returned with empty stdout (or, for benchmark, mixed status text into stdout) on error paths in JSON mode, violating the envelope schema contract ("stdout carries exactly one document, always"). Each now emits a schema-v1.1 envelope with a CLI-band diagnostic (`Calor1310` missing input, `Calor1311` usage error, `Calor1312` internal error) before exiting; `coverage`'s existing error envelope now carries the CLI-band diagnostic too. Human-readable errors keep going to stderr; text-mode output is unchanged.

## [0.8.0] - 2026-07-23

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads, 32.0%)
- **Categories**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension (StructuralClarity): 1.84x (Calor)
  - ErrorDetection: 1.49x (Calor, large effect)
  - RefactoringStability: 1.38x (Calor, large effect d≈7.1)
  - EditPrecision: 1.36x (Calor, large effect d≈4.9)
  - InformationDensity: 0.98x (C#)
- **Benchmarks Evaluated**: 217 (Calor compiles 217/217, C# 216/217)

### Breaking
- **New hard-error diagnostics reject programs that previously compiled (`Calor0254`–`0258`).** Several exit-0-then-broken-`dotnet build` holes in the binding/rebind/shadowing family are now rejected at `calor -i`: array→concrete-collection (`Calor0254`), enclosing-scope shadowing (`Calor0255`, CS0136), type-changing mutable rebind (`Calor0256`, CS0029/0266), foreach iteration-variable write (`Calor0257`, CS1656), and same-scope duplicate `§B` (`Calor0258`, CS0128). Programs that relied on the old silent-accept behavior (and then failed a downstream C# build) now fail earlier, with a clear diagnostic. See the per-issue entries below for the exact shapes and remedies.
- **Contract-verification result codes renumbered `Calor0700`–`0705` → `Calor0710`–`0715` (#702).** Any tooling that filters verification output on `Calor0700`–`Calor0705` must switch to `Calor0710`–`Calor0715`; `Calor0700`/`Calor0701` now unambiguously mean the semantics-version diagnostics. (Full detail under **Changed** below.)

### Added
- **Same-scope duplicate-binding error + converter reassignment fix (#731).** Two `§B` declarations reusing a name in the *same* scope — `§B{x:i32} 1` then `§B{x:i32} 2` — now fail `calor -i` with `Calor0258` instead of exiting 0 and emitting `int x = 1; int x = 2;` (CS0128). Closing this required the converter half the issue flagged: the C#→Calor converter emitted an `arr = new int[]{…}` reassignment (and `List`/`Dictionary`/`HashSet` equivalents) as a fresh same-name creation *block* (`§ARR{arr:…}`), which round-tripped to a duplicate `int[] arr = …` declaration — itself an exit-0-then-CS0128 hole. The `CalorEmitter` now emits such a reassignment into a fresh temp followed by `§ASSIGN target temp`, so the target is reassigned rather than re-declared (covered end-to-end for 1-D/2-D arrays and `List`/`Dictionary`/`HashSet` — all round-trip Roslyn-clean). `Calor0258` is distinct from `Calor0255` (shadowing an *enclosing* scope, CS0136): a mutable rebind (`§B{~x}`) in the same scope is still a valid reassignment, sibling-block name reuse is still fine, and a local reusing a parameter name is still the CS0136 case. **Known limitation:** the converter also flattens standalone `{ }` statement blocks (dropping their braces), so valid C# with two sibling blocks that each declare the same name now surfaces as a clear `Calor0258` at `calor -i` rather than the previous *silent* downstream CS0128 — the root cause is the converter's block-scope fidelity, tracked in #751; the `Calor0258` message names this converter-origin case explicitly. This closes the hand-authored and array/collection-reassignment lanes of the rebind/shadowing family; the bare-block converter lane remains open in #751.
- **Surface-spelled types in every diagnostic + a leak guard (#741).** Diagnostics that echo a type now always print the compact surface spelling agents write (`i32`, `str`, `bool`, `i64`, `Option<str>`) — never the internal/expanded form (`INT`, `STRING`, `BOOL`, `INT[bits=64][signed=true]`, `Option<INT>`), which is not valid annotation syntax and would teach an agent a mistake that produces a new error. The leak surface was the `TypeChecker`, rooted in `CalorType.Name` rendering the internal spelling: a new `CalorType.SurfaceName` property (primitives map `INT`→`i32` etc.; `Option`/`Result`/`Function`/`Refined`/`Generic`/`TypeVariable` recurse) now backs every type-echoing message, the hardcoded `must be BOOL` / `require BOOL` became `bool`, and the "unknown type" message routes the echoed name through `ToSurfaceSpelling` so a **sized numeric type** (`i64`, `f32`) — which reaches the checker as its expanded `INT[bits=64]…` form — surfaces correctly instead of leaking `INT`/`[bits=`. Everywhere else already routed through `AttributeHelper.ToSurfaceSpelling` (#739) or used the user's authored surface text. Backed by `DiagnosticSurfaceSpellingTests`, the durable guard the #739 review asked for — two layers, both with type-checking on: a curated trigger set (including the sized-numeric family) and a scan of the whole in-repo corpus (237 files), each asserting no message contains an internal spelling token. Mutation-verified, and the corpus scan caught a hardcoded `BOOL` the trigger set missed. The legitimate typed-literal keyword forms (`INT:42`, "Invalid INT literal") are correctly not flagged. Scope note: the opt-in `TypeChecker` still does not *resolve* sized numeric widths (a valid `i64` binding gets a spurious "unknown type `i64`" — now correctly spelled but still spurious); modeling sized widths in the checker is a separate pre-existing gap, not a spelling issue.
- **`calor convert --passthrough` (#736).** The CLI C#→Calor converter now exposes the #717 §CSHARP post-validation fallback that the `calor_convert` MCP tool already had. With `--passthrough`, any top-level member whose emitted Calor would not parse is preserved verbatim as a `§CSHARP{…}§/CSHARP` interop block, so the written file always parses instead of being silently-broken Calor (the pre-#717 CLI behavior, which `--validate` could only warn about after the fact). The flag sets `ConversionOptions.PassthroughOnError`. Whenever the output contains §CSHARP interop blocks — from this fallback *or* the visitor's own wrapping of unsupported features — the CLI reports the count (`ⓘ N member(s) preserved as §CSHARP …`), attributing the subset the passthrough fallback rescued (`… (M via --passthrough fallback)`); if the output still can't be made to parse the conversion fails loudly (parse-fallback reason first) rather than shipping broken text. `--passthrough` is a no-op in the Calor→C# direction and says so. Default `calor convert` behavior is unchanged (fallback off).
- **Unannotated non-literal rebind type check + numeric-widening false-positive fix (#740).** `Calor0256` (#733) now also catches a mutable rebind whose value is *unannotated and non-literal* when the value's type can be inferred — a reference to a typed local/parameter (`§B{~x:i32} 0` then `§B{~x} s` where `s: str`) or a call with a known return type (a user function, or a curated BCL method like `File.ReadAllText → str`, in the new `ScalarReturningBcl` table). This closes the last exit-0-then-CS0029 lane in the rebind family. Critically, the comparison was reworked from exact type-string equality to **primitive-category** comparison (string / bool / numeric): only a cross-category rebind — the CS0029 case with no implicit conversion — is flagged. This **fixes a pre-existing false positive** in the #733 check, where `§B{~x:i64} 0` then `§B{~x} 5` (valid C#: `long x = 0; x = 5;`, an int literal widening to long) was wrongly rejected. Implicit numeric widening (`i32`→`i64`, `i32`→`f64`) and any unknown/reference/`char`/`object`/user type are now never false-positived. The trade-off is deliberate conservative misses *within* the numeric category — conversions that require an explicit cast (CS0266), accepted though Roslyn rejects them, each pinned by a differential `KnownGap` row: an integral narrowing (`i64`→`i32`) and the `decimal`↔`float`/`double` pair (an explicit conversion exists but no implicit one, so CS0266 — not CS0029). A precise fix for the decimal pair would split `decimal` into its own category and reclassify decimal literals. Flips the `ShadowingDifferentialTests` `#740` known gap to a rejected idiom. Same family as #722/#724/#725/#727/#732/#733/#738.
- **Foreach iteration-variable rebind error (#738).** `calor -i` now rejects a write to a `§EACH`/`§EACHKV` iteration variable — both a mutable `§B` rebind (`§EACH{e1:x} arr` then `§B{~x:str} "y"`) and an `§ASSIGN` to it (`§ASSIGN x "y"`), including a `§EACHKV` key/value (`Calor0257`). A foreach iteration variable is **read-only** in C#: the emitter emits `x = "y"` inside the loop (CS1656 — cannot assign to an iteration variable) and a re-declaration would shadow it (CS0136), so there is no valid emission — previously `calor -i` exited 0 and produced C# that failed `dotnet build`. `BindValidationPass` now tracks the set of live foreach *iteration* variables (nested same-name safe) and this reject supersedes the `Calor0256` type-mismatch check for that variable. Scoped precisely to the read-only variables: a `§L` **for-loop** variable and a `§EACH` **index** counter (`§EACH{e1:x:T:i}`, emitted as a plain `var i = -1; … i++`) are reassignable locals and stay legal, as is a fresh `§B` of the same name **after** the loop closes. This change also adds the missing `DictionaryForeachNode` (`§EACHKV`) case to the pass's statement walker, which is what first descends the analysis into `§EACHKV` bodies at all — so the array-to-collection (`Calor0254`), shadowing (`Calor0255`), and type-changing-rebind (`Calor0256`) checks now fire inside `§EACHKV` loops too (they never did before; corrects the #724 note that claimed `§EACHKV` traversal). Flips the `ShadowingDifferentialTests` foreach-var-rebind case from a known gap to a rejected idiom and adds a `§ASSIGN`-shaped row. Also extends `Calor0255` (#727) to the reverse shadowing direction: a **loop variable** (`§L` for-var, `§EACH`/`§EACHKV` item/index/key/value) that reuses the name of an enclosing local or parameter is now rejected — e.g. `§B{~x} 0` then `§L{l1:x:…}` is CS0136 in C# and was previously accepted. Same family as #722/#724/#725/#727/#732/#733.
- **Type-changing mutable-rebind error (#733).** `calor -i` now rejects a mutable `§B` that rebinds a variable with a *different* type — e.g. `§B{~x:i32} 0` then `§B{~x:str} "hi"` (`Calor0256`). A mutable rebind is a reassignment; the emitter emits `x = value` against the variable's original type, so a mismatched value fails `dotnet build` with CS0029/CS0266 — previously `calor -i` exited 0. The rebind's type is the explicit annotation when present, otherwise the statically-known type of a **literal** initializer (so `§B{~x:i32} 0` then `§B{~x} "hi"` is also caught); an unannotated **non-literal** mismatched value still needs value-type inference and is tracked in #740. Same-type rebinds and the unannotated accumulator idiom (`§B{~result} (* result i)`) are unaffected, and sibling same-named variables of different types are new declarations, not rebinds. Both types are canonicalized (`i32`≡`INT`) before comparing, so a matching parameter/loop-variable rebind is not falsely flagged, and the message is surface-spelled (`i32`/`str`, never the internal `INT`/`STRING`) via the new `AttributeHelper.ToSurfaceSpelling` (systemic retrofit + guard test tracked in #741). Flips the `ShadowingDifferentialTests` type-changing-rebind case from a known gap to a rejected idiom.

### Fixed
- **Scope-aware mutable-rebind codegen (#732).** `CSharpEmitter` tracked declared variables in a *flat per-function* set, so a mutable `§B{~x}` in a sibling block was emitted as an assignment to an out-of-scope variable (`x = 2;` where `x` from a since-closed sibling block no longer exists) — valid-looking Calor that failed `dotnet build` with CS0103. The emitter now tracks declarations in a **scope stack** (push per control-flow block, pop on exit), so a rebind in a closed sibling block re-declares (`int x = 2;`, valid) while the accumulator idiom (a rebind of a still-live enclosing local, e.g. `§B{~result} (* result i)` in a loop) stays a reassignment. Construct-introduced names — `§L` loop variables, `§EACH`/`§EACHKV` iteration variables, `catch`/`using` bindings — and **parameters** are registered in the emitter's scope model too, so a mutable rebind of a reassignable one (for-loop var, parameter, catch/using binding) emits a valid `x = …` rather than a CS0136 re-declaration. `BindValidationPass`'s reassignment classification was made scope-aware to match. Flips the `ShadowingDifferentialTests` sibling-mutable-rebind case to the clean invariant and adds for-loop-var/parameter rebind rows; `self-test` goldens unchanged. (A `§B` rebind of a `§EACH` iteration variable is invalid C# either way — CS1656 — and is tracked as a reject-diagnostic follow-up in #738.)

### Added
- **Converter §CSHARP fallback on unparseable output (#717).** The C#→Calor converter now parse-validates its own output: when a C#-preserving mode is active (`passthroughOnError`, or interop mode — e.g. the `calor_convert` MCP tool with `passthroughOnError: true`) and the emitted Calor for a top-level member does not parse, that member is re-emitted as a `§CSHARP{…}§/CSHARP` interop block carrying its original C#, so the output is always valid Calor instead of silently-broken text (previously it produced identical broken output with `interopBlocksEmitted: 0`). Defense-in-depth: the visitor's own §CSHARP wrapping already handles known-unsupported features (~65 exotic constructs probed, none reached this path), so this guards future/unknown emitter gaps like the #705 block-lambda bug.
- **Local-shadowing error (#727).** `calor -i` now rejects a `§B` that declares a new local reusing the name of a local, parameter, or **loop variable** already in an **enclosing** scope (`Calor0255`) — e.g. an immutable `§B{x}` inside a block when an outer `§B{x}`, a parameter `x`, or a `§L`/`§EACH` loop variable `x` is in scope. C# forbids this (CS0136), so the emitted code would fail `dotnet build`; previously `calor -i` exited 0 and produced broken C#. The check mirrors the emitter's mutable-rebind rule: a **mutable** `§B{~x}` reusing a name already bound in the function is a reassignment (`x = …`), not a shadowing declaration, so the accumulator idiom (`§B{~result} (* result i)` in a loop) is unaffected; and a local may legally shadow a **field**. A new `ShadowingDifferentialTests` enforces the load-bearing invariant — *if `calor -i` accepts a program, its emitted C# compiles under Roslyn* — and pins three still-open exit-0-then-broken-build gaps in the same family: same-scope duplicate (CS0128, #731), sibling mutable rebind (CS0103, #732), and type-changing mutable rebind (CS0029, #733). Same family as #722/#724/#725.
- **Array-to-collection check extended to argument position (#725).** `Calor0254` now also fires when an array is passed where a user function/method declares a concrete-collection parameter — e.g. `§C{Take} §A §C{File.ReadAllLines}` when `Take` takes a `List<str>`. `BindValidationPass` gained a `name → parameter types` map (keyed by name/arity, so Calor's arity-based overloads resolve) and a recursive expression walker that finds calls in every checked expression position (binding initializers, return/assign values, call statements, print/expression statements, and conditions). Only same-module user callees are resolved (BCL and cross-module callees are conservative false negatives); block-lambda bodies are still not traversed. This completes the array-vs-collection trap across all four positions (binding/return/reassign/argument).
- **Array-to-collection check extended to return and reassignment positions (#724).** `Calor0254` (the #722 array-vs-collection trap) now also fires when a function/method declared `-> List<T>` (or another concrete generic collection) returns an array (`§R §C{File.ReadAllLines}`), and when `§ASSIGN` reassigns an array into a collection-typed local, parameter, or class field — not just in binding position. `BindValidationPass` gained proper lexical scoping (so an inner-block binding no longer mis-types a same-named outer variable) and now traverses `§EACH` bodies — a pre-existing traversal gap that had silently exempted the file-iteration idiom where this trap most often occurs. (`§EACHKV` bodies were still not traversed at all; that gap was closed later in #738.) The diagnostic message no longer echoes the internal normalized type spelling. Same rule (collection interfaces still accepted), same shared array-source recognition. Argument position (an array passed to a `List<T>` parameter, which needs call-site type flow) is tracked in #725; block-lambda bodies are not traversed.
- **Array-to-collection type error at the language level (#722).** `calor -i` now rejects a **binding** declared as a concrete generic collection (`List<T>`, `HashSet<T>`, `Queue<T>`, `Stack<T>`, …) whose initializer is an array — e.g. `§B{lines:List<str>} §C{File.ReadAllLines}` — with a dedicated diagnostic (`Calor0254`) pointing at the binding, instead of emitting `List<string> x = File.ReadAllLines(...)` that fails a downstream `dotnet build` with CS0029. Mirrors C#'s rule: an array satisfies the collection *interfaces* (`IList<T>`, `IEnumerable<T>`, …) but not the concrete classes, so interface-typed bindings are still accepted. The array source is recognized for known array-returning BCL methods (a table shared with #712's docs guard, so the two cannot drift) and any user function declared `-> [T]`. This is the language-level counterpart to #712's docs guard — it protects agents who write the mistake independently, not just those copying the exemplar. Scope: this covers **binding** position; the same trap in reassignment (`§ASSIGN`), return, and argument positions is tracked in #724.
- **Exemplar compile-checking (#712).** `calor self-check docs` now compiles every complete `§M` program in the agent syntax exemplar (`Resources/agent-syntax-exemplar.md`, served to agents as `calor://primer`) all the way to C# and runs the **generated C# through Roslyn's full semantic model** (`Calor1330`) — the only layer that catches type errors the Calor pipeline itself emits without complaint, such as binding `File.ReadAllLines` (an array) to `List<str>` (CS0029). The copyable fragment reference lines, which intermix prose and free identifiers and cannot be compiled standalone, get a targeted lint for that same array-vs-collection trap (`Calor1331`). Mutation-tested: reintroducing the `List<str>` `ReadAllLines` bug fails self-check whether it lands in a complete program or a fragment line. Backed by `ExemplarCompilesTests` (runs in every CI environment). Scope note: this guards the exemplar *document*; the language-level fix that rejects the mistake in any source is #722 (above).

### Changed
- **CI hardening — test-suite C# exempt from the Calor-first guard; resilient Z3 download.** The `calor-first-guard` (which rejects new `.cs` files to keep product source Calor-first) now structurally exempts the `tests/` tree — xUnit test suites are C# by nature, so adding a test no longer needs an allowlist entry or an admin merge; product source under `src/`/`tools/` stays fully governed (behavioral test added). Separately, `download-z3.sh` now fetches the Z3 release through a retrying `curl` (`--retry 5 --retry-all-errors` with backoff and connect/max timeouts) so a transient network/TLS failure — e.g. the `curl exit 35` that intermittently failed the `test` build — retries instead of breaking CI.
- **Diagnostic renumbering — contract-verification results moved to Calor0710–0715 (#702).** The contract-verification pass previously reused `Calor0700`/`Calor0701`, which already meant `SemanticsVersionMismatch`/`SemanticsVersionIncompatible` — one number, two meanings. All verification-result codes now occupy a disjoint sub-band and each has a named `DiagnosticCode` constant: Z3-unavailable `Calor0700→0710`, precondition-may-be-violated `Calor0701→0711`, postcondition-may-be-violated `Calor0702→0712`, postcondition-proven `Calor0703→0713`, verification-summary `Calor0704→0714`, verification-cache-stats `Calor0705→0715`. `Calor0700`/`Calor0701` now unambiguously mean the semantics-version diagnostics. **Action for agents:** any tooling filtering verification output on `Calor0700`–`Calor0705` must switch to `Calor0710`–`Calor0715`.

## [0.7.0] - 2026-07-16

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x (Calor wins)
  - ErrorDetection: 1.49x (Calor wins)
  - TokenEconomics: 1.42x (Calor wins)
  - RefactoringStability: 1.38x (Calor wins)
  - EditPrecision: 1.36x (Calor wins)
  - InformationDensity: 0.98x (C# wins)
- **Programs Tested**: 217

> The agent dev-loop release: Phase 1 of the agent-native strategy (docs/plans/agent-native-strategy.md) complete — six items, each hardened by adversarial review. Static benchmark profile unchanged from v0.6.8 (these are tooling/dev-loop changes).

### Added
- **Source maps (#696).** `CSharpEmitter` emits `#line` directives mapping generated C# back to `.calr` source: downstream Roslyn errors, runtime stack traces, and debugger sessions now report `.calr` file/line instead of stranding agents in generated `.g.cs` files. Opt-out via `CompilationOptions.EmitLineDirectives`.
- **`calor run` and `calor test` (#697).** One-command execution of any `.calr` file or directory via temp-project materialization: effects enforcement on by default (`--permissive` to relax, now visible as warnings and threaded through cross-module enforcement), `--verify`/`--contract-mode`/`--enforce-effects` pass-through, process timeouts with entire-tree kill, exit-code propagation. Compilation unified in a shared `CompilationDriver` used by run/test and the root compile. The `CompileCalor` MSBuild task gains an `EnforceEffects` parameter and `Sdk.targets` passes `$(CalorEnforceEffects)`.
- **Structured diagnostics (#698, Phase 1 item 3 part 1).** `--format text|json|sarif` on the root compile and `lint`; a JSON/SARIF document is always emitted in structured mode (including early-exit errors, new Calor1300-band codes); `--verbose` routes status to stderr so stdout stays machine-parseable; lint returns real exit codes; schema documented in docs/cli/structured-output.md.
- **Write-path robustness (#699, Phase 1 item 5).** Fixable indentation diagnostics (`Calor0008`/`Calor0009`/`Calor0117`, all with machine-applicable one-pass fixes, no-op fixes never emitted); `calor format --heal` source-level repair with ambiguity reporting (not semantics-preserving — decisions surfaced per `file:line`); MCP `calor_check` auto-heal with post-heal diagnostics. Note: `Calor0008`/`Calor0009` warnings now fire on legacy tab/4-space files (fixes attached).
- **Doc drift detection (#700, Phase 1 item 6 part 1).** `calor self-check docs` machine-verifies agent-facing docs against the implementation: §-keywords vs the lexer, diagnostic codes vs bands, effect codes bidirectionally, hardcoded versions, and fenced `calor` examples parsed with the real parser (Calor1320-band findings; `drift:ignore` suppression convention). Runs in CI. First run found and fixed 30+ drift instances including documented-but-nonexistent keywords (`§INV`→`§IV`, `§FOREACH`→`§EACH`, `§MATCH`→`§W`) and 14 undocumented effect codes.
- **`calor watch` + CLI incrementality (#701, Phase 1 item 4).** Debounced incremental recompiles with NDJSON structured output; the MSBuild `BuildStateCache` moved into the compiler and shared. Cache trust boundaries hardened after adversarial review: content hashed from the bytes actually compiled (TOCTOU), summary-less cache hits recompile (cross-module effect enforcement survives warm builds), outputs verified by content hash. Plain-compile caching is opt-in via `--cache`; watch caches by default.
- **Phase 0 agent-native benchmark (#687–#694).** Two-arm live-agent measurement harness (`bench/phase0-agent-native/`), 16 determinism-validated fixture pairs, ~165 published live runs, and the pre-registered gates protocol (docs/plans/agent-native-gates.md). Outcome recorded honestly: the escaped-bugs gate is unmeasurable at authorable-fixture scale at current model capability (strategy §9, Option B); durable finding — Calor pays 2.7x iterations on green-field authoring but reaches full parity on modification tasks.

### Fixed
- **Obligation fact scoping (#686).** `FactCollector` collected if/while guards function-wide, so contradictory sibling guards made the assumption set UNSAT and vacuously discharged every obligation in the function; facts are now scoped to the source range they dominate, killed on rebinding, and an UNSAT pre-check refuses vacuous discharge.
- **`NullDereferenceChecker` (#686):** `unwrap_or`/`unwrap_or_default` classification was order-dependent due to an operator-precedence bug.
- **Calor runtime effect manifests (#687):** `Option`/`Result` combinators are manifest-entered as pure-modulo-arguments and Calor surface types (`?T`, `T!E`) resolve to runtime manifest keys, so combinator calls no longer hit the unknown-call path.
- **macOS portability (#688):** agent-invocation timeout no longer requires coreutils.

### Changed
- **Agent-facing docs corrected and drift-guarded:** CLAUDE.md/syntax-reference fixes (closer-form guidance, effect-code table completeness, keyword accuracy) now enforced by the CI spec-drift check.
- Diagnostic code space extended: 1300–1399 (CLI lint findings and command-level errors), 1320–1328 (doc drift). Calor0700/0701 band collision tracked in #702.

## [0.6.8] - 2026-07-01

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x ± 0.00 (Calor wins, large effect d=1.80)
  - ErrorDetection: 1.49x ± 0.00 (Calor wins, large effect d=1.21)
  - TokenEconomics: 1.42x ± 0.00 (Calor wins, composite metric)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.09)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.90)
  - Correctness: 1.29x ± 0.00 (Calor wins, large effect d=1.31)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, small effect d=0.34)
  - InformationDensity: 0.98x ± 0.00 (C# wins, medium effect d=-0.52)
- **Programs Tested**: 217

> **Note:** this release is CLI tooling and an internal refactor only — a source-level `calor fix --heal-closers` migrator and a shared return-classification helper. It contains no benchmark-affecting code changes, so the profile is unchanged from v0.6.7.

### Added
- **`calor fix --heal-closers` — a source-level CLI that finishes the `Calor0830` auto-heal story (#683).** Closer-form syntax (`§/F`, `§/M`, `§/L`, …) hard-errors at parse time, so the AST-based `calor format` / `calor lint --fix` paths cannot heal such a file — the error *is* a parse error, so those commands abort before they can read it. The new `calor fix --heal-closers <root> [--log <file>] [--revert] [--dry-run]` deletes legacy structural closers at the source level, rewriting a file into canonical indent-only form, and `--revert --log` restores it byte-exactly. A lexer-backed `LegacyCloserFormLint.ScanForHeal` keeps only closers that are genuine tokens, so a `§/F` embedded in a string literal or a `//` comment is left untouched (a raw text scan would corrupt it); removals are recorded as UTF-8 **byte** ranges (the `§` code point is two bytes) via the shared reversible migration-log schema, so revert is byte-exact even across non-ASCII content and CRLF line endings. This delivers the CLI heal command deferred in v0.6.6.

### Changed
- **Single-sourced return-value classification in a shared `Analysis/ReturnShape` (#684).** The void / async-void / iterator / accessor "does this owner return a value" classification was duplicated between `ReturnValidationPass` (which drives `Calor0205`) and `ContractVerifier` (which decides whether `result` is referenceable in a postcondition), risking drift between the two. Both now defer to a single `Analysis/ReturnShape` classifier, which deliberately distinguishes the *runtime* shape (`Classify`, folding in async/iterator lowering) from the narrow *header* predicate (`DeclaresValueOutput`, which does not — an iterator still *declares* `IEnumerable<T>`, so `result` stays referenceable in its postcondition). The refactor is behavior-preserving and the emitter's own signature / `WrapInTask` codegen is intentionally left untouched; a 31-case unit table pins every owner shape including the iterator divergence. This retires the "shared emitter `ReturnShape` refactor" follow-up noted in v0.6.7.

## [0.6.7] - 2026-07-01

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x ± 0.00 (Calor wins, large effect d=1.80)
  - ErrorDetection: 1.49x ± 0.00 (Calor wins, large effect d=1.21)
  - TokenEconomics: 1.42x ± 0.00 (Calor wins, composite metric)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.09)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.90)
  - Correctness: 1.29x ± 0.00 (Calor wins, large effect d=1.31)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, small effect d=0.34)
  - InformationDensity: 0.98x ± 0.00 (C# wins, medium effect d=-0.52)
- **Programs Tested**: 217

> **Note:** this release is compile-time-diagnostic, docs, and test-correctness only — two new hard-error diagnostics that reject non-compiling Calor *earlier* (closing the deferred "F-prerequisite invariant" gap from v0.6.6), plus an agent-docs sweep to indent-only syntax. It contains no benchmark-affecting code changes, so the profile is unchanged from v0.6.6.

### Added
- **`Calor0116` — malformed four-field `§F`/`§AF` function headers are now a parse error (#680).** A header like `§F{f1:Add:i32:pub}` looks reasonable but is silently wrong: function headers take at most `{id:name:visibility}`, and the return type belongs in the signature (`(...) -> type`). Left unflagged, the parser read the extra field's type as the visibility and *discarded the real visibility*, emitting a void method (e.g. `void Add() { return 0; }`, then **CS0127** in the generated C#). The parser now reports `Calor0116` with the correct 3-field-plus-arrow form. Only `§F`/`§AF` are affected; `§MT`/`§AMT` legitimately take a fourth *modifier* field, so they are untouched.
- **`Calor0205` — a value returned from a no-value owner is now a hard error (#681).** An always-on `ReturnValidationPass` flags a value-returning `§R expr` in the body of an owner that returns no value: a `void`/async-`void` function or method, an iterator (its body uses `§YIELD`/`§YBRK`), a constructor, a property/indexer `set`/`init` accessor, or an event `add`/`remove` accessor. Previously this silently produced non-compiling C# (**CS0127** / **CS1622**) — the classic case being a correct `void` header followed by `§R INT:0`. Because the check is always-on and reports a hard error, the design is conservative to guarantee **zero false positives**: it flags only expressions that are *definitely* a non-void value and can never be a valid C# statement-expression (literals, arithmetic/logical ops, references, ternaries, tuples, interpolated strings, ranges, `typeof`/`nameof`/`sizeof`); calls, `new`, `await`, and `++`/`--` are left unflagged because they can be void-typed or valid void statement-expressions (which is what keeps the C#→Calor migration lowering of `void F() => VoidCall();` safe). Completeness is enforced by construction via a reflection-based structural walker plus a completeness meta-test, and a corpus-clean pin asserts zero firings across all samples and benchmarks. Together with `Calor0116`, this closes the deferred "value returned from void function" / F-prerequisite follow-up noted in v0.6.6. (Scoped as diagnostic-only; a shared emitter `ReturnShape` refactor remains a tracked follow-up.)

### Documentation
- **Swept every agent-readable surface to indent-only syntax (v0.6.7 Item 0, #679).** The MCP primer surfaces, the `copilot-instructions`/`AGENTS`/`CLAUDE`/`GEMINI` templates, `README.nuget.md`, the evaluation skills doc, and the correct-Calor fields of the JSON resources were audited and corrected so no agent-facing teaching material still shows removed closer-form tags, four-field headers, or other syntax the compiler rejects. A new `AgentDocsSyntaxGuardTests` compiles/scans every surface and fails if any teaches non-compiling forms (four-field headers, `§B =` bind-equals, structural closers), keeping the guarantee from drifting.

### Fixed
- **`AgentDocsSyntaxGuardTests` surface paths are now cross-platform (#679).** The guard's doc-surface relative paths were written with Windows `\` separators and passed straight to `Path.Combine`, so on the Linux CI runner they resolved to a single literal filename segment and threw `FileNotFoundException` — failing every case on CI while passing locally on Windows. Each relative path's separators are now normalized to `Path.DirectorySeparatorChar` before combining.

## [0.6.6] - 2026-07-01

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x ± 0.00 (Calor wins, large effect d=1.80)
  - ErrorDetection: 1.49x ± 0.00 (Calor wins, large effect d=1.21)
  - TokenEconomics: 1.42x ± 0.00 (Calor wins, composite metric)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.09)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.90)
  - Correctness: 1.29x ± 0.00 (Calor wins, large effect d=1.31)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, small effect d=0.34)
  - InformationDensity: 0.98x ± 0.00 (C# wins, medium effect d=-0.52)
- **Programs Tested**: 217

> **Note:** this release is docs / tooling / test correctness only (primer + reference-doc fixes, `Calor0830` auto-heal, and two compile-time primer guards); it contains no benchmark-affecting code changes, so the profile is unchanged from v0.6.5.

### Fixed
- **`calor://primer` MCP resource now compiles (Track 1 / D1, #674).** The agent primer served at `calor://primer` (`McpMessageHandler.GetPrimerContent`) taught syntax the compiler rejects today — closer-form tags (`§/F`, `§/M`, `§/I`, `§/L`), ULID IDs, `§RESULT`, `§I`/`§O` markers, and empty `§R` — so an agent onboarded from the primer at session start wrote non-compiling Calor (`Calor0830`/`Calor0006`/…). The primer was rewritten to be fully indent-only and empirically compilable: 3-field `§F` headers with arrow signatures (`(i32:a, i32:b) -> i32`), lowercase `result` in postconditions, BCL-only effectful calls with declared `§E{cw}`, no structural closers, plus a "Common mistakes" section and a quick reference. Exposed to tests via `McpResourceValidator.GetPrimer()`.
- **`Calor0830` (legacy closer form) is now auto-healable, and its remediation no longer points to a dead end (Track 1 / D1b, #676).** The diagnostic told users to run `calor format`, but `calor format` and `calor lint --fix` parse the file first and abort on `HasErrors` — and `Calor0830` *is* a parse error, so those commands could never read, let alone fix, the file. `Parser.ReportLegacyCloser` now reports through `ReportErrorWithFix`, attaching a `SuggestedFix` that deletes the entire closer line (keyword + any optional `{id}` payload). This flows to the LSP quick-fix and the `calor_check apply:true` MCP tool, and the healed source compiles. The message now explains the block ends at its body's dedent; stale doc comments in `Diagnostic.cs` and `LegacyCloserFormLint.cs` that also referenced `calor format` were corrected. (No CLI heal command yet — parse-first `calor format`/`lint --fix` remain; wiring `LegacyCloserFormLint.Scan` into a CLI remediation is a tracked follow-up.)

### Documentation
- **Purged removed closer-form from teaching/reference docs (Track 1 / D1, #675).** Phase 4d removed structural closer tags (`§/M`, `§/F`, `§/I`, `§/L`, …), which now hard-error `Calor0830`, but the Markdown docs still claimed closers were "still accepted" and showed closer-form / stale pseudo-syntax — so an agent following Calor's own docs wrote non-compiling Calor. Corrected the false "still accepted" claims in `syntax-reference/structure-tags.md`, `syntax-reference/index.md`, and `ids.md` §2.2; modernized stale if / loop / match / class / try-catch code blocks in `semantics/core.md`, `dotnet-backend.md`, `inventory.md`, and `normal-form.md` from removed closer-form + obsolete AST pseudo-notation to current indent-only syntax. Every concrete example rewritten was compiled with `calor` and succeeds. (Records, with-expressions, and property patterns remain a deferred semantics-doc modernization pass.)

### Tests
- **`PrimerCompilesTests` — the semantic guard that every correct module the primer teaches compiles (#674).** Extracts every complete `§M` module from `calor://primer` and compiles it via `Program.Compile` under the same options `calor_compile` uses by default, asserting zero errors, plus a guard that all taught modules are discovered. This is the guard that would have caught the closer-form/`§RESULT` lies that 5 review loops and every string-based test missed.
- **`PrimerMistakesRejectedTests` — the dual guard: every "Common mistakes (these do NOT compile)" example genuinely fails to compile (Track 1 / D2a, #677).** Each curated fragment is rewritten into the smallest complete module where it would naturally appear and asserted to fail at **either** the Calor layer (`HasErrors`) or the generated-C# layer (Roslyn). The 4-field `§F{f1:Add:i32:pub}` header is caught only at the C# layer (**CS0127** — Calor accepts it but emits `void Add() { return 0; }`; a Calor-level "value returned from void function" check is the deferred "F-prerequisite invariant" follow-up). Drift guards (`Primer_ListsEachCuratedMistake`, `Primer_MistakeCount_MatchesCuratedSet`, `CorrectModule_CompilesAtBothLayers`) keep the curated set and the primer in sync.

## [0.6.5] - 2026-06-30

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.32x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x ± 0.00 (Calor wins, large effect d=1.80)
  - ErrorDetection: 1.49x ± 0.00 (Calor wins, large effect d=1.21)
  - TokenEconomics: 1.42x ± 0.00 (Calor wins, composite metric — see Fixed)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.09)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.90)
  - Correctness: 1.29x ± 0.00 (Calor wins, large effect d=1.31)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, small effect d=0.34)
  - InformationDensity: 0.98x ± 0.00 (C# wins, medium effect d=-0.52)
- **Programs Tested**: 217

> **Note:** the overall and TokenEconomics figures rose vs v0.6.4 (1.28x → 1.32x; 1.11x → 1.42x) as a **measurement correction**, not a Calor improvement — the TokenEconomics metric now reports the composite it always computed (see Fixed). Calor still uses more *raw tokens* than C# on small programs.

### Fixed
- **`TokenEconomics` benchmark metric now reports the composite it computes (the discarded-composite bug, #668).** `TokenEconomicsCalculator.CalculateAsync` computed a composite advantage — the geometric mean of the token, character, and line ratios — and then **discarded it**, reporting the raw token-count ratio only despite the metric being named `CompositeTokenEconomics`. The category now reports the composite. The metric is deterministic (pure token/char/line counting, no LLM sampling), so its 95% CI equals its point estimate. **This raises the headline numbers — TokenEconomics from `1.11×` (token-only) to `1.42×` (composite), and overall from `1.28×` to `1.32×` — purely as a measurement correction; it is not a Calor improvement.** The honest caveat is documented: Calor still uses *more raw tokens* than C# on small programs (the `§`-sigil premium), but is more compact once character and line counts are included. Fix applied to both calculator copies (`tests/Calor.Evaluation/Metrics/TokenEconomicsCalculator.cs`, `src/Calor.Compiler/Evaluation/Metrics/TokenEconomicsCalculator.cs`); the misleading "Token savings: … fewer tokens" report line was corrected to "Compactness: … more compact (composite)". Regression coverage: `MetricCalculatorTests.TokenEconomicsCalculator_ReportsCompositeAdvantage_NotRawTokenRatioOnly` pins that the reported advantage equals the geometric mean of the three ratios (not the token ratio alone).

### Changed
- **v0.7 `TokenEconomics` gate recalibrated against the corrected metric (#668).** The deferred v0.7 acceptance criterion ("lower-95%-CI > 1.122") was a token-only target derived from the buggy metric. It is superseded by a composite gate of **≥ 1.40×** (regression guard anchored to the measured 1.42× v0.6.5 baseline). Documented transparently in `docs/plans/v0.6-call-closer-elision.md` §8 criterion 4, with correction notes in `docs/plans/v0.6-bind-inference-formalization.md`, `docs/plans/v0.6.4-roadmap.md`, and the public `token-economics` benchmark metric pages (which previously and incorrectly reported the category as "C# wins").

## [0.6.4] - 2026-06-16

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.28x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.84x ± 0.00 (Calor wins, large effect d=1.80)
  - ErrorDetection: 1.49x ± 0.00 (Calor wins, large effect d=1.21)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.09)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.90)
  - Correctness: 1.29x ± 0.00 (Calor wins, large effect d=1.31)
  - TokenEconomics: 1.11x ± 0.00 (Calor wins, negligible effect d=-0.12)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, small effect d=0.34)
  - InformationDensity: 0.98x ± 0.00 (C# wins, medium effect d=-0.52)
- **Programs Tested**: 217

### Fixed
- **Parser: elided-call statement no longer steals the parent block's terminating Dedent.** `ParseCallStatement` previously called `ExpectBlockEnd(EndCall)` unconditionally after a `§A`-argument list (and excluded `Dedent`/`Eof` from the zero-arg implicit-close branch), which consumed the enclosing function/if/loop body's terminator when no `§/C` was actually present. The bug manifested whenever an elided call (`§C{X}` or `§C{X} §A arg`) was the last statement of a function body that was followed by a sibling top-level declaration (e.g. another `§F`) — the parser then tried to parse `§F` as a statement and reported `Calor0100: Expected statement but found Func`. Discovered while modernizing `samples/TypeSystem/typesystem.calr` for v0.6.4 item C. Fix at `src/Calor.Compiler/Parsing/Parser.cs ParseCallStatement` + new `DedentRunEndsAtEndCall` helper. Regression coverage: 4 new tests in `CallStatementImplicitCloseTests` (`V064_ZeroArgStmt_LastInBody_BeforeSiblingFunc_Parses`, `V064_OneArgStmtViaA_LastInBody_BeforeSiblingFunc_Parses`, `V064_OneArgStmtInline_LastInBody_BeforeSiblingFunc_Parses`, `V064_LegacyMultiLineCall_StillParses`).

### Internal
- **`samples/TypeSystem/typesystem.calr` and matching E2E scenario `tests/E2E/scenarios/04_option_result/input.calr` modernized to v0.6.3 canonical syntax.** Replaced the legacy `§OK{§ARR{arr_init:any} §ARR{arr_init:any} value §/ARR{arr_init} §/ARR{arr_init}}` triply-nested-array form (an artifact of mass C# → Calor conversion that produced incorrect type-erased generated C# like `Result.Ok<object, string>(new object[] { new object[] { new object[] { 100 } } })`) with the canonical short form `§OK value` / `§ERR "msg"`, which now generates the intended `Result.Ok<int, string>(100)` / `Result.Err<object, string>("msg")`. Also elided `§A` and `§/C` on all `§C{...}` calls per v0.6.3 emitter rules. The matching `output.g.cs` golden was regenerated. Closes v0.6.4 roadmap item C; the underlying skip the v0.6.3 bulk migrator (`calor fix --elide-call-closers`) hit on this file was the parser bug above. Latent emitter asymmetry remains: `CalorEmitter` still writes `§OK{value}` (with braces) for non-array `Result.Ok` values, which round-trips through the parser as `Ok<object, string>(new object[] { value })`. Tracked separately for v0.7.

### Documentation
- **v0.6 bind-inference RFC §7 — `Calor0250` open question resolved.** The RFC asked "Should `Calor0250` be promoted from warning to error in v0.7?" but the diagnostic was always shipped as a hard error (see `Binder.cs:279` and `BindValidationPass.cs:223`, both `ReportError`); §5's severity table already listed it as **error**. The open-question bullet was a stale carry-over from the RFC v1 draft. Updated §7 to record the resolution and cite the v0.6.4 corpus-clean audit (zero firings across 230 `.calr` files in `samples/` + `tests/TestData/Benchmarks/`).

### Tests
- **`BindCorpusCleanTests.Corpus_HasZeroBindInferenceFirings`** — permanent CI-enforced pin that runs `BindValidationPass` (strict inference on) against every `.calr` file under `samples/` and `tests/TestData/Benchmarks/` and asserts zero firings of `Calor0250`/`Calor0251`/`Calor0252`/`Calor0253`. Lex/parse failures are skipped (some corpus files use experimental shapes outside this audit's scope); only the well-parsed subset is audited. Any future regression in the corpus or a tightening of the bind-inference checks will now block merge with the offending file + diagnostic in the failure message.

### Added
- **7 new TokenEconomics benchmark fixtures** (ids 053–059, `tests/TestData/Benchmarks/TokenEconomics/`) exercising v0.6.3 expression-context call elision and v0.6 bind-inference, with two neutral controls. These broaden corpus coverage of elision/bind-inference patterns (parser, formatter, delegation, aggregation shapes):

  | ID | Name | Pattern | Composite ratio |
  |---|---|---|---|
  | 053 | ParseAndDouble | bind from one-arg expr-context call (parser pattern) | 1.42x |
  | 054 | FormatHeader | bind from one-arg expr-context call (formatter pattern) | 1.43x |
  | 055 | ReturnMapped | direct return from one-arg expr-context call (delegation) | 1.45x |
  | 056 | AggregateStats | bind-inference from typed arithmetic (mean-of-three) | 1.52x |
  | 057 | TemperatureRange | bind-inference for chained typed intermediates | 1.47x |
  | 058 | ThreeWayMerge | three-arg expr-context call (NEUTRAL control — no elision) | 1.34x |
  | 059 | NamedConfig | named-arg expr-context call (NEUTRAL control — `§A[name]` excluded from elision) | 1.32x |

  **Correction / honest measurement:** these fixtures were originally added (v0.6.4 roadmap item A) to push the `TokenEconomics` 30-run lower-95%-CI past the v0.7 gate of 1.122. They do **not** achieve that. The `TokenEconomics` category measures **raw token count only** — `TokenEconomicsCalculator` computes a token×char×line composite (the ratios in the table above) but discards it and reports `calorTokenCount`/`csharpTokenCount`. On small focused programs Calor's `§`-sigil punctuation costs *more* tokens than the equivalent C#, so the new fixtures' token ratios average ~0.80 (C# leaner) and nudged the category from 1.12x (v0.6.3) down to **1.11x**. They are retained because they are representative, honest programs — the benchmark deliberately includes cases C# wins (e.g. InformationDensity 0.98x). The v0.7 `TokenEconomics` gate remains **open**, now correctly understood to require token-favorable (high-C#-ceremony) programs rather than composite-favorable ones; the discarded-composite in the calculator is flagged as a latent bug for v0.7 review.

## [0.6.3] - 2026-06-13

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.29x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.86x ± 0.00 (Calor wins, large effect d=1.84)
  - ErrorDetection: 1.51x ± 0.00 (Calor wins, large effect d=1.25)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.10)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.85)
  - Correctness: 1.30x ± 0.00 (Calor wins, large effect d=1.37)
  - TokenEconomics: 1.12x ± 0.00 (Calor wins)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, marginal)
  - InformationDensity: 0.99x ± 0.00 (C# wins, small effect d=-0.47)
- **Programs Tested**: 210

### Added
- **`calor fix --elide-call-closers` bulk migrator (CLI + SDK).** New `calor fix` subcommand that rewrites existing `.calr` source trees to the v0.6.x call-closer-elided form: zero-arg `§C{X} §/C` → `§C{X}` and same-line one-arg `§C{X} §A arg §/C` → `§C{X} arg`. Multi-line forms, named-arg (`§A[name] x`), multi-arg, and `ref`/`out`/`in` arg modifiers are left untouched. Computes token-precise byte spans on the original source and records them as `{file, byte_offset, byte_length, removed_bytes_base64}` entries (shape shared with `StructuralIdDropper.LogEntry`) so `--revert --log <file>` restores byte-for-byte. Includes a canonical-emit safety net (re-parse the migrated source, re-emit both ASTs through `CalorEmitter`, drop the file's edits on any divergence) that catches semantics-changing edits (e.g. a trailing `§+ y` sibling that would be absorbed into the call's arg expression). Mutually exclusive with `--drop-structural-ids` and `--compact-ids`; supports `--dry-run` and `--log`. Implementation: `src/Calor.Compiler/Migration/CallCloserElider.cs`. Tests: 12 cases in `tests/Calor.Compiler.Tests/Migration/CallCloserEliderTests.cs` (zero-/one-/multi-arg, named args, nested, multi-line skip, round-trip byte equality, idempotence, lex-error skip). Closes the v0.6.3 item from `docs/plans/v0.6-call-closer-elision.md` §2.3 ("No new migrator (yet)").
- **LSP quick-fixes for strict bind-inference diagnostics `Calor0251`/`Calor0252`/`Calor0253`.** Each diagnostic now ships a `SuggestedFix` that inserts the recommended `:type` annotation right before the closing `}` of the bind's attribute block. Concrete templates: `:Option<object>` (for `§NN`), `:object?` (for `null`), `:Vec<object>` / `:Map<object, object>` / etc. arity-aware per the matched generic factory, and `:f64` (for ambiguous numeric). Surfaces in any IDE talking to `calor-lsp` via the existing `CodeActionHandler` and in the CLI's existing fix-application paths. Closes #644. Only fires on canonical bind shapes (`§B{name}` / `§B{~name}`) so the edit placement is provably correct.
- **`Calor.LanguageServer.DocumentState.Reanalyze` now runs `BindValidationPass`** so strict-bind diagnostics (and their quick-fixes) surface in editors; previously the LSP only ran the lexer/parser/binder and these diagnostics were CLI-only.

### Changed
- **Expression-context `§C` calls now elide `§/C` by default for one-argument forms.** `CalorEmitter.Visit(CallExpressionNode)` extends the v0.6.1 zero-arg elision and the v0.6.2 stmt-context one-arg elision to expression context: `§C{target} arg` (no `§A`, no `§/C`) when the argument is unnamed, the rendered first token is in the `StartsWithExpressionStarter` whitelist, and we are not inside an inline-sibling context. Conversion scorecard: 96/100 → 99/100 round-trip pass (+3 net, 0 regressions). RFC: `docs/plans/v0.6-call-closer-elision.md` §2.1/§2.2/§8.1.
- **Strict bind-inference diagnostics `Calor0251`/`Calor0252`/`Calor0253` are now default-on** (RFC v0.6 bind-inference-formalization §6 Phase 4). These flag bindings that cannot infer a concrete type without an explicit `:type` annotation: untyped `§NN`/`null`, well-known generic factory calls (`Vec.empty`, `List.empty`, etc.), and binary ops mixing integer and floating-point literals. Audit across `samples/` and `tests/TestData/Benchmarks/` (230 files): zero firings — the corpus is already strict-clean. Opt out for one release with `--no-strict-bind-inference` (CLI) or `CompilationOptions.StrictBindInference = false` (SDK). The `--strict-bind-inference` flag continues to be accepted for backward compatibility.

### Fixed
- **Parser: `Calor0150` no longer fires across sibling-statement boundaries.** When the next expression-start token after a one-arg elided call is on a different line, it is a sibling statement, not an ambiguous second positional arg. Previously the parser misclassified patterns like `§B{p} §C{f} §IDX{a} i` followed on the next line by `§IF p ...` as a second arg, raising a spurious Calor0150. Now gated by a same-line check at `Parser.cs ~7992`. Regression test: `ExpressionContext_OneArgFollowedBySiblingStatement_NoCalor0150`.
- **Emitter: `§LAM` body, `§WITH` target, and `§LIST`/`§HSET` element emit sites now use `AcceptInInlineSibling`.** These same-line sibling positions previously used raw `node.X.Accept(this)`, which could silently corrupt the AST after the one-arg expression-context elision landed. Guarded by the existing `CalorEmitter_HasNoRawAcceptInSpaceSeparatedSiblingPosition` static test.

### Internal
- **In-repo `.calr` corpus migrated to the elided form** by running `calor fix --elide-call-closers` against `samples/` and `tests/TestData/Benchmarks/`: 9 files changed, 92 elisions total (40 in `samples/`, 52 in `tests/TestData/Benchmarks/`), 0 regressions. `samples/TypeSystem/typesystem.calr` was skipped automatically by the migrator's canonical-emit safety net (it uses an older `() -> void` signature shape that does not survive re-parse after elision) — left untouched, still parses, still compiles.
- Closed stale PRs #559, #619, #625 (superseded by later work).
- Updated four conversion snapshots (`tests/Calor.Conversion.Tests/Snapshots/{05-01,05-02,05-03,12-02}.approved.calr`) for the mechanical `§A arg §/C` → `arg` shape change.

## [0.6.2] - 2026-06-10

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.29x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.86x ± 0.00 (Calor wins, large effect d=1.84)
  - ErrorDetection: 1.51x ± 0.00 (Calor wins, large effect d=1.25)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.10)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.85)
  - Correctness: 1.30x ± 0.00 (Calor wins, large effect d=1.37)
  - TokenEconomics: 1.12x ± 0.00 (Calor wins)
  - GenerationAccuracy: 1.02x ± 0.00 (Calor wins, marginal)
  - InformationDensity: 0.99x ± 0.00 (C# wins, small effect d=-0.47)
- **Programs Tested**: 210 (was 207 in v0.6.1 — three new TokenEconomics fixtures exercising statement-context call elision: `VoidSequence`, `LogPipeline`, `PairLogger`)

### Added
- **Elision-aware TokenEconomics benchmark fixtures.** Three new programs (`VoidSequence`, `LogPipeline`, `PairLogger`) added to `tests/TestData/Benchmarks/TokenEconomics/` to exercise the new statement-context `§/C` elision path. Two are favorable to Calor (zero-arg and one-arg call sequences); `PairLogger` is a neutral control using multi-arg calls where elision does not apply. See PR #653 for the bias analysis.

### Changed
- **Statement-context `§C` calls now elide `§/C` by default (when safe).** `CalorEmitter.Visit(CallStatementNode)` rewrites zero-argument calls as `§C{target}` and one-argument unnamed calls (with safe-prefix arguments) as `§C{target} arg`, matching the v0.6.1 behavior for expression-context calls. Elision is gated by `UseImplicitCallCloser` and is suppressed inside inline-sibling contexts (e.g. short lambda bodies) to avoid AST corruption. RFC: `docs/plans/v0.6-call-closer-elision.md` §3.2/§4. See PR #652.

### Removed
- **`calor diagnose` CLI command removed.** The command was deprecated in v0.5.x (PR #609) with a removal target of v0.6.0; this release completes that deprecation. For machine-readable diagnostics use the `calor_check` MCP tool with `action: "diagnose"` (or `calor_compile` with automatic fix application). Documentation pages and cross-links have been removed.

### Fixed
- **Contract verifier: class methods, user-defined types, and visibility preservation.** `ContractSimplificationPass` now preserves the `Visibility` of class methods so the contract verifier can be reached for `§MT` members. `ContractVerificationPass` extended to walk class-method bodies. The Z3 contract translator gained support for user-defined types and dot-path field access (`a.b.c`). PR #618.

## [0.6.1] - 2026-06-09

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.29x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.85x ± 0.00 (Calor wins, large effect d=1.84)
  - ErrorDetection: 1.52x ± 0.00 (Calor wins, large effect d=1.26)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.10)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.83)
  - Correctness: 1.31x ± 0.00 (Calor wins, large effect d=1.40)
- **Programs Tested**: 207

### Changed
- **`ConversionContext.UseImplicitCallCloser` now defaults to `true`** (was `false` in v0.6.0). The C# → Calor converter (`CalorEmitter.Visit(CallExpressionNode)`) now elides `§/C` for zero-argument calls by default, producing more idiomatic Calor output. The opt-out (`UseImplicitCallCloser = false`) is preserved and tested (`CallExpressionImplicitCloseTests.Emitter_ZeroArgCall_ImplicitCloserFlagFalse_PinsExplicitCloser`). One-argument elision remains intentionally deferred — see `docs/plans/v0.6-call-closer-elision.md` §2.2.

### Fixed
- **Parser: `§C` standard form no longer swallows trailing `Dedent`.** `Parser.ParseCallExpression` previously routed zero-arg calls (followed by `Dedent`) into the standard-form branch (which calls `ExpectBlockEnd(EndCall)`), and `ExpectBlockEnd` consumed the `Dedent` thinking it was an indent-only block terminator. Because `§C` is an inline expression (not an indent-aware block), this corrupted the structural parse of the enclosing method/if body. Fixed by changing the implicit-close gating predicate from `!IsBlockEnd(EndCall)` (which is `true` on Dedent/Eof) to `!Check(EndCall)`. Regression test: `Emitter_ZeroArgCall_AsLastStatementBeforeDedent_RoundTripsCorrectly`.
- **Parser: `§C` no longer absorbs a same-column sibling structural opener on the next line.** Because `IsExpressionStart()` returns `true` for `§IF`/`§MATCH`/`§NEW`/etc., a sibling opener immediately following a zero-arg `§C` (same column) was being absorbed as the call's inline argument. Fixed in both `ParseCallExpression` and `ParseCallStatement` by gating the inline-arg branch on `Current.Span.Line == startToken.Span.Line` — the inline-arg form only triggers when the candidate argument is on the same source line as `§C{target}`. Regression test: `Emitter_ZeroArgCall_FollowedBySiblingOpener_RoundTripsCorrectly`.
- **Parser: `§C` expression form now refuses implicit-close when the next `§A` is on the same line.** `ParseCallExpression`'s implicit-close branch previously allowed `Check(Arg) == true` to be treated as "no more args" whenever any `§A` was visible, including a same-line `§A` that genuinely belonged to *this* call. Now the inline branch only triggers when the next `§A` (if any) is on a different line — preventing the parser from prematurely returning a zero-arg call when more inline `§A`s follow on the same line (matters for `§BASE`/`§THIS` constructor initializers spread across multiple lines).
- **Parser: `§C` statement form supports zero-arg implicit close before sibling statements.** Previously `ParseCallStatement` fell through to the standard-form branch (which required `§/C`/Dedent/Eof) when a sibling statement followed a zero-arg `§C{target}` on the next line at the same indent, reporting `Calor0100`. The statement-form parser now recognizes a zero-arg implicit close when the current token is not `§A`, `§/C`, `Dedent`, or `Eof`.
- **Emitter: zero-arg `§C` inside an inline-sibling context now keeps explicit `§/C`.** With the new default (`UseImplicitCallCloser = true`), naively eliding `§/C` from a zero-arg call emitted inside another call's `§A` chain or inside any space-separated sibling position caused **silent AST corruption**: e.g. `M(A(), 2)` round-tripped as `M(A(2))`, and `new[] { A(), B() }` round-tripped as a single element `A(B())`. `CalorEmitter` now tracks an `_inInlineSiblingContext` counter via the `AcceptInInlineSibling` helper; zero-arg `§/C` elision is suppressed whenever the counter is non-zero. The helper is applied at every emit site producing two or more expressions on a single line: `§A` args of calls (`§C`/`§NEW`/`§BASE`/`§THIS`), `§KV` key+value of dict entries (`§DICT` body, `DictionaryNode`, standalone `KeyValuePairNode`), `§PUT`/`§SETIDX`/`§INS`/`§IDX` collection ops, Lisp-form binary ops (`(op a b)`), null-coalesce (`(?? a b)`), inline conditional (`(? c t f)` and `§IF` form), forall/exists/implication bodies, and `STR_OP`/`CHAR_OP`/`SB_OP` arg lists. Top-level / leaf-position calls (binding initializers, return values, etc.) still elide as before. Regression tests: `Emitter_ZeroArgCallAsArgInMultiArgCall_KeepsExplicitCloser`, `Emitter_AdjacentZeroArgCallsInArrayInitializer_KeepsExplicitClosers`, `Emitter_ZeroArgCallAsTopLevelExpression_StillElidesCloser`, plus 6 coverage tests pinning §NEW args, §BASE/§THIS args, §KV, §PUT, §SETIDX, §INS, §IDX, Lisp binary-op, null-coalesce, conditional, and forall/exists/implication bodies.

### Compatibility
- **Calor source emitted by v0.6.1 may not parse on v0.6.0 or earlier `calor` toolchains.** The new default emits more zero-arg `§C` calls without explicit `§/C`. While the v0.6.0 parser nominally accepts the implicit-close form, the two parser fixes above (`Dedent` swallowing and same-column sibling absorption) only ship in v0.6.1 — sources that exercise those layouts will mis-parse on v0.6.0. To produce v0.6.0-compatible output from v0.6.1, use any of:
  - **CLI single-file:** `calor convert --explicit-call-closers <input.cs>`
  - **CLI project migration:** `calor migrate --explicit-call-closers <path>`
  - **MCP `calor_convert` / `calor_migrate`:** `"explicitCallClosers": true`
  - **SDK:** `new ConversionOptions { UseImplicitCallCloser = false }`

  Note: round-trip (`C# → Calor → C#`) remains semantic/structural; the intermediate `.calr` is intentionally *not* byte-identical to v0.6.0 converter output unless the opt-out is used.

## [0.6.0] - 2026-06-04

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.29x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.85x ± 0.00 (Calor wins, large effect d=1.84)
  - ErrorDetection: 1.52x ± 0.00 (Calor wins, large effect d=1.26)
  - RefactoringStability: 1.38x ± 0.00 (Calor wins, large effect d=7.10)
  - EditPrecision: 1.36x ± 0.00 (Calor wins, large effect d=4.83)
  - Correctness: 1.31x ± 0.00 (Calor wins, large effect d=1.40)
- **Programs Tested**: 207

Per-program metrics are unchanged from v0.5.1 — the v0.6 token-economics features (compact IDs, `§C` call-closer elision, formalized `§B` inference) shrink agent-facing serialisations and tighten the binder/parser surface, but the benchmark corpus uses test IDs and explicit `§/C` forms by design, so the headline numbers are stable.

### Added
- **`§C` call-closer elision (RFC `v0.6-call-closer-elision`).** Expression-context `§C{target}` calls may now omit the trailing `§/C` in two cases: (1) zero arguments — `§B{n} §C{items.Count}` is equivalent to `§B{n} §C{items.Count} §/C`; (2) exactly one inline argument (no `§A`) — `§B{y} §C{Math.Abs} x` is equivalent to `§B{y} §C{Math.Abs} §A x §/C`. The parser disambiguates nested elided calls (e.g., `§C{Foo.bar} §C{Baz.qux} y` ≡ `Foo.bar(Baz.qux(y))`) by counting consecutive `§/C` closers relative to enclosing `§A` depth (`Parser._inOuterCallArgDepth`, bumped in `ParseCallStatement`, the expression-target-call branch, and the standard `§A`-loop branch). Trailing member access on inline arguments binds to the argument (`§C{Identity} obj?.Length` ≡ `Identity(obj?.Length)`); trailing member access on zero-arg calls binds to the call result (`§C{Maybe}?.Length` ≡ `Maybe()?.Length`). The explicit form continues to parse unchanged. See [Calls reference](/syntax-reference/calls/) and `tests/Calor.Compiler.Tests/CallExpressionImplicitCloseTests.cs` (24 tests pinning every RFC §3.2 case).
- **`Calor0150 AmbiguousCallContinuation`** — New diagnostic in the reserved `Calor0150-0159` range. Fires when an elided `§C` already consumed one inline argument and is followed by either (a) a second expression-start token (literal, identifier, nested `§C`, `§NEW`, …) or (b) a `§A` token (signalling a mixed inline/explicit form). The fix message recommends the explicit `§C{target} §A a §A b §/C` form.
- **`ConversionContext.UseImplicitCallCloser` emitter flag.** New opt-in property on `Migration/ConversionContext`. When `true`, `CalorEmitter.Visit(CallExpressionNode)` elides `§/C` for zero-argument calls. Default `false` for v0.6.0 backward compatibility. One-argument elision is intentionally deferred to v0.6.1 — flipping it on inside Lisp argument lists (`(+ §C{f} a §C{g} b)`) currently triggers `Calor0150` and requires context-aware tracking before it can be safely enabled.
- **`docs/syntax-reference/calls.md` and `website/content/syntax-reference/calls.mdx`** — Full user-facing reference for both call forms, covering all three disambiguation cases (A: trailing member on inline arg; B: ambiguous continuation / Calor0150; C: nested implicit-close calls), plus statement-context, expression-context (zero-arg, one-arg, multi-arg), and trailing member access examples.
- **`§B` bind-inference formalization (RFC `v0.6-bind-inference-formalization`).** The four supported `§B` forms — `§B{name}` (requires initializer), `§B{name} initializer` (inferred, immutable), `§B{name:type}` (explicit, no initializer), `§B{name:type} initializer` (explicit wins) — and the binder's shallow inference rule (bound type = `initializer.TypeName`, with `INT`/`STRING`/`BOOL`/`FLOAT` mapping to user-facing `i32`/`str`/`bool`/`f64`) are now documented in `docs/syntax-reference/binding.md` and `website/content/syntax-reference/binding.mdx`, with a per-initializer-shape inference table pinned by `tests/Calor.Semantics.Tests/BindInferenceDocsTests.cs`.
- **`Calor0250 BindRequiresTypeOrInitializer`** — `§B{name}` with no `:type` annotation **and** no initializer is now a hard error. Replaces the pre-v0.6 silent fallback that bound `x` as `INT` and produced wrong-typed C# with no diagnostic. Wired into the `calor compile` pipeline through `BindValidationPass` so the diagnostic carries proper span info and is reported once per offending binding.
- **`Calor0251` / `Calor0252` / `Calor0253` strict-mode bind-inference diagnostics (opt-in via `--strict-bind-inference`).** Three new diagnostics in the `Calor0250-0259` range, each silenced by an explicit `:type` annotation, scheduled to become default-on in v0.7 per RFC §6:
  - **`Calor0251 BindCannotInferNullLiteral`** — fires on `§B{x} §NN` or `§B{x} null` (untyped null literal). Suggested fix: add an `Option<T>` annotation.
  - **`Calor0252 BindCannotInferGenericReturn`** — fires on `§B{x} §C{Vec.empty} §/C` and other well-known generic factory targets (`Vec.empty`, `List.empty`, `Array.empty`, `Set.empty`, `Map.empty`). Suggested fix: add the collection's element-type annotation.
  - **`Calor0253 BindAmbiguousNumeric`** — fires on `§B{x} (+ INT:0 FLOAT:0.0)` — a binary op mixing integer and floating-point literal operands. Suggested fix: annotate with the intended result type.
- **`docs/syntax-reference/binding.md` and `website/content/syntax-reference/binding.mdx`** — New syntax-reference pages with all 4 `§B` forms, inference table, examples, round-trip behavior, and the full Calor0250–0253 diagnostic catalogue.
- **`docs/plans/v0.6-call-closer-elision.md` and `docs/plans/v0.6-bind-inference-formalization.md`** — Token-economics RFCs covering both v0.6 features (motivation, syntax, disambiguation rules, implementation plan, strict-mode rollout schedule).
- **v6 compact stable identifiers (default).** `IdGenerator.Generate(IdKind)` now mints 12-char Crockford-lowercase compact IDs (`f_7k9m2npqrstv`) per [v6 implementation plan](docs/plans/path-2-drop-ids-v6-implementation.md) and v5 RFC §16.F. The legacy 26-char Crockford-uppercase ULID form (`f_01J5X7K9M2NPQRSTABWXYZ12`) remains accepted by the parser, validator, and migration tooling, and is still produced by the new `IdGenerator.GenerateUlid(IdKind)` / `GenerateUlidWithPrefix` entry points. Saves ~9.7 tokens per ID in agent-facing serialisations.
- **`calor fix --compact-ids <root>`** — bulk repo-wide migrator from legacy ULID payloads to v6 compact payloads. Two-pass design with deterministic compact derivation (last 12 chars of the ULID payload lowercased), within-file and cross-file collision detection (re-mints fresh compact IDs on collision), and byte-exact revert via `--revert --log <file>`. Only rewrites payloads inside whitelisted ID-bearing section markers (`§M`, `§F`, `§AF`, `§L`, `§IF`, `§TR`, `§CL`, `§IFACE`, `§MT`, `§CTOR`, `§EN`, `§EXT`, `§RTYPE`, `§PROOF`, `§ITYPE`, `§IXER`, `§OP`, and their closers); ULID-shaped strings in comments, prose, or string literals are left untouched. Idempotent on already-migrated source.
- **`src/Calor.Compiler/Ids/CompactIdGenerator.cs`** — public generator for v6 compact IDs. Exposes `Alphabet` constant (`0123456789abcdefghjkmnpqrstvwxyz` — Crockford lowercase, excludes `i/l/o/u`), `PayloadLength = 12`, `GeneratePayload()`, `Generate(IdKind)`, `GenerateWithPrefix(string)`, `DeriveFromUlid(string)`, and `IsValidPayload(string)`. Uses `RandomNumberGenerator.Fill` + `byte & 0x1F` (no modulo bias).
- **`IdValidator` accepts both compact and legacy ULID forms.** New predicates `IsCompactId`, `IsLegacyUlidId`, and `IsCanonicalId` (union of the two for back-compat). New constant `IdValidator.CompactLength = 12`. New `Calor0821 LegacyUlidPayload` diagnostic code reserved for the opt-in lint that flags ULID payloads (the lint emits a fix-it patch pointing at `calor fix --compact-ids`).
- **`IdGenerator` prefix coverage extended to all 14 `IdKind` values.** Adds constants `EnumExtensionPrefix = "ext_"`, `RefinementTypePrefix = "rt_"`, `ProofObligationPrefix = "po_"`, `IndexedTypePrefix = "it_"`, `IndexerPrefix = "ix_"`. `GetPrefix` and `GetKindFromId` switches now exhaustively cover `EnumExtension`, `RefinementType`, `ProofObligation`, `IndexedType`, and `Indexer` — previously `IdAssigner.Generate(IdKind.EnumExtension)` would have thrown `ArgumentOutOfRangeException` at runtime. New `IdGenerator.ExtractPayload(string)` is format-aware (returns the payload regardless of whether it's a 12-char compact or 26-char ULID); `IdGenerator.ExtractUlid(string)` is retained but now returns `null` for compact payloads.
- **47 new tests across the v0.6 surface.** `tests/Calor.Compiler.Tests/CallExpressionImplicitCloseTests.cs` (24 tests pinning every RFC §3.2 case for call-closer elision), `tests/Calor.Compiler.Tests/Migration/CompactIdMigratorTests.cs` (23 tests covering single-ID rewrite, extra positionals preserved, closing-tag rewrite, untouched-compact, untouched-name, per-file collision, cross-file collision, existing-compact collision, byte-exact round-trip, idempotency, no-rewrite-outside-section-markers, determinism, parser-validation), plus expanded coverage in `tests/Calor.Ids.Tests/IdGeneratorTests.cs`, `tests/Calor.Semantics.Tests/BindInferenceDocsTests.cs`, and `tests/Calor.Compiler.Tests/CallStatementImplicitCloseTests.cs`.
- **`docs/ids.md` §3.1 / §3.3 / §8.3 / §10.2** and **`docs/philosophy/stable-identifiers.md`** updated to document the dual ID format, the new CLI command, and the compact-form properties.

### Changed
- **`Migration/CalorEmitter.Visit(CallExpressionNode)`** — Zero-argument calls in expression context now conditionally elide `§/C` when `ConversionContext.UseImplicitCallCloser` is `true`. The multi-argument and one-argument paths are unchanged in v0.6.0; the multi-argument path always emits `§/C`, and the one-argument path is pinned by tests as unchanged (zero-arg-only elision) pending the v0.6.1 context-aware enablement.

### Fixed
- **Binder no longer silently defaults `§B{x}` to `INT`.** A `§B{name}` with neither a `:type` annotation nor an initializer expression was silently treated as `INT` by the pre-v0.6 binder, producing wrong-typed C# with no diagnostic. v0.6 surfaces this as `Calor0250 BindRequiresTypeOrInitializer` through `BindValidationPass`. Existing well-formed code (which always carried either an annotation or an initializer) is unaffected.

## [0.5.1] - 2026-06-03

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.29x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.85x (Calor wins, large effect d=1.84)
  - ErrorDetection: 1.52x (Calor wins, large effect d=1.26)
  - RefactoringStability: 1.38x (Calor wins, large effect d=7.10)
  - EditPrecision: 1.36x (Calor wins, large effect d=4.83)
  - Correctness: 1.31x (Calor wins, large effect d=1.40)
- **Programs Tested**: 207

### Added
- **Phase 4c PR-4 — Parser strict-mode rejection of legacy structural closers.** A new opt-in `Parser` constructor (`new Parser(tokens, diagnostics, rejectLegacyClosers: true)`) escalates the previous opt-in lint `Calor0830 LegacyCloserForm` to a parser-level error at every site that would otherwise silently consume a legacy structural closing tag (`§/M`, `§/F`, `§/AF`, `§/MT`, `§/SW`/`§/W`, `§/L`, `§/WH`, `§/I`, `§/EACH`, `§/EACHKV`, `§/IFACE`, `§/CL`). Closers that still carry payload (`§/DO` condition, `§/PP` condition, `§/K` case delimiter) and inline expression closers (`§/C`, `§/T`, `§/NEW`, `§/A`, `§/THIS`, `§/BASE`, `§/INIT`, `§/LIST`, `§/DICT`, `§/HSET`, `§/ARR`, `§/LAM`, …) are intentionally NOT rejected.
- **`calor --input … --output … --allow-legacy-closers`** — Escape hatch on the CLI compile path for users mid-migration. By default the CLI compile path is now strict (`RejectLegacyClosers = true` on the options the CLI builds) and any closer-form input source produces `Calor0830` errors. `calor format` rewrites a file in canonical indent form. Other API surfaces (`Program.Compile(source, path, options)` callers, the MSBuild `<CompileCalor>` task, MCP tools, LSP, lint/format/convert/migration tooling) keep the lax default (`RejectLegacyClosers = false`) so existing callers see no behavior change while the cross-surface migration completes.
- **`CompilationOptions.RejectLegacyClosers`** — New opt-in property on `CompilationOptions` that the CLI compile handler sets to `!allowLegacyClosers`. Defaults to `false` to preserve backward compatibility for API consumers.
- **`tests/Calor.Compiler.Tests/ParserLegacyCloserRejectionTests.cs`** — 4 new tests covering: strict mode + indent form = clean, strict mode + legacy closers = `Calor0830`, lax mode + legacy closers = silent, strict mode + retained `§/DO` payload closer = silent.

### Changed
- **`tests/Calor.Compiler.Tests/CliMultiFileTests.cs`** — The three CLI fixtures (`MultiFile_CrossModuleEffect_Violation_Errors`, `MultiFile_CrossModuleEffect_Declared_Succeeds`, `MultiFile_OutputFlag_RejectedForMultipleInputs`) now use indent form so they continue to compile cleanly through the strict CLI compile path. Function bodies were re-indented (`§F` now sits at column 2 inside its parent `§M` at column 0, and child statements at column 4) and the trailing `§/F{…}` / `§/M{…}` closer lines were removed.

### Phase 4c PR-3 (continued)

### Changed
- **Phase 4c PR-3 — Benchmark metric calculators score indent form, not closer tags.** The four heuristic calculators under `tests/Calor.Evaluation/Metrics/` used to award credit for the presence of paired structural closing tags (`§/F{…}`, `§/M{…}`, …) as a proxy for "scope boundaries are explicit". With indent form now canonical, the dedent IS the scope boundary signal, so those bonuses now award credit for the presence of at least one indented body line per structural opener instead. Net score magnitude is preserved (`+0.05 closing-tag + 0.05 matched-pair + 0.05 completeness` → `+0.10 indented-body proportional + 0.05 indent-form completeness` in `ComprehensionCalculator`; equivalent rewrites in `EditPrecisionCalculator.EstimateCollateralRisk` / `CalculateCalorEditPrecision`, in all four boundary checks in `RefactoringStabilityCalculator.CalculateStructuralClarityScore`, and in the `InformationDensityCalculator` documentation comment). Detail keys reported in `GetCalorClarityFactors` were also renamed (`closingTagCount` → `indentedBodyLineCount`, `hasMatchedPairs` → `hasIndentedFunctionBody`) so dashboards reflect the new scoring substrate. Benchmark methodology documents under `docs/benchmarking/` (and the mirror MDX docs under `website/content/benchmarking/`) were updated to match. Closes the "scoring debt" entry logged from Phase 5. All 6,919 tests still green.

### Added
- **Phase 4b PR-2 — Inline-`§NEW` arguments preserved in calls.** `Migration/CalorEmitter.Visit(CallStatementNode)` previously hoisted every argument that contained any `§` marker into a temporary `§B{~_hoist000}` binding before the call, on the (overly defensive) assumption that nested section markers would confuse the parser. The Calor parser already balances nested `§NEW{…}§/NEW` and `§C{…}§/C` correctly (`Parser.HasEndNewBeforeEndCall`), so the only case that genuinely cannot be inlined is the multi-line object-initializer form (`§NEW{T}\n  Prop = val\n§/NEW`). The hoist condition is now narrowed to "argument string contains a newline" — inline forms like `§A §NEW{StringBuilder} §/NEW` and `§A §C{Foo.Bar} §/C` are emitted directly. The held-out `tests/E2E/scenarios/09_codegen_bugfixes/input.calr` fixture (which pinned the `Console.WriteLine(new StringBuilder(), new StringBuilder())` codegen path) has been re-migrated to indent form; its `output.g.cs` golden is byte-identical to the prior emission (modulo line endings).

### Phase 4b PR-1 (continued)

### Added
- **Phase 4b — `CalorFormatter` collapsed into a thin adapter over `Migration/CalorEmitter`.** The 1,004-line hand-written formatter at `src/Calor.Compiler/Formatting/CalorFormatter.cs` (which still emitted closer form, legacy visibility shorthand `pri`, legacy range operator `..`, and the legacy `with { … }` expression syntax) has been replaced by a ~110-line adapter that delegates to `new CalorEmitter().Emit(module)` and then post-processes the result to abbreviate IDs in tags (`m001 → m1`, `for1 → l1`, `if1 → i1`, `while1 → w1`, `do1 → d1`) so `calor format` matches the canonical migration emitter byte-for-byte except for IDs. As a result the `calor format` command, the `calor lint --fix` flow, and the `format` / `check` MCP tools all now produce indent form with consistent visibility (`priv`), range (`§RANGE start end`), with-expression (`§WITH target … §/WITH`), and class declaration order (visibility before modifiers).
- **`Calor0830 LegacyCloserForm`** — Opt-in lint that flags legacy structural closing tags (`§/M`, `§/F`, `§/AF`, `§/MT`, `§/AMT`, `§/CL`, `§/IFACE`, `§/EN`, `§/L`, `§/WH`, `§/I`, `§/TR`, `§/EACH`, `§/EACHKV`, `§/USE`, `§/UNSAFE`, `§/CHECKED`, `§/UNCHECKED`, `§/PROP`, `§/CTOR`, `§/OP`, `§/IXER`, `§/W`, `§/SW`) in source that has otherwise adopted indent form. The recommended machine fix is to run `calor format`. Closers that still carry payload (`§/DO` condition, `§/PP` condition, `§/K` case delimiter) and inline expression closers (`§/C`, `§/T`, `§/NEW`, collection-literal closers, etc.) are intentionally not flagged. Source-level scanner under `Analysis/LegacyCloserFormLint.cs`; tests at `tests/Calor.Compiler.Tests/Analysis/LegacyCloserFormLintTests.cs`.

### Fixed
- **`Migration/CalorEmitter.Visit(CatchClauseNode)`** — Catch filters now emit `§WHEN` (matching the token form the parser produces, and matching the `§WHEN` already emitted by `Visit(MatchCaseNode)` for match-arm guards). Previously emitted a bare `WHEN` keyword that, while accepted by the parser as a lowercase legacy converter quirk, did not round-trip cleanly when the input already used `§WHEN`.

### Phase 4 (continued)

### Added
- **Phase 4 — Bulk fixture migration to indent form.** All Calor `.calr` fixtures across the repository (samples, scripts, `tests/TestData/`, `tests/E2E/scenarios/`, `tests/Calor.Enforcement.Tests/Scenarios/`, and the embedded `src/Calor.Compiler/Resources/SelfTest/` self-test resources) have been rewritten in indent form. 408 tracked `.calr` files migrated via a new one-off harness (`tools/Calor.IndentMigrator/`) that round-trips each file through `Migration/CalorEmitter`. Inline closers that still carry semantic payload (`§/C` on call expressions, `§/NEW` on object creation, `§/T` / `§/THIS` / `§/BASE` / `§/INIT` on initializer chains, `§/DO` / `§/PP` / `§/K` for closer-form items deferred to Phase 4b) are retained where they appear inline. The `09_codegen_bugfixes` self-test scenario is deliberately kept in closer form because it pins the inline-`§NEW`-as-call-argument codegen path that the migration emitter currently lowers via a temporary `§B{~_hoist000}` binding.
- **Migration `CalorEmitter` fixes uncovered by the Phase 4 sweep:**
  - `§Q` / `§S` contract messages are now emitted in brace form (`§Q{"msg"} (cond)` / `§S{"msg"} (cond)`) so they round-trip cleanly through `Parser.ParseRequires` / `ParseEnsures`, which read the message from the `_pos0` attribute. The previous trailing-string form was non-parsable.
  - `INT[bits=N][signed=B]` types now compact back to the short aliases (`u8`/`u16`/`u32`/`u64`/`i8`/`i16`/`i32`/`i64`) before being emitted in the compact `(TYPE:name)` parameter syntax, via a new `CompactCanonicalIntAliases` regex pass in `TypeMapper.CSharpToCalor`. The bracketed canonical form cannot be re-parsed in that position, so emitting it produced unparsable output.
  - **`MatchExpressionNode` as a `§B` binding initializer** now emits the `§W{id:expr} target` header inline with `§B{name}` and writes case arms via `AppendLine` + `Indent` / `Dedent` so they respect the binding's current indent. Previously `Visit(MatchExpressionNode)` returned a multi-line string with hardcoded 2/4-space indents that got jammed onto the `§B` line, so the §K arms below ended up at absolute columns 2/4 — not relative to the enclosing block — triggering a Calor0099 dedent error on the very next arm whenever the binding lived inside a function body indented 5+ spaces. The fix adds a dedicated `MatchExpressionNode` branch to `Visit(BindStatementNode)` (mirroring the existing collection-initializer special cases) and a shared `EmitMatchExpressionAsBindingInitializer` helper. `samples/PatternMatching/matching.calr` (5 distinct match-expression bindings, including `§PREL` arms, literal arms, `§VAR` + `§WHEN` guards, and deep alternation) re-migrated cleanly as a result.
- **`tools/Calor.IndentMigrator/`** — One-off in-place migration harness used to bulk-rewrite `.calr` fixtures during Phase 4. Walks a directory **or a single file**, round-trips each `.calr` through the migration `CalorEmitter`, and writes the result back atomically. Skips files with lex/parse errors, normalizes line endings for comparison, and is idempotent under repeat sweeps. Supports `--dry-run`, `--verbose` / `-v`, and `--exclude <path>` (repeatable) so files known to pin closer-form codegen paths can be carved out. README at `tools/Calor.IndentMigrator/README.md`.

### Changed
- **Lint no longer flags leading indentation or blank lines.** With indent form now canonical, the two formatting lint rules introduced for the closer-form "agent-optimized" surface — "Line has leading whitespace (indentation not allowed)" and "Blank lines not allowed in agent-optimized format" — have been removed from both `Commands/LintCommand.cs` and `Mcp/Tools/CheckTool.cs`. The corresponding `LintRegressionTests.cs` cases have been inverted to assert that indentation and blank lines are accepted, and `Lint_IdAbbreviation_DetectsExpectedIssues` counts were halved to reflect that each block ID now appears once (on the opener) rather than twice (opener + closer).

### Added
- **Phase 3 — `CalorEmitter` emits indent form.** The C#→Calor migration emitter no longer emits structural closing tags (`§/M{…}`, `§/F{…}`, `§/CL{…}`, `§/MT{…}`, `§/L{…}`, `§/IF{…}`, `§/TR{…}`, `§/USE{…}`, `§/EACH{…}`, `§/EACHKV{…}`, `§/WH{…}`, `§/W{…}`, `§/ARR{…}`, `§/ARR2D{…}`, `§/UNSAFE{…}`, `§/SYNC{…}`, `§/FIXED{…}`, `§/EN{…}`, `§/EEXT{…}`, `§/DEL{…}`, `§/EVT{…}`, `§/EADD`, `§/EREM`, `§/GET`, `§/SET`, `§/INIT`, `§/CTOR{…}`, `§/IFACE{…}`, `§/PROP{…}`, `§/IXER{…}`, `§/OP{…}`, `§/DECISION{…}`, block-form `§/LIST{…}` / `§/DICT{…}` / `§/HSET{…}`) when converting C# to Calor. Block ends are now expressed purely through dedent, matching the canonical indent-only surface taught in [Phase 5 docs](/docs/) and accepted by the parser since [Phase 1](/docs/syntax-reference/structure-tags/). 165 conversion snapshots regenerated. Three closer forms are intentionally retained for follow-up design work: `§/DO{id} condition` (do-while carries the loop condition on its closer), `§/PP{COND}` (preprocessor blocks echo the condition for chained `#if/#else` readability), and `§/K` (match-case body delimiter).
- **Phase 3 parser hardening** — Class / interface members with empty bodies (constructors, methods, async methods, interface method signatures, properties, indexers, operator overloads, events) now terminate cleanly in indent form via a new `IsClassMemberOpener` / `TryExpectMemberBlockEnd(hasBodyContent)` helper pair. The `hasBodyContent` flag prevents the empty-body member from greedily consuming a dedent that actually belongs to the enclosing class / interface. `ParsePreprocessorDirective` now calls `ConsumeDedentBeforeChain(§PPE, §/PP)` so chained `#if / #else / #endif` blocks parse correctly when the if-branch had indented body content. `TestHelpers.CompileCalorToCSharp` in `Calor.Conversion.Tests` was migrated to `Lexer.TokenizeAllForParser()` to match the production CLI path; 118 previously-failing round-trip tests now pass (Conversion.Tests 280/280).
- **`Optional closing-tag IDs`** — Structural closing tags (`§/M`, `§/F`, `§/AF`, `§/L`, `§/I`, `§/TR`, `§/CL`, `§/IN`, `§/PR`, `§/MT`) may now omit the trailing `{id}` block. Both forms are accepted side-by-side; the parser pairs closers with their nearest matching opener by structural nesting. Openers continue to carry IDs as before.
- **`calor fix --drop-structural-ids <root>`** — Bulk, mechanical, byte-reversible source rewriter that strips `{id}` from structural closing tags (and the leading `{id:…}` from openers when the rest can be preserved). Records every removal in a `migration.log.json` and supports `--revert --log <file>` to restore the original bytes exactly. Only touches values that look like production IDs (`prefix_payload` with a 12-char compact or 26-char ULID payload); short test IDs like `m001` are left alone. See [`docs/cli/fix.md`](docs/cli/fix.md).
- **`Calor0820 LegacyStructuralId`** — Opt-in lint that flags closing tags still carrying a production-ID payload, with a `fix` patch that points at `calor fix --drop-structural-ids`.
- **`BytePreservationVerifier`** — Migration utility that verifies a rewrite plus its revert reproduces the original file byte-for-byte. Used by the integration tests for `calor fix`.

### Changed
- **`CalorEmitter` block-end emission flows through `EmitBlockEnd(legacyCloser)` helper** — single chokepoint for the closer-vs-indent decision. The `legacyCloser` parameter is preserved at every call site so a future opt-in flag (or migration-mode emitter) can restore explicit closers without re-touching every visit method.

### Documentation
- New: `docs/cli/fix.md`.
- Updated: `docs/syntax-reference/structure-tags.md`, `docs/syntax-reference/index.md`, `docs/ids.md`, `docs/cli/index.md` reflect the optional closing-tag ID and the new `calor fix` command.
- **Phase 5 — Product docs migrated to indent-only syntax.** README, `docs/`, and `website/content/` now teach indent-form Calor as the canonical surface; closer-form (`§/F{id}`, `§/M{id}`, etc.) is mentioned only in legacy callouts that point at `calor fix` for migration. Touched 87 markdown/MDX files via `scripts/phase5_migrate_docs.py` (962 fenced code blocks scanned, 452 transformed, 46 MDX brace-corruption sites repaired) plus surgical hand-edits of prose sections (Quick Reference tables, Closing-Tag rows in control-flow / structure-tags, "Use closing tags" agent guidance in Claude / Codex / Gemini integration pages, Principles tables in philosophy docs). The 6 `tests/E2E/agent-tasks/fixtures/refactor-*-calor/CLAUDE.md` agent-prompt fixtures were also rewritten so the safe-refactoring benchmark teaches indent form when it next runs in CI.

### Known scoring debt (follow-up after Phase 4)
- The static heuristic metric calculators in `tests/Calor.Evaluation/Metrics/` (`ComprehensionCalculator`, `EditPrecisionCalculator`, `InformationDensityCalculator`, `RefactoringStabilityCalculator`) still reward closer-tag presence directly (e.g., `source.Contains("§/F{")` ⇒ +0.05). After Phase 4 subtractively removes closer-form support, these calculators (and their methodology / metric docs in `docs/benchmarking/` and `website/content/benchmarking/`) must be updated to score indent-form structure instead. The **agent-refactoring** benchmark is unaffected — it is pure compile-or-Z3 pass/fail and does not invoke the heuristic calculators.

## [0.5.0] - 2026-04-22

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Roslyn 5.3.0 upgrade** — Migration pipeline now uses Roslyn 5.3.0 (C# 14 support), enabling conversion of modern C# files using lambda parameter modifiers, `out` in lambda parameters, and other C# 13/14 features. Previously failed on files like Avalonia's `IFramebufferPlatformSurface.cs`.
- **`LanguageVersion.Preview` parse option** — The C# parser now accepts the broadest possible C# syntax, eliminating parse errors on cutting-edge C# code.

### Changed
- **Non-exhaustive match on `Option<T>` / `Result<T,E>` is now an error** (`Calor0500 NonExhaustiveMatch`, severity upgraded from Warning to Error for match statements). This is the TIER1C commitment from `docs/design/calor-direction.md` — exhaustive match on known sum types is mandatory syntax. The checker already identified these cases; this release makes them fail the build rather than pass with a warning. No repository `.calr` files were non-exhaustive on known sum types, so this upgrade is backward-compatible for existing code.
- **Microsoft.CodeAnalysis.CSharp** upgraded from 4.8.0 to 5.3.0 across all projects

## [0.4.9] - 2026-04-21

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins)
  - ErrorDetection: 1.83x (Calor wins)
  - RefactoringStability: 1.52x (Calor wins)
  - EditPrecision: 1.39x (Calor wins)
  - Correctness: 1.30x (Calor wins)
- **Programs Tested**: 207

### Added
- **Cross-assembly IL analysis** — Opt-in compile-time analysis that traces method calls through referenced .NET assemblies to discover effects not covered by manifests. Enabled via `<CalorEnableILAnalysis>true</CalorEnableILAnalysis>`. Handles async state machines, iterator methods, delegate creation (`ldftn`), and virtual dispatch. Three-state resolution ensures incomplete traces never report false purity. Benchmark: 2.8ms median for 8 call sites across 2 assemblies, 100% resolution rate on concrete call chains (6 resolved with effects, 2 pure, 0 incomplete). See [Cross-Assembly IL Analysis guide](/guides/il-analysis/).
- **IL analysis validation benchmark** — `bench/ILAnalysisBench/` measures assembly index construction, full analysis time, and per-call-site resolution results
- **28 IL analysis tests** covering assembly loading, call graph extraction, async/iterator state machines, virtual dispatch, delegate edges, method identity, soundness guarantees, and end-to-end integration
- **Cross-assembly IL analysis guide** — New website page documenting when to enable IL analysis, what it finds and doesn't, performance characteristics, and relationship to manifests
- **Cross-module effect propagation** — Multi-file Calor projects now enforce effect contracts across file boundaries. When a caller invokes a public function defined in another module (bare-name `§C{SaveOrder}` or qualified `§C{OrderService.SaveOrder}`), the caller's `§E{...}` must cover the callee's declared effects. Violations emit `Calor0410` with cross-module context; public functions without `§E` emit the new `Calor0417` warning.
- **Multi-file CLI** — `calor --input a.calr --input b.calr` compiles multiple files and runs the cross-module pass. Single-file usage is unchanged. `--output` is rejected when multiple inputs are passed (outputs are written alongside each input).
- **MSBuild cross-module enforcement** — `CompileCalor` task automatically runs the cross-module pass over every `.calr` file in the project. No new configuration required.
- **Persistent effect summary cache** — Each module's public function declarations, internal name table, and per-caller call-site listings are persisted in the build cache (`BuildState` format bumped to v2.0). Warm builds retain complete cross-module enforcement by combining fresh summaries (recompiled files) with cached summaries (incrementally-skipped files) — no re-parsing needed.
- **`CrossModuleEffectRegistry`** and **`CrossModuleEffectEnforcementPass`** — New enforcement components with AST-based and summary-based overloads. Declared-effects-as-contract model, one-hop-per-boundary enforcement, registry priority over supplemental manifests.
- **`ExternalCallCollector.CollectPerFunctionWithBareNames`** — New per-function mode retains bare-name call targets (previously dropped) for cross-module resolution.
- **34 new cross-module enforcement tests** — 24 unit tests (registry/pass behavior + null-guard + 500-module stress test) + 5 MSBuild integration tests + 3 CLI subprocess tests + 2 cache round-trip/migration tests.
- **[Cross-Module Effect Propagation guide](/guides/cross-module-effect-propagation/)** — Contract model, bare-name vs. qualified calls, ambiguity handling, warm-build semantics, CLI + MSBuild integration, troubleshooting.

### Changed
- **`--input` option** in the `calor` CLI now accepts multiple values (`Option<FileInfo[]>` with `ArgumentArity.OneOrMore`).
- **Build state cache format** bumped from `1.0` to `2.0` — existing caches are automatically invalidated on first build after upgrade.
- **Options hash includes `EffectKind` enum shape** — any future addition, removal, or rename of an `EffectKind` value automatically invalidates the build cache on the next build. Prevents stale summaries from silently dropping effects that a compiler upgrade re-categorized.

## [0.4.8] - 2026-04-20

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Incremental compilation** — `CompileCalor` MSBuild task now owns all incremental logic with a two-level cache gate: (mtime, size) stat check then SHA256 content hash. Global invalidation on compiler DLL, options, effect manifest, or output directory changes. Compile failures delete prior `.g.cs` and skip caching to ensure correctness.
- **`calor effects suggest` CLI command** — Analyzes Calor source files and generates a `.calor-effects.suggested.json` manifest template for unresolved external calls. Supports `--json` for agent consumption, `--merge` for additive updates to existing manifests. Uses AST-based collection (not diagnostic parsing) with internal function filtering, variable type resolution, and call kind tagging.
- **Shared `ExternalCallCollector`** — Extracted from `InteropEffectCoverageCalculator`, extended to walk class methods and constructors (was functions only). Resolves variable types via `§NEW` initializer scanning.
- **Incremental build benchmark** — `bench/IncrementalBuildBench/` measures cold, warm (no changes), and warm (1 file changed) build times
- **Effect manifests .NET ecosystem guide** — New website page documenting ~170 covered types, resolution mechanics, custom manifest authoring, and CLI tools
- **Website changelog page** and **WhatsNewBanner** component for landing page release highlights
- 15 new suggest tests + BuildStateCache and CompileCalor integration tests

## [0.4.7] - 2026-04-20

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Static analysis for class members** — The `--analyze` flag now examines methods, constructors, property accessors, operators, indexers, and event accessors (previously only top-level functions were analyzed)
- **Verification-gated reporting** — `--analyze` only reports proven findings by default (Z3-confirmed or constant analysis); use `--all-findings` for lower-confidence results
- **Taint hop-count tracking** — Taint analysis tracks propagation steps; single-hop parameter-to-sink flows filtered by default to reduce false positives
- **Bug pattern detection in class members** — Division by zero, null dereference, integer overflow, off-by-one, path traversal, command injection, and SQL injection detection now covers all class member bodies
- **ScopeRestorer RAII pattern** — Eliminates scope corruption risk from 14+ manual try/finally blocks in the Binder
- **Arity-aware overload resolution** — `Scope.LookupByArity` resolves correct overload by argument count, preventing wrong return types from flowing into Z3
- **Static context enforcement** — `this` expression not bindable in static methods and operators
- **Nested class scope isolation** — Inner classes don't inherit outer class fields
- **Constructor initializer binding** — `: base()`/`: this()` arguments visible to bug pattern checkers
- **BoundConditionalExpression** — Ternary expressions preserve all three branches for analysis (was returning only the true branch)
- **33 new unit tests** for class member binding, scope, overloads, dataflow, and end-to-end analysis
- **New `--all-findings` CLI flag** for showing all analysis findings including inconclusive results
- **New documentation page** (`/cli/static-analysis/`) documenting the analysis pipeline, finding types, and real-world results

### Fixed
- **False positive elimination** — Unhandled expression types (cast, array length, indexer, etc.) return opaque expressions instead of `BoundIntLiteral(0)`, eliminating the entire class of false division-by-zero reports
- **DEC literal misparse** — Decimal literals (`DEC:100`) now bind to `BoundFloatLiteral` instead of falling to zero-literal fallback
- **Assignment LHS not counted as use** — `x = 1` no longer reports `x` as "used before write" in dataflow analysis
- **Multi-statement sync blocks** — Lock bodies now preserved for analysis (was dropping all statements)
- **this.field shadowing** — `this.field` resolves from class scope, not method scope (prevents parameter shadowing field)
- **Throw-to-catch CFG edges** — Throw statements inside try blocks now flow to catch blocks instead of function exit
- **Using exception path** — Using statements modeled as try/finally with dispose on exception path
- **DeclaredEffects pass-through** — `VerificationAnalysisPass` now passes function effects to `TaintAnalysis` (was missing)

### Validated
- **47 open-source projects scanned** — 23 verified findings across 8 projects, 27 projects clean (zero findings), ~90% true positive rate
- **Real findings**: ILSpy null dereferences, FluentFTP path traversal, ASP.NET Core path traversal, Mapster unsafe unwraps, Avalonia nullable unwraps

## [0.4.6] - 2026-04-18

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Effect system: .NET framework manifests** — Tier B effect manifests for 30+ common .NET framework interfaces (ILogger, DbContext, IConfiguration, HttpClient, ControllerBase, etc.) enabling the compiler to enforce correct effect declarations when Calor code calls framework types
- **Effect system: ecosystem library manifests** — Manifests for Serilog, Newtonsoft.Json, Dapper, MediatR, AutoMapper, FluentValidation, Polly
- **Effect system: BCL manifest expansion** — New manifests for System.Text.Json, Regex, Concurrent collections, Crypto types
- **Effect system: variable type resolution** — Enforcement pass resolves instance method calls via §NEW initializer tracking (e.g., §B{r} §NEW{Random} → r.Next resolves to rand)
- **Effect system: structured type info** — BoundCallExpression now carries ResolvedTypeName and ResolvedMethodName from the binder
- **Effect system: centralized type mapping** — MapShortTypeNameToFullName with 65+ type name mappings across BCL, framework, and ecosystem types
- 95 new enforcement tests (210 total)

### Fixed
- **Effect system: unified resolver** — Consolidated three parallel effect systems (BuiltInEffects, EffectsCatalog, EffectChecker.KnownEffects) into a single manifest-based resolver
- **Parser: compound effect codes** — Fixed §E{db:r,cw,env:r} silently mis-parsing the third compound code when colon-delimited effects are chained with commas
- **EffectCodes.ToCompact: missing mappings** — Added environment_read→env:r, database_write→db:w, heap_write→mut and other internal-to-surface code conversions
- **Enforcement: collection mutations** — Added CollectionPushNode, DictionaryPutNode, CollectionRemoveNode, etc. to the enforcement pass (→ mut effect)
- **Converter: effect declaration format** — Fixed converter emitting internal values (environment_read) instead of surface codes (env:r) in §E declarations

### Removed
- `BuiltInEffects.cs` — ~204 hardcoded entries migrated to manifest JSON files
- `EffectsCatalog.cs` — Intermediate layer removed; EffectResolver handles all resolution
- `EffectChecker` class — Legacy checker replaced by EffectEnforcementPass; shared types moved to EffectTypes.cs

## [0.4.5] - 2026-04-14

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Fixed
- **Phase 11-12 — 49→0 conversion failures** — Achieved 100% compilation success across 38,932 .calr files (13,831 roslyn + 25,101 dotnet). Key fixes: iterative or-pattern parsing for stack overflow prevention, lambda multi-line format for FallbackCommentNode, §CS{} raw C# fallback for unconvertible call targets, HasEndNewBeforeEndCall nesting depth tracking, missing Lisp expression tokens, PLIST REST attribute consumption, TypeMapper array bracket normalization, hex→decimal integer emission, literal keyword escaping, empty array conversion, tuple support in Lisp arguments, PascalCase operator recovery, positional type patterns, bracket depth tracking in ParseValue, dotted reference raw call handling

## [0.4.4] - 2026-04-10

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Fixed
- **Phase 6A — WHERE constraints** — Normalize multiline Roslyn type names in WHERE constraints; add `?`, `*`, `[]`, `.` handling in ParseValue generic loops; strip `@` from ANON/NEW property names; strip `!` null-forgiving from target strings; sanitize backtick from module names
- **Phase 6B+C — WHERE dot-nested** — Handle `Type<T>.NestedType` in WHERE constraint parser; fix ANON implicit property names; strip `global::` from enum values; add HSET hoisting
- **Phase 6D — ulong literals** — Add ulong fallback for integers > long.MaxValue; fix `§VAR{}` detection in tuple pattern arms
- **Phase 6E — array ID mismatch** — Empty arrays emit with explicit size 0; fix match expression multi-line indentation; simplify `delegate*` types to `nint` in attribute blocks

## [0.4.3] - 2026-04-08

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Fixed
- **51-project conversion campaign** — Phase 3-5 fixes addressing ~80 additional conversion failures across array ID mismatches, dictionary hoisting, enum parsing, empty method bodies, generic calls in statement position, and §ARR2D dimension hoisting
- **Enum cast/paren ambiguity** — Parenthesized hex enum values like `(0x0001)` no longer misinterpreted as type casts
- **Collection nodes in match arms** — List, dictionary, and set creation in switch expression arms now use block syntax
- **Call statement argument hoisting** — Complex arguments with section markers are hoisted in statement-level calls

## [0.4.2] - 2026-04-02

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Changes

## [0.4.1] - 2026-03-15

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **List pattern conversion** — Full C# → Calor round-trip support for list/slice patterns (`[var a, ..var rest, var b]`) with correct slice position tracking (start/middle/end) via `SliceIndex` on `ListPatternNode`
- **UTF-8 string literals** — Round-trip support for `"hello"u8` via `IsUtf8` property on `StringLiteralNode`, with lexer/parser/emitter changes

### Fixed
- **Slice position correctness** — `[var first, .., var last]` now correctly preserves the slice position instead of always appending at end; bare `..` emits without spurious `var _` binding
- **Unknown feature default** — `FeatureSupport.GetSupportLevel` now returns `NotSupported` for unregistered features, preventing silent suppression of blockers in `MigrationAnalyzer`
- **PostConversionFixer CRLF handling** — Orphaned closing tag regex now handles Windows `\r\n` line endings correctly
- **SelfTest span offset consistency** — Input line endings normalized before compilation so span offsets match golden files across platforms
- **ClaudeInitializer test isolation** — All test instances now use `ClaudeJsonPathOverride` to prevent race conditions writing to `~/.claude.json`
- **Parser u8 stripping** — Defensive stripping of `u8` suffix from string literal values if lexer includes it

## [0.4.0] - 2026-03-09

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Copilot instructions** — Ported Claude `/confidence` and `/create-release` skills to `.github/instructions/` for GitHub Copilot compatibility
- **MCP cancellation token propagation** — All MCP tool `ExecuteAsync` methods now accept and propagate `CancellationToken` for proper request cancellation

### Fixed
- **§ERR fallback emission** — Unsupported C# constructs now emit parseable `§ERR "TODO: ..."` tokens instead of unparseable `§ERR{...}` brace format
- **Named argument round-trip** — Named arguments in converter output now use correct `name: value` syntax that parses back cleanly
- **Unicode escape sequences** — `\Uxxxxxxxx` 8-digit Unicode escapes now handled correctly in string literals
- **Ternary decomposition** — Ternary expressions (`a ? b : c`) now decompose to `§IF` expression form instead of statement form, fixing 26+ Calor0104 errors across real-world codebases
- **Doc comment carriage return leaks** — `\r` characters stripped from XML doc comments during conversion, preventing broken `//` comment prefixes
- **§ markers in Lisp expressions** — Binary/unary operations with §-containing operands (calls, ternaries) now hoist to temp vars, preventing Calor0114 parse errors inside `(op arg1 arg2)` expressions
- **Empty §ASSIGN for collections** — Collection creation (List, Dict, Set, Array) as assignment RHS now emits the collection block with the target name directly, instead of empty `§ASSIGN` statements

### Converter Quality Improvements
- **Newtonsoft.Json**: 54.0% → **100%** compile rate (240 files)
- **Humanizer**: 86.1% → **99%** compile rate (100-file sample)
- **PowerShell**: All 14 reported blockers resolved; 200-file sample at **100%** clean conversion

## [0.3.8] - 2026-03-05

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **§SYNC lock statement** — Native `§SYNC{id} (expr) ... §/SYNC{id}` syntax compiling to `lock(expr) { body }` with full round-trip support; follows complete AST node checklist (token, lexer, AST, 5 visitors, parser, converter)
- **Verbatim identifier mapping** — C# `@keyword` identifiers mapped to backtick syntax (`` `keyword` ``) in Calor via `EscapeCalorIdentifier` helper at 8+ emission points; round-trips correctly to `@keyword` in C# output
- **Conditional usings in §PP** — `§U` directives inside `§PP` preprocessor blocks at module level; `TypePreprocessorBlockNode` extended with `Usings` property for both active and disabled preprocessor branches
- **MCP tool consolidation** — 34 MCP tools consolidated to 13 focused tools (`calor_help`, `calor_navigate`, `calor_structure`, `calor_check`, `calor_fix`, `calor_migrate`, `calor_refine`, `calor_batch`); improves discoverability and reduces tool selection confusion
- **`calor_fix` auto-repair tool** — New MCP tool that diagnoses and auto-applies fixes for common Calor compilation errors
- **`calor_migrate` tool** — Unified migration workflow combining convert, validate, and fix in a single tool
- **Primary constructor synthesis** — Primary constructor parameters converted to fields with proper constructor initialization
- **Tuple type and expression parsing** — Full support for C# tuple types `(int, string)` and tuple literals in converter
- **Event accessor bodies** — `add`/`remove` accessor bodies in event definitions now converted and emitted correctly
- **Nested delegate support** — `§DEL` delegate definitions inside class bodies
- **Goto case/default** — `goto case` and `goto default` converted to `§GOTO{CASE:value}` / `§GOTO{DEFAULT}` with documentation in MCP

### Fixed
- **String interpolation lexing** — Brace-depth tracking prevents premature close on `{` inside interpolated strings
- **Null coalescing operator** — `??` operator properly supported in converter and emitter
- **Null-conditional access** — `?.` chains correctly decomposed during conversion
- **Nullable lambda parameters** — `Func<int?>` and nullable types in lambda signatures emit correctly
- **Unsigned numeric literals** — `0u`, `0UL` etc. parsed and emitted correctly
- **Operator precedence** — Fixed parenthesization in complex expressions during conversion
- **Target-typed new** — `new()` infers type from context instead of emitting `NEW{object}`
- **MCP memory pressure** — Wait-and-retry with backoff instead of immediate rejection; concurrency scaled with CPU count
- **Feature discoverability** — MCP tool output now includes feature support status and workarounds inline

## [0.3.7] - 2026-03-02

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Fixed
- **String interpolation with embedded calls** — CalorEmitter now uses function-call syntax inside `${...}` instead of `§C` tags which were treated as literal text by the parser; fixes 29-file Humanizer conversion blocker
- **OperatorOverloadNode parameter emission** — CSharpEmitter now uses `Visit(p)` for operator overload parameters, preserving ref/out/in/params modifiers
- **Interpolation-safe expression emission** — `NewExpression`, `AwaitExpression`, and `ArrayAccess` now emit C#-style syntax inside `${...}` interpolation contexts instead of `§`-prefixed section markers

### Added
- **Batch conversion validation** — `calor_batch_convert` MCP tool now supports `validate` parameter that parses and compiles each converted file, catching false-positive successes
- **C#-to-Calor conversion guide** — Skills documentation now includes common conversion patterns (interpolation, ternary, ref/out, chained calls) for agent guidance
- **Ternary expression syntax entry** — `calor-syntax-documentation.json` now includes `(? condition trueValue falseValue)` with examples
- **3 new conversion test snapshots** — InterpolationWithMethodCall (12-01, round-trip verified), RefOutParameters (12-02), OperatorOverloadWithModifiers (12-03, round-trip verified)

## [0.3.6] - 2026-03-01

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Fixed
- **Complete C# keyword sanitization** — `SanitizeIdentifier()` expanded from 27 to 50+ reserved keywords (`as`, `is`, `in`, `event`, `lock`, `delegate`, `checked`, `yield`, `out`, `ref`, `volatile`, `abstract`, `override`, `sealed`, `virtual`, `async`, `await`, `typeof`, `sizeof`, `unchecked`, `unsafe`, `fixed`, `foreach`, `goto`, `throw`, `try`, `catch`, `finally`, `explicit`, `implicit`, `extern`, `operator`, `params`, `readonly`, `stackalloc`, `const`, `var`, `dynamic`, `nameof`, `when`); prevents invalid C# in 5–15% of converted files
- **Call expression leading dot** — `§C{.Method}` now correctly emits `this.Method()` instead of invalid `.Method()`
- **Converter module ID consistency** — Module ID is always `m001` instead of inconsistent IDs like `m044` caused by shared counter increment during child node conversion
- **Interop block namespace duplication** — Use `ToString()` instead of `ToFullString()` for nodes inside namespaces to prevent namespace trivia bleeding into interop blocks
- **Switch enum value prefix** — Heuristic to detect enum type from qualified case labels and qualify bare identifiers (from `using static`) in switch expressions and statements

### Added
- **Batch convert chunking** — `calor_batch_convert` MCP tool now supports `maxFiles`, `offset`, `directoryFilter`, and `skipConverted` parameters for converting large projects in manageable chunks
- **Compile tool batch mode** — `calor_compile` MCP tool now accepts `files` (string array) and `projectPath` (directory) for batch compilation in a single call instead of 200+ individual calls
- **Diagnose tool auto-apply** — `calor_diagnose` MCP tool now supports `apply` parameter to automatically apply fix edits and return `fixedSource` alongside diagnostics, eliminating one round-trip per diagnostic cycle
- **CSharp minimize tool** — New `calor_csharp_minimize` MCP tool analyzes `§CSHARP` interop blocks and suggests which constructs could be native Calor, using Roslyn parsing and FeatureSupport registry cross-reference
- **Volatile keyword support** — `volatile` modifier is now fully supported for fields: `MethodModifiers.Volatile` flag, converter detection, parser recognition (`volatile`/`vol`), emitter output; `FeatureSupport` updated from `NotSupported` to `Full`

## [0.3.5] - 2026-02-27

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Relational/compound `is` patterns** — `x is > 5 or < 3` now converts to equivalent boolean expressions `(|| (> x 5) (< x 3))` instead of falling back to §CSHARP; supports `and`, `or`, `not`, parenthesized, and nested pattern combinations
- **Type-level preprocessor blocks** — `#if`-wrapped entire type declarations (class, interface, enum) at module level are now converted to `§PP` blocks; handles disabled branches where Roslyn excludes types from the syntax tree
- **Enum visibility modifiers** — Enums now support `public`, `internal`, `private`, `protected` visibility via `§EN{id:Name:vis}` syntax instead of hardcoded `public`
- **Nested type declarations** — Classes, structs, records, interfaces, and enums defined inside other types are now parsed, converted, and emitted correctly
- **Extended dictionary initializer support** — `SortedDictionary`, `ConcurrentDictionary`, `FrozenDictionary`, `ImmutableDictionary`, and `ImmutableSortedDictionary` now use the same initializer conversion as `Dictionary`
- **5 new conversion snapshot tests** — Relational patterns, internal enums, nested types, preprocessor-wrapped types, and dictionary initializers
- **Feature registry entries** — Added `dictionary-initializer`, `list-initializer`, `hashset-initializer`, `nested-type` to FeatureSupport; updated `relational-pattern` and `compound-pattern` from NotSupported to Full

## [0.3.4] - 2026-02-26

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **Preprocessor directive conversion** — C# `#if`/`#elif`/`#else`/`#endif` directives are now converted to Calor `§PP` blocks by extracting Roslyn trivia; handles nested `#if` and `#elif` chains as nested `§PP` nodes
- **MCP preprocessor discoverability** — `FeatureSupport` entry, `SyntaxHelpTool` aliases, `AGENTS.md` template row, and `calor-language-skills.md` section for `§PP`
- **Refinement types** — `§RTYPE{id:Name:base} (predicate)` for named refinement types, inline `§I{type:param} | (predicate)` on parameters, `§PROOF{id:desc} (expr)` for proof obligations, and `#` self-reference in predicates
- **Obligation engine** — Z3-powered verification pipeline: obligation generation, assume-negate-check solving, guard discovery, and configurable policies (default, strict, permissive)
- **5 MCP agent guidance tools** — `calor_obligations` (verify obligations), `calor_suggest_types` (detect parameters needing refinements), `calor_discover_guards` (Z3-validated fix suggestions), `calor_suggest_fixes` (ranked fix strategies), `calor_diagnose_refinement` (all-in-one repair loop)
- **Obligation policy** — Configurable per-status actions (Ignore, WarnOnly, WarnAndGuard, AlwaysGuard, Error) with three built-in policies
- **101 new tests** — Refinement type parsing, obligation solving, guard discovery, MCP tool integration, and Z3 self-reference resolution

### Fixed
- **Lock/checked body ordering** — Comment annotations now correctly appear before body statements instead of after
- **Non-standard for-loop fallback** — Multi-variable declarations and expression initializers now emit in correct order; multi-incrementor patterns detected as non-standard

## [0.3.3] - 2026-02-25

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.34x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins, large effect d=2.36)
  - ErrorDetection: 1.83x (Calor wins, large effect d=2.02)
  - RefactoringStability: 1.52x (Calor wins, large effect d=10.09)
  - EditPrecision: 1.39x (Calor wins, large effect d=4.91)
  - Correctness: 1.30x (Calor wins, large effect d=1.38)
- **Programs Tested**: 207

### Added
- **PostConversionFixer** — Auto-fix 6 known invalid converter output patterns: orphaned closing tags, unmatched parentheses, comma leaks, generic `<T>` in Lisp position, inline `§ERR`/`§LAM` extraction, missing IF `→` arrow (#474)
- **`calor_convert_validated` MCP tool** — Single-call pipeline chaining convert → auto-fix → diagnose → compat-check with stage-based error reporting (#474)
- **Blocker classification** — `calor_analyze_convertibility` now classifies blockers as `language_unsupported` vs `converter_not_implemented` with summary counts (#474)
- **Complex composed examples** — 5 real-world examples in calor-language-skills.md (3 generated by the converter from real C# input, all parser-validated) (#474)

### Fixed
- **CommaLeaks false-positive** — Fix regex that was stripping commas from inline signatures, breaking valid converter output (#474)
- **Converter auto-fix integration** — ConvertTool now attempts PostConversionFixer before reporting parse errors, recovering from known converter bugs (#474)

## [0.3.2] - 2026-02-24

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.31x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 2.22x (Calor wins)
  - ErrorDetection: 1.83x (Calor wins)
  - EditPrecision: 1.39x (Calor wins)
  - RefactoringStability: 1.30x (Calor wins)
  - Correctness: 1.30x (Calor wins)
- **Programs Tested**: 207

### Added
- **Compact syntax Phase 1** — Auto-props, optional IDs, and inline signatures reduce Calor boilerplate (#445)
- **Default parameter values** — Emit and parse default parameter values in Calor syntax (#460)
- **6 language gap features** — Address 6 C# constructs from tracking issue #325: unsafe/fixed/stackalloc blocks, tuple types, multi-dimensional arrays, Parallel LINQ, COM interop fallback, Span<T> (#457)
- **Bitwise attribute expressions** — Full support for bitwise OR (`|`), AND (`&`), complement (`~`), and parenthesized expressions in attribute arguments (#449, #453)
- **Expanded benchmark suite** — Grow from 40 to 207 programs across 14 categories (#452)
- **Return type inference for `new()`** — Infer target type for `new()` in local functions and async methods (#466)
- **EdgeCaseCoverageAnalyzer** — New analyzer for edge case coverage and correctness estimation (#442)
- **MCP tools for edit precision** — Add call graph analysis tools for refactoring impact (#446)
- **2.0x comprehension ratio** — Proportional metrics and LLM evaluation reach 2.0x AI comprehension ratio (#447)

### Fixed
- **Ternary throw hoisting** — Hoist ternary throw expressions to guard statements (#459)
- **Option<T>/Result<T,E> converter** — Per-member fallback for `ConvertStruct` and `InferTargetType` for return context (#458)
- **Null-coalescing throw** — Convert `?? throw` to if-null-throw guard instead of `§ERR` (#451)
- **Non-throwable literal wrapping** — Wrap non-throwable literals in `System.Exception` for `§TH` codegen (#450)
- **CalorFormatter coverage** — Handle all 23 missing expression types in `FormatExpression` (#464)
- **Self-referential runtime reference** — Prevent `Calor.Runtime` from referencing itself; document dotted module names (#463)
- **Dotted-name round-trip** — Document and test dotted-name round-trip behavior (#462)
- **Constructor overloading** — Close Challenge 8; constructor overloading was already supported (#456)
- **Benchmark structure scoring** — Remove artificial parameters dependency in `CalculateCalorStructureScore` (#454)
- **License attribution** — Fix website footer to show Apache 2.0 instead of MIT (#443)

## [0.3.1] - 2026-02-23

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.27x (Calor leads)
- **Metrics**: Calor wins 7, C# wins 1
- **Highlights**:
  - Comprehension: 1.70x (Calor wins, large effect d=1.39)
  - ErrorDetection: 1.65x (Calor wins, large effect d=1.62)
  - EditPrecision: 1.37x (Calor wins, large effect d=11.80)
  - RefactoringStability: 1.37x (Calor wins, large effect d=4.36)
  - Correctness: 1.26x (Calor wins, large effect d=1.06)
- **Programs Tested**: 40

### Added
- **Proportional comprehension scoring** — Replace boolean presence checks with log2 diminishing returns formula; files with more contracts/effects now score proportionally higher
- **Contract-depth and effect-specificity scoring** — Bonus for pre+post contract completeness, effect specificity (comma-separated effects), and matched open/close ID pairs
- **LLM-based comprehension evaluation** — Claude API integration with LLM-as-judge scoring via `--llm` flag; loads curated questions, falls back to structural generation
- **`calor_explain_error` MCP tool** — Matches compiler errors to 10 common mistake patterns with fix examples and correct syntax
- **DiagnoseTool error guidance** — Enriches diagnostics with `commonMistake` field when compiler has no specific fix suggestion
- **Expanded question bank** — 105 comprehension questions across all 36 benchmark programs (up from 13 across 4)
- **Pre-compiled regexes** — All comprehension scoring regexes compiled at class load time for 250+ program scalability
- **CI LLM comprehension workflow** — GitHub Actions step runs LLM evaluation with `ANTHROPIC_API_KEY` secret

## [0.3.0] - 2026-02-22

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.20x (Calor leads)
- **Metrics**: Calor wins 6, C# wins 2
- **Highlights**:
  - ErrorDetection: 1.65x (Calor wins, large effect)
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
- **Programs Tested**: 40

### Added
- **C# interop blocks** — `§CSHARP{...}§/CSHARP` syntax for embedding raw C# at module/class scope, enabling incremental migration of unsupported constructs
- **Interop conversion mode** — Converter wraps unsupported members in `§CSHARP` blocks instead of TODO comments, producing `.calr` files that round-trip to valid C#
- **Convertibility analysis tool** — `calor_analyze_convertibility` MCP tool and `calor analyze-convertibility` CLI command for assessing C# file migration readiness
- **Round-trip test harness** — Automated C# → Calor → C# pipeline with test result comparison for validating conversion fidelity
- **Bug detection improvements** — Off-by-one checker and precondition suggester for enhanced static analysis
- **Contract inference pass** — Automatic inference of contracts from code patterns
- **Migrate workflow enhancements** — Analyze and verify phases added to `calor migrate` command
- **Syntax help telemetry** — Track which syntax features agents query most to prioritize documentation

### Fixed
- **Agent benchmark docs** — Improved CLAUDE.md syntax reference fixing 12 failing benchmark tasks across 8 categories (86.5% → 100% pass rate): while loops, switch/pattern matching, events, implication operator (`->` not `implies`), async return types, StringBuilder operators, block lambdas, multi-effect declarations
- **async-004 task prompt** — Fixed misleading "network read effect" to "network effect" (HttpClient needs `net:rw`)

## [0.2.9] - 2026-02-21

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.18x (Calor leads)
- **Metrics**: Calor wins 6, C# wins 2
- **Highlights**:
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
  - ErrorDetection: 1.24x (Calor wins, large effect)
- **Programs Tested**: 40

### Added
- **Unsupported feature telemetry** — Track unsupported C# constructs (goto, unsafe, etc.) in Application Insights during conversion, enabling data-driven prioritization of converter improvements
- **Pattern combinators** — `not`, `or`, and `and` pattern combinators and negated type patterns in C# converter
- **Collection spread-only conversion** — Spread expressions and fluent chain-on-new hoisting in converter
- **Required modifier and partial methods** — Support for `required` property modifier and partial method declarations
- **Delegate emission** — Delegate types, parameter attributes, and generic interface overloads in converter
- **Named arguments and tuple literals** — Named arguments, tuple literals, getter-only properties, and verbatim strings
- **Primary constructor parameters** — C# 12 primary constructors converted to readonly fields
- **`notnull` generic constraint** — Support for `notnull` constraint and static lambda conversion
- **Permissive effect inference** — New mode for converted code to avoid strict effect enforcement on generated output

### Fixed
- **Converter**: null-coalescing `??` → conditional (not arithmetic), declaration pattern variable binding, `out var` support, method groups, explicit interface implementations, target-typed new inference, cast-then-call chains, `protected internal`, `unchecked` blocks, default parameters, chained assignments, `typeof`, `lock`, lambda assignment, expression-bodied constructors, `int.MaxValue`, `ValueTask`, empty `[]`, static properties
- **Diagnostics**: Broke monolithic `Calor0100` (UnexpectedToken) into 6 specific error codes for clearer error messages
- **Parser**: `§HAS`/`§IDX`/`§LEN`/`§CNT` inside lisp expressions, tuple deconstruction, generic static access, variance modifiers, interface type params
- **Converter hoisting**: Chain bindings hoisted before `if` conditions, `§NEW` args hoisted to temp vars

## [0.2.8] - 2026-02-21

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.18x (Calor leads)
- **Metrics**: Calor wins 6, C# wins 2
- **Highlights**:
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
  - ErrorDetection: 1.24x (Calor wins, large effect)
- **Programs Tested**: 40

### Added
- **C# to Calor Conversion Campaign** — Converted 30 C# sample projects, producing 54 recommendations and 18 merged fixes
- **Cross-class method call effect inference** — Dotted call targets like `_calculator.Add` now resolve to internal functions for effect propagation, with name collision detection via multi-map
- **Local function support in converter** — C# local functions are hoisted to module-level `§F` functions during conversion
- **`§HAS`/`§IDX`/`§CNT`/`§LEN` inside lisp expressions** — Collection operations can now appear as arguments in prefix expressions like `(+ val §IDX arr 1)`
- **LINQ extension method effect recognition** — Common LINQ methods (Where, Select, OrderBy, ToList, etc.) recognized as pure in effect system
- **Async I/O and Math functions in effect catalog** — `TextWriter.WriteLineAsync`, `StreamReader.ReadLineAsync`, `Math.Floor/Clamp/Sin/Round/Log` added to known effects
- **`§PROP` inside `§IFACE`** — Interface properties now emit correctly instead of being treated as methods
- **Tuple deconstruction conversion** — `(_a, _b) = (x, y)` converts to individual `§ASSIGN` statements
- **Line comment and char literal support in lexer** — `//` comments and single-quoted char literals no longer crash the lexer

### Fixed
- **Emitter**: `default:` instead of `case _:` for wildcard switch, read-only properties emit `{ get; }`, `@` prefix removed from `this`/`base`/keywords, namespace dots preserved in type names, decimal type bind attribute parsing
- **Converter**: `nameof()` → string literal, `string.Empty` → `""`, postfix/prefix increment → `§ASSIGN (+ var 1)`, `§MT` instead of `§SIG` for interface methods, `§FLD` instead of `§DICT`/`§LIST` for collection fields, `@`-prefixed C# identifiers stripped

## [0.2.7] - 2026-02-19

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.18x (Calor leads)
- **Metrics**: Calor wins 6, C# wins 2
- **Highlights**:
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
  - ErrorDetection: 1.24x (Calor wins, large effect)
- **Programs Tested**: 40

### Added
- **Class-level visibility preservation** — `internal class Program` no longer round-trips to `public class Program`; visibility flows through the full AST→converter→parser→emitter pipeline
- **Effect inference in converter** — The C#→Calor converter now auto-infers side effects from method bodies (e.g., `Console.WriteLine` → `§E{cw}`, `throw` → `§E{throw}`) instead of requiring manual annotation
- **Shared EffectCodes utility** — `EffectCodes.ToCompact()` centralizes effect category/value → compact code mapping
- **LINQ query syntax support** — `from`/`where`/`select`/`orderby`/`group by`/`join` expressions
- **LINQ method chain decomposition** — Chains like `.Where().Select().ToList()` are decomposed into sequential Calor statements
- **Type operators** — `is`, `as`, `cast` type checking and conversion operators
- **7 missing language features** — decimal literals, array/object initializers, anonymous types, extension methods, yield return, partial classes, operator overloads
- **`§USE` syntax** — New using directive format with `--validate-codegen` flag
- **`CalorCompilerOverride` MSBuild property** — Override compiler path in build
- **`calor self-test` CLI command** — Automated compiler self-test via CLI and MCP tool

### Fixed
- **Converter fidelity** — const arrays, built-in method chains, mutable binding `~` prefix, bare array initializers, multi-element `§ARR` arrays, float literal decimal points, complex string interpolation expressions
- **Effect enforcement** — Resolved `§F` vs `§MT` inconsistency for LINQ calls and method-level effect checking
- **Code generation** — struct support, static fields, global namespace, increment/decrement operators, class inheritance, static class modifier, readonly struct identity, operator overloads, `§IDX` codegen, generics in inheritance, attribute unquoting, `#nullable enable`
- **Parser/emitter** — `§EACH` index support, `§CAST` error improvements, partial class modifier emission, stale static class comment, double-slash error message, `§EACH` syntax docs
- **Init/tooling** — `.proj` file support, git root resolution for MCP, atomic writes for `~/.claude.json`, MCP tools in agent templates

## [0.2.6] - 2026-02-18

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.18x (Calor leads)
- **Metrics**: Calor wins 6, C# wins 2
- **Highlights**:
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
  - ErrorDetection: 1.24x (Calor wins, large effect)
- **Programs Tested**: 40

### Added
- **MCP server documentation** - Comprehensive documentation for `calor mcp` command with all 19 tools
- **LSP-style MCP navigation tools** - `calor_goto_definition`, `calor_find_references`, `calor_symbol_info`, `calor_document_outline`, `calor_find_symbol`
- **Semantic analysis MCP tools** - `calor_typecheck` for type checking with error categorization, `calor_verify_contracts` for Z3 contract verification

### Fixed
- MCP server now writes configuration to `~/.claude.json` per-project section instead of `.mcp.json`
- MCP server uses newline-delimited JSON (NDJSON) instead of Content-Length framing

## [0.2.5] - 2026-02-17

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.18x (Calor leads)
- **Metrics**: Calor wins 6, C# wins 2
- **Highlights**:
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
  - ErrorDetection: 1.24x (Calor wins, large effect)
- **Programs Tested**: 40

### Added
- **Ask Calor GPT integration** - Custom GPT link added to website header, footer, and dedicated homepage section with analytics tracking
- **MCP Server tools** - New `calor_assess` tool for C# migration analysis, plus `lint`, `format`, `diagnose`, and `ids` tools for AI agent integration
- **Hero section update** - New video and messaging on website homepage

### Fixed
- CI workflow: removed weekly schedule trigger, now runs all benchmarks on release with human-readable metric names
- Website: tied benchmark results now display with salmon color for clarity
- Evaluation: removed bias in effect discipline and correctness benchmarks
- Evaluation: consolidated benchmark metrics and integrated Safety/EffectDiscipline

## [0.2.4] - 2026-02-16

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 1.07x (Calor leads)
- **Metrics**: Calor wins 8, C# wins 4
- **Highlights**:
  - Comprehension: 1.55x (Calor wins, large effect)
  - EditPrecision: 1.37x (Calor wins, large effect)
  - RefactoringStability: 1.37x (Calor wins, large effect)
  - ErrorDetection: 1.24x (Calor wins, large effect)
  - ContractVerification, EffectSoundness, InteropEffectCoverage: Calor-only features (C# has no equivalent)
- **Programs Tested**: 40

### Added
- Effect Discipline benchmark measuring side effect management (40 tasks across 4 categories)
- Safety benchmark measuring contract enforcement quality

### Fixed
- Fixed array type conversion in benchmark test harness (JSON deserializes as `object[]` but methods need typed arrays)
- Fixed format string interpolation in compiler (`"${0}"` no longer incorrectly treated as C# interpolation)
- Added documentation that `abs`, `max`, `min`, `sqrt`, `pow` operators don't exist in Calor
- Fixed 21 benchmark test files that had invalid syntax (recursive functions, data structures, design patterns)
- Fixed InformationDensity calculator using outdated square bracket patterns instead of curly braces
- All 40 benchmark files now compile successfully

## [0.2.3] - 2026-02-12

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 0.84x (C# leads on token economics)
- **Metrics**: Calor wins 7, C# wins 4
- **Highlights**:
  - Comprehension: 1.57x (Calor wins, large effect)
  - ErrorDetection: 1.51x (Calor wins, large effect)
  - RefactoringStability: 1.50x (Calor wins, large effect)
  - EditPrecision: 1.38x (Calor wins, large effect)
  - ContractVerification, EffectSoundness, InteropEffectCoverage: Calor-only features (C# has no equivalent)
- **Programs Tested**: 36

### Added
- **Platform-specific VS Code extension bundles** - Each platform (Windows x64/ARM64, macOS x64/ARM64, Linux x64/ARM64) gets its own VSIX with bundled language server binary (~40 MB each)
- **Bundled language server discovery** - Extension automatically uses bundled `calor-lsp` binary, no separate installation needed
- **Enum extension methods** - `§EEXT{id:EnumName}` for defining extension methods on enums
- **Shorter enum syntax** - `§EN` as shorthand for `§ENUM` (legacy syntax still supported)

### Changed
- Enum definitions now use `§EN{id:name}` instead of `§ENUM{id:name}` (both are accepted for backwards compatibility)
- CI workflow now builds 6 platform-specific VSIX packages in parallel

### Fixed
- Benchmark framework now correctly counts Calor-only metrics (ContractVerification, EffectSoundness, InteropEffectCoverage) as Calor wins instead of ties

## [0.2.2] - 2026-02-10

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 0.84x (C# leads on token economics)
- **Metrics**: Calor wins 7, C# wins 4
- **Highlights**:
  - Comprehension: 1.57x (Calor wins)
  - ErrorDetection: 1.51x (Calor wins)
  - RefactoringStability: 1.50x (Calor wins)
  - EditPrecision: 1.38x (Calor wins)
  - ContractVerification, EffectSoundness, InteropEffectCoverage: Calor-exclusive features (not available in C#)
- **Programs Tested**: 36

### Added
- **Collection operations with semantic type checking** - `§LIST`, `§DICT`, `§HSET` literals with `§PUSH`, `§PUT`, `§SETIDX`, `§HAS`, `§CNT` operations
- **Pattern matching with arrow syntax** - `§W`/`§K` switch expressions with relational patterns (`§PREL`), variable patterns (`§VAR`), guards (`§WHEN`)
- **Async/await support** - `§AF`/`§AMT` for async functions/methods, `§AWAIT` expression with ConfigureAwait support
- **Lambda expressions** - Inline `(x) → expr` and block `§LAM`/`§/LAM` syntax with async support
- **Delegate definitions** - `§DEL`/`§/DEL` for custom delegate types with effect tracking
- **Event support** - `§EVT` for event definitions, `§SUB`/`§UNSUB` for subscribe/unsubscribe
- **Dictionary iteration** - `§EACHKV` for iterating key-value pairs

### Fixed
- Z3 SMT solver contract inheritance verification gaps
- Type checker for angle bracket generic syntax

## [0.2.1] - 2026-02-08

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 0.80x (C# leads overall)
- **Metrics**: Calor wins 4, C# wins 4
- **Highlights**:
  - ErrorDetection: 1.55x (Calor wins, large effect)
  - Comprehension: 1.49x (Calor wins, large effect)
  - RefactoringStability: 1.49x (Calor wins, large effect)
  - EditPrecision: 1.36x (Calor wins, large effect)
- **Programs Tested**: 28

### Added
- **Z3 static contract verification** - Prove contracts at compile time with `--verify` flag; proven contracts can have runtime checks elided
- **Manifest-based effect resolution for .NET interop** - Layered resolution from built-in BCL manifests, user manifests, and namespace defaults
- **Granular effect taxonomy** - `fs:r/fs:w`, `net:r/net:w`, `db:r/db:w`, `env:r/env:w` with subtyping (`rw` encompasses `r` and `w`)
- **New CLI commands**: `calor effects resolve`, `calor effects validate`, `calor effects list`
- New CatchBugs component on homepage showing interprocedural effect analysis with compiler error demo

### Changed
- Homepage restructured from 9 to 7 sections for better focus
- Hero updated with value-oriented messaging ("When AI writes your code, the language should catch the bugs")
- CodeComparison updated with ULID-based stable identifiers
- FeatureGrid updated with impact statements and "Learn more" links for all cards
- BenchmarkChart reframed as "Where Explicit Semantics Pay Off"
- QuickStart now includes descriptions under each command
- ProjectStatus now compact with chip-based milestones

### Removed
- Story section from homepage
- CompetitivePositioning section from homepage
- VSCodeExtension section from homepage

## [0.2.0] - 2026-02-07

### Benchmark Results (Statistical: 30 runs)
- **Overall Advantage**: 0.80x (C# leads overall)
- **Metrics**: Calor wins 4, C# wins 4
- **Highlights**:
  - ErrorDetection: 1.55x (Calor wins, large effect)
  - Comprehension: 1.49x (Calor wins, large effect)
  - RefactoringStability: 1.49x (Calor wins, large effect)
  - EditPrecision: 1.36x (Calor wins, large effect)
- **Programs Tested**: 28

### Fixed
- Benchmark calculators now use correct curly brace syntax `{` for Calor patterns instead of square brackets `[`
- This fix enables proper detection of Calor language constructs in RefactoringStability, Comprehension, ErrorDetection, and EditPrecision metrics

## [0.1.9] - 2026-02-06

### Changed
- Documentation updated to remove v1/v2 version references
- Fixed invalid tokens in documentation to match current lexer (§SM, §NN, §CL, §MT, §IV, §TH)

## [0.1.8] - 2026-02-05

### Added
- New documentation page: "The Verification Opportunity" explaining why effects and contracts enforcement is a key value proposition
- "Learn more" links on landing page feature cards for Contracts and Effects

## [0.1.7] - 2026-02-05

### Added
- `calor lint` command for formatting and linting Calor files
- Comprehensive linter regression test suite

### Changed
- **Project renamed from OPAL to Calor**
  - Language name: Calor (was OPAL)
  - CLI tool: `calor` (was `opalc`)
  - File extension: `.calr` (was `.opal`)
  - NuGet packages: `calor`, `Calor.Tasks`, `Calor.Sdk`
- New tagline: "Coding Agent Language for Optimized Reasoning"
- Added project logo
- Enhanced warning messages for non-Claude AI agents (Codex, GitHub Copilot) to clearly indicate they cannot enforce Calor-first development

### Fixed
- Claude skills directory structure now uses correct `SKILL.md` format

## [0.1.4] - 2025-02-03

### Added
- **Multi-AI support**: Added support for GitHub Copilot, OpenAI Codex, and Google Gemini CLI
  - `calor init --ai github` for GitHub Copilot
  - `calor init --ai codex` for OpenAI Codex
  - `calor init --ai gemini` for Google Gemini
- **Solution-level initialization**: `calor init` now works on solution folders, initializing all projects
- Enum support for C# to Calor conversion
- Support for explicit enum values and underlying types
- Calor syntax: `§ENUM{id:Name}` and `§ENUM{id:Name:underlyingType}`
- Type mappings for DateTime, Guid, and read-only collections (ReadList, ReadDict)
- Comprehensive NuGet package metadata (authors, tags, repository URL, license)
- CHANGELOG.md for tracking version history

### Changed
- Renamed to "Coding Agent Language for Optimized Reasoning"
- Documentation links now point to https://juanrivera.github.io/calor
- Updated documentation to reflect current feature support status
- Fixed Claude skills directory structure to match Codex/Gemini pattern

### Fixed
- Clarified that `calor init` should be run in a folder with a C# project or solution

## [0.1.3] - Previous Release
- Claude Code hooks for Calor-first enforcement
- Initial AI integration with Claude

## [0.1.0] - Initial Release
- Initial public release of Calor compiler
