# Frozen proof-yield inputs

The commit adding this manifest freezes the source/contract selections,
authorship records, prompt and prospective mutation design **before the first
authored proof or mutant observation**. Both corpus layers are reconciled
with the exact merged record. Counter C and saved entry adapter A are pinned
below. `before.json` and `body-coverage-before.json` contain the later entry
measurements. They must be committed and accepted before any proof-affecting
implementation merges.
Mutation tooling and the kill table have not been implemented.

## Corpus preparation

The prospective `selection-census.md` defines the source-only ranking details.
All 153 E-native candidates were default-compiled and censused; the fixed
rule gives one MediatR, three Serilog and four FluentValidation modules.
No selection relaxation is used. Most selected declarations are internal
helpers; this is a limit of the actual set, not a reason to choose different
files. `selection.json` retains every candidate,
exclusion, first compilation error and raw hash.

The corpus fixtures are Calor translations of the pinned upstream C# files,
not upstream-authored Calor. The `hand` and `agent` copies add the contracts
described below. Each `modules/<project>/` retains that upstream commit's
license text: Apache-2.0 for MediatR and Serilog, Apache-2.0 for FluentValidation
as identified by its retained `License.txt`. `SOURCE-NOTICES.txt` retains the
per-file upstream headers and identifies the translated and modified copies;
the converter did not preserve all original headers inline.

The reporting lane compared all 281 archived written outputs from exact
merge-C run 50194277987 at
`cf1ff6545ed12a0ba153accb4dffe4c6db617777` with E: source bytes and
native/partly/whole classifications match. The unwritten IsExternalInit path
has a host-specific NuGet prefix only. The parent independently checked the
successful workflow's main SHA and actual job completion, then checked all
38 draft input hashes and the eight selected canonical native modules against
that archive. These checks do not observe authored proof outcomes.
The authoring-input records retain their actual original candidate
`cfe5ac774c0603732c6eb12ec6cb7bdec7f78803` / run 50173321939; the later
reconciliation does not rewrite which bytes were supplied during authoring.

All eight isolated original and both authored copies compile with default E.
The hand layer has nine retained postconditions and two removed attempted
clauses; see `corpus-hand-authoring.md`. The independent ordinary-agent layer
has ten retained clauses and nine removed noncompiling attempts, with omissions
and diagnostics in `agent-authoring-result.json`. The actual authoring model
is `gpt-6.1-sol`, verified from the matching runtime subagent-start event.
Its prospective prompt is `agent-prompt.md` and must be committed with the
manifest. `authoring-publication.json` records its sole publication
substitution: the original local files root becomes `<files-root>/`.
The instructions are otherwise unchanged. The prompt/result retain their
historical `proof-yield-preparation/corpus/` layout; the same bytes are
published under `modules/`. Historical pending/preparation flags describe
the authoring event, not this later freeze.
After removing only added postcondition lines, both authored layers
are byte-identical to their originals. No body/effect/constant/import changes.
No proof outcomes were observed on authored inputs before freeze commit
`bea609417d236c6d6f1b11494271b750616ac358`.

The frozen joint manifest has 38 unique rows: 22 kernel and 16 corpus.
Corpus provenance distinguishes the original C# hash from the converted Calor
hash and verifies each pinned submodule commit. Per-file candidate fields
record actual authoring history; the top-level conversion record identifies
the final byte-matched C archive without rewriting that history.

## Frozen measurement instrument

C is `cf1ff6545ed12a0ba153accb4dffe4c6db617777` (#2164). Exact-C workflow
50194277987 succeeded at 2026-12-18T00:50:53Z; immutable artifact 17182685427
has archive digest
`sha256:24c318397c9b21f8785869a0c63594b9d1862b0bd84fb89088fda69e3f845126`.
This is the instrument/source reconciliation, not the authored before value.

Use the saved `Calor.ProofInventory.Entry.dll`, SHA256
`42dfa5896cf53bc085bc69c0165dc9e98f4ea5c39b4dd53836973c0dc7fa63cc`.
Its isolated compiler publication is unchanged E; the compiler's `calor.dll`
SHA256 is
`8b8dc9ac00cdd7e25bb999dc72b412d1e8c5e696aa6fe04bfa2c2f3e70637a8b`.
Do not rebuild A into a different path for this measurement.

After committing the frozen inputs, set `ENTRY_ADAPTER` to that saved
assembly and invoke:

```bash
dotnet "$ENTRY_ADAPTER" --manifest bench/proof-yield/manifest.json > before.raw.json
```

The manifest route is standalone; never combine it with `--project`.
The common instrument enables both verification channels, disables its cache,
uses 5000 ms, and retains default Debug/elision behavior with no added policy.
Check exit status, `complete`, each file's verified/channel reachability,
declaration coverage and `observationErrors`; exit zero alone is insufficient.
Do not call a missing or unvisited observation zero.

## Entry results and repeatable comparison

The first joint E/A run completed 2026-12-18T01:14:44Z. Separate corpus and
kernel projections, using the same counter on all frozen rows in each
stratum, completed at 01:20:45Z. Every per-file observation agrees with the
joint run. Both channels reached all 38 files; there are no observation
errors or missing source censuses. Original raw-report hashes and actual
options are in `before.json`. Published physical paths are manifest-relative;
no verdict, reason or guard observation is rewritten.

These are goal counts, not source-clause denominators:

| Stratum/layer | Proven | Assumed | Unsupported | Runtime-only | Total | SAT |
|---|---:|---:|---:|---:|---:|---:|
| corpus/hand | 0 | 0 | 9 | 0 | 9 | 0 |
| corpus/agent | 0 | 0 | 10 | 0 | 10 | 0 |
| kernel/as-authored | 10 | 0 | 109 | 51 | 170 | 51 |
| kernel/hand | 14 | 7 | 149 | 51 | 221 | 51 |

Refuted, Unknown, Timeout and Unavailable are zero in all four layers.
The hand kernel's assumptions are `checked-arithmetic` (six goals) and
`reference-model` (one); none is clean Proven. SAT describes an input domain,
not proof. Runtime-only entry refinements remain guarded.

D05 retains the literal source-clause denominator. The common counter's
`ProofInventory.Count`, loaded from saved A, also projects source contract
sites separately from generated IndexBounds goals. Its totals are checked
against the source census. All-contract and behavioral projections are both
preserved, not substituted for one another:

| Stratum/layer | Literal clauses | Clean Proven clauses | Behavioral clauses | Clean Proven behavioral clauses |
|---|---:|---:|---:|---:|
| corpus/hand | 9 | 0 | 9 | 0 |
| corpus/agent | 10 | 0 | 10 | 0 |
| kernel/as-authored | 94 | 10 | 43 | 10 |
| kernel/hand | 145 | 14 | 94 | 14 |

The frozen inputs have no module invariants or refinement-return sites.
Behavioral clauses here are written postconditions; all-contract also includes
written parameter refinements. The different layers contain different
contracts and are not a compiler improvement comparison. No mutant or
exclusive-benefit reading is available.

Build `tools/Calor.ProofInventory` in Release, then one command prints the
entry/current table and the actual assumption/refusal breakdown:

```bash
python3 scripts/proof_yield.py --output proof-yield.json
```

Choose a fresh output path on each run; stale outputs are refused. The
frontend only selects complete strata and prints the existing counter's
counts. It does not classify proofs or implement another counter. The
corpus workflow uploads `proof-yield.json` and prints this comparison.
The manifest tests reapply the same `ProofInventory.Count` projections.

Never delete or change a frozen contract to improve yield. A discovered
authoring defect remains counted in the original comparison; any correction
must be separately labelled, explained and replayed against unchanged E.

## Separate body-coverage scope

Issue #1887 requires the round-trip corpus and `samples/`, not just the authored
proof-yield set. `body-coverage-manifest.json` currently holds byte-for-byte
copies of all eleven tracked `.calr` samples at E. The corpus side uses the
exact-C project-context records, reconciled with E above; it is not replaced
by the eight standalone authored modules. The original project inventory
contains zero written postconditions, and only 18 of 659 census callable
declarations in 13 of 267 offered files produced any goals. In particular,
FluentValidation's 76 partly preserved files have zero census callable
declarations. The separate E/A project-context replay confirms these counts;
they are not substituted C-binary measurements. Offered or verified files are
not verified bodies.

Use the common counter's actual per-callable postcondition outcomes. The
denominator is callable bodies with at least one written postcondition, counted
once per callable, not the number of generated goals. Preserve actual refusal
text and distinguish mutable bindings, typed unsupported statements and the
older generic exit-state-mutation refusal. A body merely containing a loop or
write is not evidence that it caused the reported refusal. Unvisited callables,
compile/parse errors, uncorrelated results and unavailable causes remain
explicit; none becomes zero or an inferred success. Report corpus and samples
separately as well as any combined reading.

`body-coverage-before.json` records actual E/A observations for all 267 offered
corpus files and eleven samples. All reached both channels without observation
errors. The corpus contains zero written-postcondition bodies. The samples
contain twelve such bodies and fourteen postconditions: ten Proven, one
Assumed and three Refuted, with no Unsupported postconditions. The three
unsupported sample IndexBounds goals are not unsupported-body postconditions.
Thus samples have a measured affected-body share of 0/12; the corpus share is
undefined (zero denominator). Relative halving from zero is not measured
improvement. The registered target and subsequent after readings remain
visible in the verification-depth plan, section 6.

## Kernel sources and authorship

Exactly the eleven references selected by #1966 were imported from immutable
E, `c42bbabf174c2dc0b81693da4cb17ed3fdf31740`. Every as-authored file is a raw
byte copy; the import checked its SHA-256 against the saved E eligibility
observations. The original source files and held-out suites are unchanged.
Physical `.calr.txt` files are fixture data, not additional active programs in
the repository-wide compiler corpus. The manifest supplies explicit logical
`.calr` paths to the common counter.

The `hand` layer was authored by the coordinating AI agent, GPT-6.1 Sol
(`gpt-6.1-sol`), before any proof-yield observation. It is not human-authored
evidence or the separate ordinary-agent corpus layer. Temperature and billing
already covered their public functions and are unchanged. Other changes add
contracts, except for the explicit interval precondition correction below.
No function body, effect row, constant, source selection or held-out test
changes.

Authoring instruction: preserve the reference bodies; give each public
function at least one true refinement or postcondition, or explain an
omission; describe useful behavior rather than tautologies; preserve original
false contracts in as-authored inputs; check normal-return truth, overflow,
aliasing and finite runtime checking before freezing. Do not select or edit
contracts based on solver success.

## Corrections and limitations

- `Spans.TotalCovered` originally promises a nonnegative result without
  requiring ordered endpoints. `starts=[5], ends=[1]` is an actual unchanged
  source counterexample: E's runtime postcondition guard throws. The hand
  layer retains that postcondition and strengthens the existing `ends`
  refinement to require every `starts[i] <= ends[i]`. This explicitly narrows
  the interval domain; it is not a proof of the original contract.
- E defaults to checked integer arithmetic (`ModuleNode.ShouldCheckIntegerOverflow`).
  Ordered nonnegative interval lengths cannot yield a negative total on a
  normal return; subtraction or accumulation overflow throws. Runtime examples
  preserve that distinction. No claim of exception freedom is made.
- General sum semantics are not expressed: `Stats.Sum` checks empty and
  singleton inputs, `Stats.Mean` singleton inputs, and `WindowSum` singleton
  windows. These are useful but incomplete specifications, not full aggregate
  correctness. No claim counts them as adequate against every mutant.
- `ParityEncoder.Encode` checks the empty case and the low length bits when
  the array fits in 16 bits. It does not fully specify the odd-count field.
- Two full `MaxWindowSum` quantified contracts were refused by E with
  `Calor0326`. Rewriting the range to a primitive array-length bound did not
  help: the quantified body still contains the `WindowSum` call. Both were
  replaced, before freezing, with a first-window lower bound and exactness
  when there is only one window. This is a deliberately narrower specification,
  not an equivalent full-maximum claim or a new runtime-certification model.
- Mutation-oriented array frame promises are not added. In particular,
  scheduler output arrays may alias. Added booking postconditions constrain
  return shape, not independent final values of potentially aliased cells.
- `Ledger.CanAfford` states the exact affordability decision using its pure
  `TransferCost` helper; this does not introduce a modular-call proof model.
  Existing parameter-only coverage remains in `AccountBalance`, `TotalDebited`,
  `TotalCredited`, `TotalVolume`, `FeesCollected`, `BatchPost` and
  `BatchTransfer`: the drafts do not express general aggregate or pre-state
  array-update semantics. No full ledger-conservation claim is asserted.
  `Cancel` promises the selected cell is no longer active, without claiming
  an unmodeled old-state relation.
- `BusyTime` and `UtilizationPercent` have nonnegative normal-return bounds.
  Utilization can exceed 100 for overlapping bookings; no false upper bound
  is added. Formatting promises exact reference output, not a string-model
  proof.

The local authoring helper uses only unchanged E with default compilation
options, then runs the actual generated C# on the CLR. It covers small arrays,
empty/singleton cases, negative scalars, integer limits, overlapping bookings,
aliased booking arrays and checked-overflow paths. The original inverted
interval fails its postcondition; the corrected hand input is rejected by
the inline refinement's `ArgumentOutOfRangeException` instead. These are
bounded truth/guard checks, **not formal proof yield, mutation results, or the
registered held-out-suite comparison**.

## Prospective mutation design

This design must be committed with the inputs before observing proof yield
or mutation outcomes. It is not an implemented or executed kill table.

Select explicit expression/decision sites from the Calor AST inside each
function body of the hand layer, including private helpers. Exclude contract
headers, refinements, effect rows and generated guard code. Preserve source
bytes outside one selected edit. Do not count compiler-generated implicit
operators as authored sites.

1. Comparison boundary: exchange `<` with `<=`, and `>` with `>=`, once at
   every explicit matching binary-expression site.
2. Integer constant: add one and subtract one at every signed integer-literal
   site. Treat a directly enclosing unary minus and its literal as one signed
   site, not two. Do not clamp an out-of-range replacement.
3. Arithmetic operator: replace each explicit binary `+`, `-`, `*`, `/` or
   `%` with each of the other four. Keep replacements that do not compile;
   in particular, do not misclassify string-addition type errors as proofs.
4. Operand swap: exchange the complete operands of subtraction, division,
   remainder, ordered comparisons and shifts. Include typed string
   concatenation; exclude commutative numeric/bitwise operations and
   short-circuit boolean operators. No simplification or constant folding.
5. Branch removal: specialize each `if` decision to each explicit arm in
   turn, replacing the whole decision with that arm's statements, and also
   remove the whole decision. Reindent the selected source statements only.
   Missing-return, scope and other invalid results remain accounted for.

Order sites by logical file path, callable declaration start, source start,
source end, operator family, then replacement. Identify rows with those
coordinates plus original-source hash and exact replacement. Keep duplicate
programs as rows with a duplicate link, not silent denominator exclusions.
If a site cannot be represented, report it as unproduced with a reason; do
not pretend enumeration is complete.

Keep the three original W5B seeded defects as separate labelled rows with
their original provenance. Do not pool them into the generated-mutant
denominator or claim independent defect selection.

For every executable mutant, collect E and release-compiler proof observations
with the common counter. Also run the same frozen mutant through the
runtime-only, guard-retaining route and the unchanged held-out suite,
independently of its first catcher. Preserve first-catch order
`build-refuted`, `runtime-guard`, `test`, `survived`. Syntax/type errors,
unavailable observations, timeouts and Unsupported are not formal refutations.
Keep failures to execute explicit, not tests-missed observations.

Classify every survivor equivalent or missed with a reason about its admitted
domain. A passing test run is not an equivalence argument. If complete
enumeration, counterfactual execution or survivor classification cannot be
delivered, apply D06's existing kill-table slip, publish the incompleteness,
and make no exclusive-benefit conclusion. Both-stratum proof yield remains
mandatory.
