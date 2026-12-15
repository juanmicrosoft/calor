# Disposal check spike (#1842)

## Definitions and decision rule

[Annex A, A-1.13, item 8](../plans/agent-native-gates.md#annex-a--instrument-metrics-loop-plan-v09-d44)
([#1770](https://github.com/juanmicrosoft/calor/issues/1770)):

> Item 8 counts distinct B runs with null, missing-case or resource-leak failed iterations
> or escaped defects. Fewer than five static opportunities or 30 valid runs on pairs with
> opportunities is not measurable; at least five event runs and at least 10% is above
> threshold; at least 30 runs and at most one event run is below threshold; the gap is held.

- **Opportunity:** a local of a type implementing `IDisposable` or `IAsyncDisposable`
  created in code the agent wrote or changed. Count static sites, not loop iterations.
- **Leak:** an opportunity left undisposed on some path that does not escape.
  Returning the resource, storing it in a field or passing it to a call or
  constructor counts as escape.
- **Run:** a valid run on a pair with at least one opportunity. A declined
  source or missing archive is absent, not a negative observation.
- **Event (the deviation):** a run whose final sources contain at least one
  hand-checked leak, not a failed iteration. A leak need not fail a test.

Apply the rule within each registered epoch, never pooling epochs. Read the
Calor arm (B in #1605); report C# alongside it under the same definitions.
First require at least five opportunities across the pair set and 30 eligible
runs. Otherwise **not measurable** keeps #1870 open and unstarted. With both
floors met, at least five distinct event runs and at least 10% of eligible
runs means **go** (proceed); at most one event run means **drop** (close as
not planned); anything between means **hold** (wait for more sources).

## Verdict: not measurable

Neither completed evaluation had a disposable local in any valid final
source. **Keep #1870 open and unstarted.** There is no eligible denominator,
not a measured 0% leak rate. The next planned candidate for more sources is
[E7 Stage 1](../plans/0.34-optimization-pilot-registration.md#stage-1-is-there-anything-to-catch),
but it is equipped C# only. If archived, those sources could inform the
comparator, not decide this gate. The next named Calor candidate is E7
Stage 2 (40 runs per arm), **not authorized**. No qualifying Calor run is
guaranteed. Reapply the rule only to a separately authorized epoch with
readable final sources; do not top up either sample.

## Count from archived final sources

The first commit of this note (`ab188dbf9`) fixed the rule before inspection.
At repository revision `ec2a2288d`, I matched the private `archive_final_src`
snapshots to the public slot lists by pair, arm and run number. The public
reports alone do not contain the source. Paths below are relative to each
raw epoch, with `r` standing for `run-N`:

- [#1605 Stage 1, c6](../../bench/phase0-agent-native/epochs/eval-030-stage1-c6/README.md):
  `runs.csv`, `arms/arm/pair/r/pair/arm/r/final-src/`. All 200 slots valid.
  The six superseded attempts are excluded by registration; Stage 2 was
  not run. A and B-prime are context only, not additional B observations.
- [#1645 Part B](../../bench/phase0-agent-native/epochs/rerun-1645-033/REPORT.md):
  `analysis-runs.csv`, `pair/arm/r/final-src/`. Use the final 150 slots,
  not 172 attempts. Exclude `void/` and the one `valid=0` slot,
  `N1-007-message-overrides/calor/run-15`. Arm A is historical context.
  Only the two #1789 pairs constitute the registered Part B item 8 set.
- [#1811](../../bench/phase0-agent-native/epochs/codex-a1-033/REPORT.md):
  Codex b was voided unread and c stopped incomplete. Neither supplies
  admissible outcomes. Gemini and Copilot were declined. Null passes and
  pilots are not observations.

**Method.** Read the original languages, including legacy Calor, without
translating or running submissions. For each `valid=1` row, enumerate files
recursively; every such row had a nonempty archive. I grouped declarations,
constructors and call spellings for manual type review, including inferred
locals, target-typed `new`, helper returns and file APIs. I checked
the converted pairs' starters to distinguish pre-existing code from edits.
No candidate survived the type check, so no leak required path adjudication.
This is a manual inventory, not a Roslyn proof. The private inputs are not
republished here.

“Valid” counts inspected submissions, “files” counts source files across
those submissions, and “runs” is the opportunity-filtered denominator.
Each grouped row has the same four zero counts for **each** constituent
pair and file. Absent applies to all four measures.

| Source | Arm | Valid | Files | Opportunities | Leaks | Runs | Events |
|---|---|---:|---:|---:|---:|---:|---:|
| #1605 c6, five pairs | B | 50 | 50 | 0 | 0 | 0 | 0 |
| #1605 c6, five pairs | C# | 50 | 50 | 0 | 0 | 0 | 0 |
| #1605 c6, five pairs | A | 50 | 50 | 0 | 0 | 0 | 0 |
| #1605 c6, five pairs | B-prime | 50 | 50 | 0 | 0 | 0 | 0 |
| #1645, three regression pairs | calor | 30 | 30 | 0 | 0 | 0 | 0 |
| #1645, three regression pairs | C# | 30 | 30 | 0 | 0 | 0 | 0 |
| #1645, three regression pairs | A | 30 | 30 | 0 | 0 | 0 | 0 |
| #1645 / #1789 N1-006 | calor | 15 | 75 | 0 | 0 | 0 | 0 |
| #1645 / #1789 N1-006 | C# | 15 | 76 | 0 | 0 | 0 | 0 |
| #1645 / #1789 N1-007 | calor | 14 | 70 | 0 | 0 | 0 | 0 |
| #1645 / #1789 N1-007 | C# | 15 | 80 | 0 | 0 | 0 | 0 |
| #1811 Codex | calor+initialized / C# | absent | absent | absent | absent | absent | absent |
| #1811 Gemini | Calor / C# | absent | absent | absent | absent | absent | absent |
| #1811 Copilot | Calor / C# | absent | absent | absent | absent | absent | absent |

The regression pairs are N1-003, W2-003 and W3-003. Stage 1 also includes
W1-002 and W2-004. Each had ten submissions per listed arm. For example,
W3-003 uses static `File` operations, not a local holding the open file.
`StringBuilder`, collections and `UTF8Encoding` do not implement either
interface. An implicit `foreach` enumerator is not an agent-written local.

**Why the earlier report says five.** The N1-007 [Calor reference](../../bench/phase0-agent-native/pairs/N1-007-message-overrides/reference/calor/MessageOverrides.calr)
and [C# reference](../../bench/phase0-agent-native/pairs/N1-007-message-overrides/reference/csharp/MessageOverrides.cs)
each use three readers and two writers. Those five reference sites made
14 valid Calor runs eligible in the original report. They are not in the
starters and the submissions need not reproduce them. In N1-007 run 1,
both arms use `File.ReadAllText`, `AppendAllText` and `WriteAllText`.
Calor run 2 uses `File.ReadAllLines`, returning a string array. C# helpers
called `ReadLines` return lists, not open readers. The final-source count
does not revise the earlier failed-iteration result.

## What a native check would report

Under `--analyze` only, register an `IBugPatternChecker` in
`BugPatternRunner.CreateCheckers`, with its own option copied through
`VerificationAnalysisPass.CreateBugPatternOptions`. Warn at the creating
initializer and show an exit path and a `using` suggestion. For example,
these two functions compile at `ec2a2288d`; only `Read` would be a target
once interface membership is resolved:

```calor
module Resources
  func Read public (string:value) → string
    ! alloc
    let System.IO.StringReader:reader = new System.IO.StringReader(value)
    return reader.ReadToEnd()
  func ReadSafe public (string:value) → string
    ! alloc
    using System.IO.StringReader:reader = new System.IO.StringReader(value)
      return reader.ReadToEnd()
```

The standalone `--analyze` probe emitted Calor0200 for the explicit type:
successful C# emission is not evidence of native type resolution. Require
an interface match from module or metadata symbols, not a name suffix.
Skip unresolved types. Use a module-defined counting disposable for a
runtime control. A `StringReader` is a structural example, not evidence
of an OS handle leak.

### Flow and escapes

Track a live obligation per successful creation, keyed by local symbol
and site. Follow branches, loops and finally continuations; join by union
of possibly live sites. A matching `using` cleanup, `Dispose()` or awaited
`DisposeAsync()` discharges it. Check early returns and fallthrough first;
include explicit exceptional exits after cleanup, not a speculative throw
at every call. Require a feasible witness for default verified findings.
Do not charge failed construction or mistake returning the result of
`reader.ReadToEnd()` for returning `reader`.

Suppress returned, field-stored or argument-transferred resources. For a
first implementation, restrict creation to `new` and also suppress aliases,
captures and property/element stores when ownership becomes unclear. These
conservative limits miss factories and leaks after borrowing; they are not
extra exclusions from the count. Infeasible paths, unrecognized cleanup
helpers and no-op disposables can produce false positives. This is a
warning, not an ownership guarantee.

### What #1655 changed

[#2136](https://github.com/juanmicrosoft/calor/pull/2136) added no new
CFG operation. `RoslynSyntaxVisitor.OpenUsingDeclaration` nests the
remaining scope in existing block-form `using` nodes when safe.
[`BuildUsing`](../../src/Calor.Compiler/Analysis/Dataflow/ControlFlowGraph.cs#L1190)
initializes the resource before entering a finally region with a synthetic
`UsingDispose`. Nested regions unwind in reverse order on return and
exception (the [fixture](../../bench/phase0-agent-native/fixtures/d-s1.5/using-declaration/fixture.json)
expects `321321`). Match the resource symbol: `BindSyncBlock` also produces
a `BoundUsingStatement` for `lock`, with no resource. Lifetime-splitting
directives and rebinding hazards can force preservation. `await using`
remains preserved C#, not an asynchronous CFG cleanup. #2143 handled
overflow, not disposal.

## Equipped C# and the cheaper alternative

For #1709 include **CA2000** (dispose objects before losing scope) and
**CA2213** (dispose disposable fields) in equipped C#. The latter covers
owners, not this local-only count. Enable SDK analyzers and set both
`dotnet_diagnostic.CA2000.severity` and `dotnet_diagnostic.CA2213.severity`
to `warning` under `[*.cs]`. Record setup cost and effective severity;
do not silently make warnings acceptance failures.

With `global.json` resolving to SDK 10.0.405 and a `net10.0` library,
`dotnet build` reported CA2000 on a local `new FileStream` followed by
`WriteByte` without disposal and CA2213 on a disposable owner with an
unreleased `FileStream` field. The paired `using var` and field `Dispose()`
controls were clean. CA2000 did **not** flag the `StringReader` example
or a local `File.OpenRead` followed by `return f.Length`. Neither rule is
an exact implementation of the spike.

Running those rules over emitted C# could reuse Roslyn binding and flow.
The same two defects in an auto-generated `.g.cs` file gave no warnings
until a file-specific `generated_code = false` override restored both.
Scope that override to Calor outputs, map findings back through `#line`,
and distinguish preserved C# from native code. Estimate **2–3 engineering
days** for an adapter and controls versus **8–12 days** for a native
checker (2–3 for type and symbol resolution, 3–5 for flow and escapes,
3–4 for diagnostics, regression subjects and runtime controls). These are
planning estimates, not authorization to implement either path.
