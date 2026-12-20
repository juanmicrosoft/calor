---
layout: default
title: verify
parent: CLI Reference
nav_order: 17
permalink: /cli/verify/
---

# `calor verify` — static contract verification

By default, checks parameter refinements, postconditions and supported
written `while` invariants in each `.calr` file with Z3. It does not run
the obligation tracker unless explicitly requested.
For the seven contract statuses, see the
[Envelope Schema](/calor/cli/envelope-schema/).

```bash
calor verify src/math.calr                    # human-readable text
calor verify src/math.calr --format json      # envelope v1.1 document
calor verify a.calr b.calr --timeout 10000    # per-contract solver budget (ms)
```

## Opt in to both verification channels

```bash
calor verify src/math.calr --obligations
calor verify src/math.calr --obligations --strict --format json
```

Run the second command explicitly in CI and require exit **0** for a strict
pass. Neither ordinary builds nor `calor verify` enable it automatically.
The report checks files independently, not as a linked project. It bypasses
the verification cache and inspects guards with elision disabled in memory.
It writes no C# and changes no build policy. `-o` writes the report only.

`--obligations` checks arguments against parameter refinements at same-module
calls from functions, methods, constructors and operator bodies. This includes
static and instance methods and `new T(...)`. The CLI reports `Subtype` with
role `call`; the proof inventory groups these sites as `CallSite`. A failed
call reports `Calor1121` and exits 1. An unsupported call blocks a strict pass.
The verifier requires a unique source target and predicates over the callee's
own parameters. Arguments must match `bool` or the exact width and signedness
of an 8-, 16-, 32- or 64-bit integer parameter. Implicit conversions, including
an `int` literal passed to `long`, stay unsupported. It refuses dynamic dispatch,
overloads and unmodeled argument evaluation. Calls into partial classes or
partial named modules stay unsupported: a single file cannot rule out
additional overloads in another part. A proof never removes the
callee's entry guard or assumes its postcondition.

For body obligations, an `if` with no other branches whose last statement
is `throw` can establish the opposite of its condition for later statements
in the same block. For example, throwing when `x <= 0` can prove `x > 0`.
The verifier drops the fact if the block reassigns `x`. It keeps both runtime
checks and imposes no new requirement on callers. A possible counterexample
on this incompletely modeled path stays `Unsupported`, not `Failed`.

For strings, `proven (elision held)` means the compiler proved the predicate
but kept its runtime check. Literals, immutable aliases and string-only
`Concat` can qualify. A leading `if s == null` that only throws can establish
a by-value string parameter for an immediate `return s` or final `proof`.
An annotation or dereference alone cannot. `Length`, `IndexOf` and `Substring`
still require `string-model`. See [the exact limits](../verification-modeled-forms.md#41-the-string-model-demotion-d3d12-v012).

For `int[]`, the same leading null throw can establish an immediate
`return s.Length`. A separate `if s.Length > 0` can then justify a direct
`return s[0]` with a literal fallback. A literal index into a fresh immutable
allocation can also be proven from its size. The compiler keeps the throw,
the postcondition guard and CLR bounds checks. A dereference alone does not
establish non-nullness, and `List<T>.Count` is not an array length.

For loop-free `int` and `bool` code, `scalar-ssa` tracks the value after
each `set`. A top-level `proof` reads locals at that statement. Postconditions
check normal exits instead. A postcondition can read a reassigned
parameter directly (`x == 0`) or alongside `result` (`result == x && x == 0`).
It sees the last committed value on that path, or the input if no write occurred.
A failed refinement check throws before the write.

With inline entry predicates and parameter writes, every parameter must be
a by-value `int` or `bool`, even those the claim never reads. The return type
can be `int`, `bool` or `void`. The claim must mention `result` or a reassigned
parameter. For `void`, both early returns and fallthrough check the parameter
state. Writing an unrefined parameter changes its value without rechecking
other parameters. Loops, division and remainder remain unsupported on this path.
`proven (elision held)` retains assignment rechecks and postcondition guards.

Strict checks **conditional normal-return correctness**. For inputs meeting
the entry conditions, the stated postconditions must hold if the body returns
normally. This does not establish termination, exception freedom or a complete
functional specification. Contract calls without termination evidence are
incomplete. `decreases` is reserved, not a supported measure clause.

Entry conditions must be jointly satisfiable and defined. A satisfiable
refinement is not a behavioral proof. An entry `Boundary` is a runtime check
that must remain present; a body bounds check is a safety goal even when
marked `Boundary`. Every actual goal, including calls, writes and `proof`
statements, must be proven without vacuity or named assumptions. A refuted
verification condition identifies a failed claim, not necessarily a reachable bug.

Public callables need a postcondition or refinement. The exact documentation
line `/// verification-coverage exempt` immediately above a declaration excuses
only missing coverage. It never removes actual goals or supplies missing body
evidence. Inherited runtime contracts and module invariants currently lack proof
evidence. They make the report incomplete, as do raw C# statements or expressions,
mutable rebindings of guarded variables, indirect calls and calls the binder
cannot resolve to a unique module function. For example, this scope
still has to prove `Identity`:

```calor
module Example
  /// verification-coverage exempt
  func Version public () → int
    !
    return 1
  func Identity public (int:x | (# > 0)) → int
    !
    => result > 0
    return x
```

With `--obligations`, the envelope payload is `data.obligations`. Read
`complete` separately from `exitCode`: without `--strict`, an incomplete
report can exit 0. `counts` separates refinement satisfiability from goals.
Each file lists `coverage`, `gaps`, raw `tracker` roles and statuses, and
`evidence.sites` with outcomes, refusal reasons, assumptions, vacuity and
observed guards. A missing observation is not `none`. See the
[decision and field reference](../plans/0.35-obligation-surface-decision.md).

For a kernel, also run [classify-change](classify-change.md) with the trusted
base and exact head. Require the expected classification and trust policy,
and match the full expected input set and each report's physical SHA-256 to
the corresponding head blobs. A strict pass alone never certifies a revision.

## Default JSON output (`--format json`)

The document is the envelope: `diagnostics[]` carries the compiler
diagnostics (refuted contracts as `Calor0712`/`Calor0711` warnings with
`declarationId` and the full `verification` payload), and `data` carries the
verify-specific payload:

```json
{
  "version": "1.1",
  "command": "verify",
  "diagnostics": [ /* envelope entries with verification payloads */ ],
  "summary": { "total": 1, "errors": 0, "warnings": 1, "info": 0 },
  "data": {
    "verifiedAt": "2026-07-23T21:14:00Z",
    "files": [
      {
        "fileName": "demo.calr",
        "summary": { "proven": 1, "refuted": 1, "unknown": 0, "timeout": 0,
                     "unsupported": 0, "disproven": 1, "unproven": 0, "skipped": 0 },
        "functions": [
          {
            "functionId": "f001",
            "functionName": "Dec",
            "contracts": [
              { "type": "postcondition", "index": 0,
                "status": "refuted", "legacyStatus": "Disproven",
                "counterexample": {
                  "rendered": "Counterexample: x=1, result=10",
                  "bindings": [ { "name": "x", "value": "1" },
                                { "name": "result", "value": "10" } ] } }
            ]
          }
        ]
      }
    ],
    "summary": { "proven": 1, "refuted": 1, "unknown": 0, "timeout": 0, "unsupported": 0 }
  }
}
```

- `status` is the seven-status wire name from the choke point
  (`ProofOutcome`); `legacyStatus` is the pre-1.1 enum name, kept for one
  release.
- `counterexample` is present whenever the solver produced a concrete model;
  model-less refutations (e.g. an unsatisfiable precondition) carry `reason`.
- Per-file summaries report both vocabularies during the transition; the
  top-level `data.summary` uses the seven wire statuses.

## Exit codes

| Code | Meaning |
|:-----|:--------|
| 0 | No failure. With `--obligations --strict`, also requires complete coverage and clean proofs. |
| 1 | Refuted contract, failed obligation or entry definedness check, compile error or missing input. Takes precedence over 3. |
| 2 | Invalid `--weakening-check` usage, `--strict` without `--obligations`, or combining `--obligations` with `--weakening-check`. |
| 3 | Strict only: no failure, but incomplete. Includes empty or all-exempt scope, no non-exempt behavioral proof, missing coverage, body or guard evidence, joint vacuity, assumptions, unknowns, timeouts, unsupported or unavailable results. |

An individually unsatisfiable refinement is a refuted contract. Individually
satisfiable conditions with an empty intersection instead block strict success.

## Notes

- The default report's `proven` count includes satisfiable preconditions and
  can include vacuous postconditions. It is not the strict verdict.
- Default verification uses `.calor/verification-cache`; cache hits keep
  the outcome and counterexample bindings.
- `--timeout <ms>` sets the per-obligation solver budget; exceeding it yields
  `timeout` (distinct from `unknown`).
