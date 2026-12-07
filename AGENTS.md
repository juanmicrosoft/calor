# AGENTS.md — Calor Compiler
<!-- Generated from CLAUDE.md by `calor self-check docs --fix`. Edit CLAUDE.md, not this file. -->

Calor is a DSL designed for AI agents that compiles to C# on .NET 10. The compiler lives in `src/Calor.Compiler/` and is packaged as the `calor` global tool. Version is tracked in `Directory.Build.props` (check there for the current version; do not trust a number written in docs).

## Build & Test

```bash
dotnet build          # Build all projects
dotnet test           # Run all tests
dotnet test --filter "FullyQualifiedName~ClassName"  # Run specific tests
```

- .NET 10 SDK required (pinned in `global.json` to 10.0.100, rollForward: latestMinor)
- `TreatWarningsAsErrors` is enabled globally — fix all warnings before committing
- GPG signing workaround (1Password agent): `git -c commit.gpgsign=false commit -m "message"`

### Run Tests Locally

The lanes below separate current semantics from historical replay. See the [Corpus Submodules](#corpus-submodules-round-trip-harness)
section below for **which** projects touch `bench/corpus/`.

**First-time setup (once per clone).** `Calor.Verification.Tests` links
against `Microsoft.Z3` native binaries that are gitignored per platform.
Any build that touches the compiler project hard-errors with
`missing Z3 asset` until the download script runs:

```bash
src/Calor.Compiler/scripts/download-z3.sh    # or .ps1 on Windows
```

**Corpus-independent lane** (no submodules required):

```bash
dotnet test tests/Calor.Compiler.Tests/ --filter "Category!=HistoricalReplay&Category!=CorpusRequired"
dotnet test tests/Calor.Conversion.Tests/   # C# → Calor snapshots
dotnet test tests/Calor.Semantics.Tests/    # binding/semantic analysis
dotnet test tests/Calor.Verification.Tests/ # Z3 contract verification
dotnet test tests/Calor.Enforcement.Tests/  # effects/taint
```

Other corpus-independent projects are also fast-lane candidates —
`Calor.LanguageServer.Tests`, `Calor.Ids.Tests`, `Calor.Tasks.Tests`,
`Calor.ILAnalysis.Tests`, `Calor.Experimental.Tests`, `Calor.Performance.Tests`
— the five above are the routinely-touched core.

Corpus-dependent ratchet cases in `BinderIncompleteRatchetTests` and
`Calor0425CorpusLedgerTests` report skips on a bare clone.
`Calor0270CorpusVolumeTests` marks actual-source acceptance with
`Category=CorpusRequired` and fails explicitly when its inputs are missing.
The command above excludes that category and historical replay; it is not a
full compiler-suite result. To iterate on a single class, use:
`dotnet test --filter "FullyQualifiedName~ClassName"`.

**Historical PP-E1 exact replay** (separate from current-compiler semantics):

```bash
python3 scripts/test_ppe1_historical_replay.py
python3 scripts/ppe1_historical_replay.py
```

Requires Python 3.12+, the .NET 10 SDK, verified Z3 assets from the setup above,
NuGet restore access (or cached locked packages), and Git history containing
`72d060f400b5787ba4ec11cb4dd8860c95173da3` (fetch full history on a shallow clone).
The runner archives that recorded compiler commit into a disposable temporary
directory, restores its locked dependencies, builds its original compiler and
test, and requires exactly one passing exact-recomputation result. It checks the
current frozen fixture, ramp and analysis bytes against that commit, and compares
the final immutable release ledger without changing its `measuredCommit`.
Historical demand evidence comes from the same pinned tree, not today's corpus.
No existing compiler binary, active-syntax copy or regenerated ledger is accepted.
Missing prerequisites, changed inputs, test failures and skipped/empty runs fail.
Both nested .NET launches disable node reuse, persistent build servers and shared
compilation. The outer test uses the shared process capture helper with a 20-minute
deadline covering root exit and stdout/stderr EOF, including inherited pipes.

The unfiltered compiler suite invokes this runner through
`PpE1LedgerMatchesRecomputation`; the full compiler CI shards already fetch full
history and bootstrap verified Z3. The fast command above explicitly excludes
this historical category, so it is **not** a full compiler-suite result.
Current-compiler semantic replay uses separate active-syntax fixtures and cannot
replace this historical check. Neither command reruns paid epochs or token collection.

**Historical ledgers/baselines and current regressions:**

```bash
python3 scripts/test_registered_ledger_historical_replay.py
python3 scripts/registered_ledger_historical_replay.py key
python3 scripts/registered_ledger_historical_replay.py corpus
python3 scripts/registered_ledger_historical_replay.py demand
python3 scripts/registered_ledger_historical_replay.py formatter
python3 scripts/registered_ledger_historical_replay.py binder
dotnet test tests/Calor.Compiler.Tests/ --filter "FullyQualifiedName~EffectResolverKeyLedgerTests|FullyQualifiedName~Calor0425CorpusLedgerTests|FullyQualifiedName~HigherOrderDemandLedgerTests|FullyQualifiedName~LosslessFormattingTests|FullyQualifiedName~BinderIncompleteRatchetTests"
```

The five historical checks have the same prerequisites and process deadline as
PP-E1, plus initialized corpus submodule object stores containing their recorded
commits. They never fetch missing history. Each runner archives its recorded
compiler and each recorded submodule commit from Git objects, not from current
worktree files or active mirrors. It compares the final immutable ledger bytes
against the original landing commit, then requires exactly one executed passing
original test. Missing history, submodule objects, native assets or result files,
attempted regeneration and skipped/empty results fail.

The original test names remain `Category=HistoricalReplay` obligations.
`CurrentCompiler_*` tests compare today's compiler against ordinary fixtures in
`tests/TestData/Effects/*-current-expectations.json` and
`tests/TestData/Formatting/formatter-current-expectations.json`; these have no historical
`measuredCommit` or provenance seals. Per-subject counts, denominators, named
exclusions and binding causes are exact, and the original floors still apply.
The current corpus test executes all 364 CLI module cross-checks on every run
and compares every CLI field; it does not reuse recorded CLI results.
Historical shape and gate tests continue to read the original ledgers.
The demand D-A replay retains the original compiler's exact first-error codes.
Its separate current fixture pins all 952 logical subjects, the same 52 excluded
files and their current first errors. Source-ID rejection now precedes the older
closer/effect errors in 31 intentionally obsolete MCP inputs. Active mirrors do
not add subjects; no historical ledger is regenerated.
The formatter replay uses the compiler and active inputs from the baseline's
original producing commit. Its isolated Git index lists that commit's exact
tracked paths, not build outputs or today's mirrors. The separate current test
still checks every transformation's token stream, generated C#, public API,
comments and idempotence. Its 39 additional successful transformations are 35
latency L3 modules, three benchmarks using a `base` parameter, and the verbatim
identifier snapshot. Reserved identifiers now emit with `@` escaping; the
original 704-success baseline stays unchanged.
The binder conversion replay uses compiler `7daf2bc99` and preserves both the
original source-coverage artifact and aggregate baseline. The live conversion
test retains all 364 exact original source/coverage/loss/success/count records.
Only serialized diagnostic identities use separate ordinary expectations in
`tests/TestData/Binding/binder-current-diagnostic-sites.json`: every code, message,
offset, line, column and actual serialized span text is explicit, for all 2,248
raw errors and 115 propagated errors. Source-ID removal changes offsets, columns,
candidate identity URIs and 14 raw span texts; counts and codes do not change.
Two existing zero-offset recovery spans still slice incidental module-header
text, not mapped native C# sites. These are pinned as observed, not promoted to
source-coverage evidence. `CALOR_UPDATE_BINDER_BASELINE` cannot update conversion
artifacts, and the historical replay rejects it.

**Full-corpus lane** (adds ~500 MB and a few minutes; needed to unskip
`BinderIncompleteRatchetTests`):

```bash
git submodule update --init
dotnet test tests/Calor.Compiler.Tests/    # scope to the project that needs corpus
```

`dotnet test` at repo root is much broader — it sweeps every test project
the solution references (LSP, tasks, IL analysis, evaluation, etc.), which
takes noticeably longer than the fast lane and covers surfaces most PRs
don't need. Prefer scoped `dotnet test tests/<Project>/` invocations, or
run everything at once when preparing a release.

**Round-trip harness lane** (slowest — ~30 min end-to-end; matches the
`roundtrip-verification` CI job):

```bash
git submodule update --init
dotnet run --project tools/Calor.RoundTrip.Harness -- run --all
```

`run --all` iterates every project in `ProjectConfigs.KnownProjects`
(`Synthetic`, `Synthetic2`, `MediatR`, `Serilog`, `FluentValidation`)
against the vendored `bench/corpus/` corpus. Pass a single project name
(`run MediatR`) to shrink the loop while debugging a specific regression.

### Corpus Submodules (round-trip harness)

`.gitmodules` pins three real-world C# corpora under `bench/corpus/`:
`MediatR`, `serilog`, and `FluentValidation`. `git clone` does **not**
auto-init them — CI opts them in per job (`grep -n submodules:
.github/workflows/test.yml` to find the current call sites; the `test`,
`roundtrip-verification`, and the `compiler` shard of `remaining-tests` are
the jobs that need them today).

Init them on a fresh clone (needed for the round-trip harness under
`tools/Calor.RoundTrip.Harness/`, the `roundtrip-verification` CI job when
run locally, or the `corpus-binder-ratchet` leg):

```bash
git submodule update --init   # first clone
git submodule update          # refresh pinned SHAs after main advances
```

The three pinned submodules are flat (no nested submodules of their own),
so `--recursive` is unnecessary here. CI passes it as a safe default.

The three corpora add ~500 MB to a fresh clone; skip them if you are only
running the unit-test lane.

**Which tests need submodules?** The round-trip harness, current source
acceptance in `Calor0270CorpusVolumeTests`, and corpus cases in
`Calor0425CorpusLedgerTests` and `BinderIncompleteRatchetTests` read
from `bench/corpus/`. `BinderIncompleteRatchetTests` uses
`Skip.IfNot(subjects.All(Directory.Exists), "corpus submodules not
initialized")` to skip cleanly on a bare clone.
The corpus-independent command above excludes required source acceptance.
The unfiltered compiler suite requires initialized submodules.
`Calor.Conversion.Tests`,
`Calor.Semantics.Tests`, `Calor.Verification.Tests`,
`Calor.Enforcement.Tests`, and `Calor.Evaluation` do not touch
`bench/corpus/` at all.

Dev/CI parity: corpus tests can be green in CI while failing locally on a
fresh clone. `git submodule update --init` on the outer repo is the fix.

Origin: 2026-08-18 test-suite audit, finding F8 / recommendation R4
(`docs/plans/2026-08-18-test-suite-audit.md`).

### Test Projects

| Project | What it covers |
|---------|---------------|
| `Calor.Compiler.Tests` | Lexer, parser, emitter, analysis unit tests |
| `Calor.Conversion.Tests` | C# → Calor snapshot-based conversion tests |
| `Calor.Evaluation` | Runtime evaluation and execution |
| `Calor.Semantics.Tests` | Binding and semantic analysis |
| `Calor.Verification.Tests` | Z3 contract verification |
| `Calor.Enforcement.Tests` | Effect enforcement and taint analysis |

Tests use **xUnit**. Conversion tests are snapshot-based (golden files in `TestData/`).

## Architecture — Compilation Pipeline

### Calor → C# (compilation)

```
Source → Lexer → Tokens → Parser → AST → Binder → BoundTree → Analysis → CSharpEmitter → C#
                                                      ↓
                                              Bug patterns, contracts,
                                              effects, verification (Z3)
```

### C# → Calor (migration)

```
C# Source → Roslyn Parse → SyntaxTree → RoslynSyntaxVisitor → AST → CalorEmitter → Calor
                                              ↓
                                     Unsupported features →
                                     CSharpInteropBlockNode (raw C# preserved)
```

### Key Files (with approximate line counts)

| File | Lines | Role |
|------|-------|------|
| `Parsing/Lexer.cs` | 1,400 | Tokenizer — keywords, literals, counted raw frames |
| `Parsing/Parser.cs` | 8,900 | Recursive descent parser → AST |
| `Ast/AstNode.cs` | 480 | IAstVisitor / IAstVisitor\<T\> interfaces (~236 methods each) |
| `Ast/*.cs` | 29 files | AST node classes organized by feature |
| `Binding/Binder.cs` | 520 | Two-pass binding: symbol registration + body binding |
| `Binding/BoundNodes.cs` | 500 | Bound tree nodes, VariableSymbol, FunctionSymbol |
| `CodeGen/CSharpEmitter.cs` | 4,600 | IAstVisitor\<string\> — generates C# from AST |
| `Migration/RoslynSyntaxVisitor.cs` | 6,500 | CSharpSyntaxWalker — converts C# → Calor AST |
| `Migration/CalorEmitter.cs` | 2,800 | IAstVisitor\<string\> — generates Calor from AST |
| `Migration/FeatureSupport.cs` | 810 | Feature support registry for C# → Calor migration |
| `Ids/IdScanner.cs` | 330 | IAstVisitor — scans/validates node IDs |
| `Verification/ExpressionSimplifier.cs` | 1,400 | IAstVisitor\<T\> — simplifies expressions for Z3 |
| `Analysis/BugPatterns/Patterns/` | dir | Checkers: div-by-zero, null-deref, off-by-one, overflow, index-OOB |
| `Diagnostics/Diagnostic.cs` | — | All diagnostic codes (Calor0001–Calor1399) |

All paths relative to `src/Calor.Compiler/`.

## Calor Syntax Quick Reference

Block structure is **indentation-only** (2 spaces per level, Python-style).
Use lowercase keywords, infix expressions with C# precedence, and ordinary calls.
Section tags, typed-literal prefixes and block/call/lambda closer tags are retired.

```calor-fragment
module Name Namespace                 File label and optional CLR namespace
func name public (int:x) → int         Function with inline signature
let int:name = value                  Immutable binding
var int:name = value                  Mutable binding
set name value                        Assignment
for i from 1 to 100 step 1             Counted loop
if condition                          If (body indented)
else if condition                     Else-if (at parent column)
else                                  Else (at parent column)
object.Method(argument)               Method call
! cw                                  Declaration effect row (standalone ! = pure)
(int:x | (# >= 0))                    Precondition: parameter refinement (# is the value)
=> expression                         Postcondition
invariant expression                  Invariant
```

The file label is not a CLR namespace or static container. Omit the namespace for
the global namespace; use a nested `module Name` for a named static container.
Effect rows and contract headers precede the first body statement.
Public/protected callable boundaries require an own row (`!` for Pure).
Private/internal bodies infer theirs and reject own annotations. Callback
parameter and return types retain explicit rows; `! unknown` is not permission
to invoke them.

Example (complete fenced `calor` programs starting with `module` are parse-checked
by `calor self-check docs`):

```calor
module FizzBuzz
  func Main public () → void
    ! cw
    for i from 1 to 100 step 1
      if i % 15 == 0
        System.Console.WriteLine("FizzBuzz")
      else if i % 3 == 0
        System.Console.WriteLine("Fizz")
      else
        System.Console.WriteLine(i)
```

**Types and literals:** use C# type spellings (`int`, `string`, `int[]`, `string?`)
and bare literals (`42`, `"hello"`, `true`, `3.14`). Runtime string holes use
`${expression}`; escape a literal hole as `\${text}`.

Declaration IDs never appear in active source. Tools maintain them in the
per-project `.calor/ids.json` sidecar; commit it alongside source. Build and
project tools synchronize active inputs automatically. Use identity-aware
rename and move tools; plain-text reconciliation rejects ambiguous matches.

## Adding New AST Nodes — Checklist

1. **Node class** in `Ast/` with `Accept(IAstVisitor)` and `Accept<T>(IAstVisitor<T>)` methods
2. **Visitor interfaces** — add `Visit` methods to both `IAstVisitor` and `IAstVisitor<T>` in `Ast/AstNode.cs`
3. **All visitors** — implement in every IAstVisitor implementer:
   - `CodeGen/CSharpEmitter.cs` (C# generation)
   - `Migration/CalorEmitter.cs` (Calor generation)
   - `Ids/IdScanner.cs` (ID scanning)
   - `Verification/ExpressionSimplifier.cs` (Z3 simplification)
4. **Lexer** — add token kind in `Parsing/Token.cs` (update `IsKeyword` range), add keyword to dictionary in `Parsing/Lexer.cs`
5. **Parser** — add to `ParsePrimaryExpression` switch + `IsExpressionStart()` (for expressions) or `ParseStatement` dispatch (for statements)
6. **C# converter** — add switch cases and conversion methods in `Migration/RoslynSyntaxVisitor.cs`
7. **Feature registry** — add entry in `Migration/FeatureSupport.cs`

### Critical Parser Patterns

- **`ParseAttributes()`** already splits on `:` into `_pos0`, `_pos1`, etc. — **never re-split** `attrs["_pos0"]` on `:`
- **`IsExpressionStart()`** must include all new expression token kinds — otherwise binding initializers silently fail to parse
- **Native declarations** use the existing indentation and signature readers; do not introduce section tags or structural closers
- **`ParseValue()`** handles `*` for pointer types and `[,]` for multi-dimensional array types

## Key Conventions

- **Visitor pattern everywhere** — every AST node has `Accept` methods; all tree operations implement `IAstVisitor` or `IAstVisitor<T>`
- **CSharpInteropBlockNode** — converter-only preservation of unsupported C#, with a reason marker and exact payload bytes; do not teach or handwrite passthrough. Preservation is not native support or effect enforcement
- **MemberPreprocessorBlockNode** — wraps class members in conditional `#if` blocks; native `pp condition`, `pp elif condition` and `pp else` branches have indented bodies
- **VariableSymbol.IsParameter** — distinguishes function parameters from locals; used by analysis passes
- **BoundCallExpression.Target** is a `string` — call-target names alone are not nullability proof facts
- **Absence and failure** use existing .NET nullable types (`string?`, `int?`, `null`) and exceptions (`throw`, `try`, `catch`); third-party generic types use ordinary generic type references
- **Diagnostic codes** — Calor0001–0099 (lexer), 0100–0199 (parser), 0200–0299 (semantic), 0300–0399 (contracts), 0400–0499 (effects), 0500–0599 (patterns), 0600–0699 (API strictness), 0700–0799 (semantics version + contract verification results), 0800–0899 (ID validation), 0900–0999 (dataflow/bug patterns/taint), 1000–1099 (codegen/interop), 1100–1199 (refinements/obligations), 1200–1299 (experimental), 1300–1399 (CLI: lint findings and command-level errors)

## Project Layout

```
src/
  Calor.Compiler/        Core compiler, CLI tool (calor)
  Calor.Runtime/         Runtime support for generated C#
  Calor.LanguageServer/  LSP server for IDE integration
  Calor.Sdk/             Public SDK for programmatic compilation
  Calor.Tasks/           MSBuild task integration
tests/
  Calor.Compiler.Tests/  Compiler unit + integration tests
  Calor.Conversion.Tests/ C# ↔ Calor snapshot tests
  Calor.Evaluation/      Runtime evaluation tests
  Calor.Semantics.Tests/ Semantic analysis tests
  Calor.Verification.Tests/ Z3 verification tests
  Calor.Enforcement.Tests/  Effect enforcement tests
  TestData/              Golden files for snapshot testing
tools/
  Calor.RoundTrip.Harness/ Round-trip verification tool
samples/                 Example Calor programs
docs/                    Syntax reference, guides, philosophy
editors/                 VSCode extension
```

## Writing for the public surface

`CHANGELOG.md`, `website/content/**`, and GitHub release notes are written **as if
speaking to a computer science college student**. Internal artifacts — `docs/plans/`,
`docs/design/`, PR bodies, review records, code comments — stay technical and precise.

An earlier version of this rule said "a high schooler must understand it", and it
backfired: avoiding every technical term produced *longer, harder* prose. "The step that
works out what every name refers to" is worse than **name binding**. Circumlocution is the
thing to avoid, not vocabulary.

- **Use the standard term** when one exists: binding, parser, AST, diagnostic, type
  checker, submodule, CI. Do not paraphrase it away.
- **Explain Calor's own vocabulary** briefly on first use — effect rows, `Calor0410`,
  the row charge, laundering, a ledger. One clause, not a paragraph.
- **Short sentences, active voice, lead with what changed.** Split any sentence carrying
  three subordinate clauses.
- **Numbers, not adjectives**: "40 of 60 modules" beats "most modules".
- Simpler language never means vaguer claims. Say plainly when a result is unproven,
  underpowered, or an upper bound.

Test: would a second-year CS student skim the entry and know what changed and whether it
affects them?

## Working a milestone (agents)

These rules come from the 0.31 audit (2026-12-06). They bind any agent driving a milestone.

- **Decisions belong to whoever made them.** Never post a comment headed "Maintainer decision",
  and never record an approval or acceptance in the maintainer's voice, even under a standing
  delegation. When a choice is yours under delegation, write "Agent proceeding on default: …"
  with the reason. Spend, releases, outreach, repository settings and irreversible steps are
  never yours: ask once, state the default you will take, and continue with other work.
- **Ask on day one.** Before the first PR, list every maintainer decision the milestone needs in
  one comment on its epic, each with a recommended default. Do not park finished PRs behind a
  question you could have asked up front.
- **Start the longest clock first.** Anything with a calendar wait (consecutive green days, a
  published package, a reply from outside) starts before work that only needs CI.
- **Product before process.** Do not add a registry, ledger, seal, annex entry or guard unless an
  issue asks for it. Record a rerun or continuation as one line in the existing record.
- **Pilot before a registered measurement.** Run a small unregistered live batch through the
  real agent path first; a null-agent preflight makes no model call and cannot find sandbox,
  network or transcript-parsing defects. New registrations should let an invalid trial retry or
  exclude its own slot, resume instead of restarting from slot 1, and treat a heuristic check as
  a flag for review when the sandbox itself denied nothing. Existing registrations keep their
  rules.
- **Small PRs that do not collide.** One issue per PR. Record test-count changes as a fragment
  in `eng/test-manifest.d/` (see its README), not by editing `eng/test-manifest.json`. Keep
  docs-only changes in their own PR: CI skips the coverage and mutation job for them.
- **CI on the PR is the acceptance check**, not a local evidence bundle or a self-review round.
- **A scheduled job that is red two days running gets an issue** naming the failing step.

## Evidence and review records

`docs/plans/evidence/` is archived (#1584) on orphan branch `evidence/archive-2026-10`; only its
README stays on `main`, and `EvidenceTreeGuardTests` fails if anything else is added there. Do not
write evidence into the repository: put review rounds and verdicts in the PR body, large run
outputs in workflow artifacts, and inputs a test reads in `tests/TestData/` as ordinary fixtures
(no hash seals or amendment steps).

## Benchmarks

Benchmarks live in `benchmarks/`. When writing or modifying benchmarks, ensure they are **not biased towards Calor** — benchmarks must be fair and representative comparisons.

## Dependencies

- **Microsoft.CodeAnalysis.CSharp 5.12.0** — Roslyn, for C# parsing in the migration pipeline (parses C# 15; parsing does not imply native conversion)
- **System.CommandLine 2.0.0-beta4** — CLI argument parsing
- **Z3 4.15.7** — SMT solver for contract verification (custom ARM64 build)
