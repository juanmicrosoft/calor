# Feasibility: verifying an authorised change between two revisions

**Status:** Feasibility report. Reviewed once by an independent agent; its corrections are marked "corrected after review". It authorises nothing, changes no roadmap entry, and adds no feature. The spike it describes lives in a scratch copy of the compiler and is not in the repository.
**Date:** 2026-12-24
**Baseline:** Calor 0.35.0, built from `origin/main` at `d21f4312b` in a scratch directory with an isolated home.
**Origin:** A question from an external review of the [next-wave proposal](2026-12-23-next-wave-proposal.md): given an old implementation, a new one, and a statement of what may change, can the compiler establish that everything else is preserved?

## 1. Verdict

**Feasible for pure functions over integers and Booleans, and cheap.** The verifier already turns a function body into one solver expression. Encoding two revisions against the same inputs and asking the solver for an input where they differ took 128 lines in a spike. It behaved as designed on 12 of 12 hand-written cases, in under half a second each.

Three findings limit that verdict:

1. **It does not need Calor to work.** A 22-line hand-written Z3 encoding of the same rule in C# semantics gave the same verdicts. Calor's advantages are real but narrower: the encoding is produced by the compiler instead of by hand, purity comes from the effect row, and the input domain comes from the signature (§6).
2. **Reach is the main risk.** The encoder handles 0 of the 36 value-returning callables in the agent-task pairs, the corpus closest to real work. It handles 55% of test fixtures, which are mostly small arithmetic functions (§5).
3. **Comparison does not replace a specification inside the changed region.** It proves nothing changed outside. Whether the new behaviour is the *requested* behaviour still needs one postcondition (§4).

## 2. What 0.35 does today

- **Preservation cannot be stated by reference to the old code.** With the old function kept as `GrantOld`, the postcondition `result == GrantOld(premium, request)` is reported `unsupported` ("only built-in operations are verifiable") and kept as a runtime check.
- **A wrong change therefore passes.** A patch that also raised the standard cap to 200 gave `calor verify` exit 0, with "3 proven, 1 unsupported".
- **The building block exists.** `FunctionBodyEncoder.TryEncodeResult` (in `Verification/Z3/Z3Verifier.cs`) is a public static method that encodes a body as one Z3 expression over the parameters. A second call with `arithmeticSafetyOnly: true` returns the condition under which no checked arithmetic overflows.
- **Adjacent pieces exist.** `calor classify-change <base> <head>` already reads two git revisions and fails a change to contracts, effects or policy that has no signed approval. `calor verify --weakening-check` already compares a contract across revisions with the implication prover. Neither compares bodies.

## 3. The spike

One static method, added to a scratch copy of the compiler behind an unlisted command. It takes the old file, the new file, a function name, and optionally the name of a Boolean function in the new file whose body says *where behaviour may change*.

It registers the parameters once, encodes both bodies against them, and asks the solver five questions:

| Query | Assertion | A model means |
|---|---|---|
| Unauthorised difference | old preconditions ∧ ¬allowed ∧ outcomes differ | the change leaks outside its scope |
| Difference inside the region | old preconditions ∧ allowed ∧ outcomes differ | (expected) the change does something; no model means it is a no-op |
| Introduced exception | old preconditions ∧ old returns ∧ new overflows or divides by zero | the new revision can throw where the old one returned |
| Narrowed input | old preconditions ∧ ¬new preconditions | an input accepted before is rejected now |
| Widened input | new preconditions ∧ ¬old preconditions | an input rejected before is accepted now |

"Outcomes differ" means: exactly one revision throws, or both return and the values differ. With no region function, nothing may change, which is a refactoring check. The spike also compares the two declared effect rows as text.

### Results

The entitlement example from the proposal (cap 100; raise to 200 for premium only). Region: `premium`.

| Candidate | Unauthorised difference | Inside the region | Verdict |
|---|---|---|---|
| Premium to 200 (correct) | none, proved | differs | pass |
| Both caps to 200 | `premium=false, request=196`: old 100, new 196 | differs | **rejected** |
| Unchanged | none, proved | no input differs | **rejected as a no-op** |
| Premium grants zero | none, proved | differs | pass (see §4) |
| Premium to 199 | none, proved | differs | pass (see §4) |
| Branches reordered, same behaviour, no region | none, proved | — | pass |

A shipping-fee rule with 12 return paths over five inputs (about 8 × 10¹² input combinations). Change: raise the members' free-shipping threshold from 5000 to 7500. Region: `member && subtotal >= 5000 && subtotal < 7500`.

| Candidate | Unauthorised difference found |
|---|---|
| Threshold to 7500 for members (correct) | none, proved |
| Also moved everyone's threshold | `member=false, subtotal=8192, …`: old 3000, new 900 |
| Also moved an unrelated weight boundary from 2000 to 2001 | `weight=2001, …`: old 4942, new 4350 |
| Threshold to 7501 (off by one) | `member=true, subtotal=7500, …`: old 900, new 43444 |

Two more:

- **Overflow.** Widening a guard from `used > 1000000` to `used > 3000000` in front of `used * rate`: "new revision can throw where the old one returned", witness `used=2809343, rate=860`.
- **Effects.** Adding `cw` to the effect row: reported as a declared-effects change.

Every run took 80 to 460 ms including process start.

## 4. The five requirements

| # | Requirement | Finding |
|---|---|---|
| 1 | The new implementation satisfies the requested behaviour | **Not by comparison.** "Premium grants zero" and "premium to 199" differ only inside the region, so comparison passes them. One ordinary postcondition for the changed region rejects both, as the proposal's §1a already showed. The author writes the new behaviour; nobody rewrites the old. |
| 2 | Behaviour outside the scope is preserved | **Yes**, for bodies the encoder handles. A proof when the solver finds no model. |
| 3 | No unauthorised effects or capabilities | **Yes, and this part is Calor's own.** Effect rows are declared and enforced (`Calor0410`), so comparing rows compares capabilities. The spike diffs declared rows; a real version would diff inferred rows through `calor query effects`. |
| 4 | A violation yields a concrete, reproducible counterexample | **Concrete, yes. Not minimal, and not replayed.** Witnesses are whatever the solver returns (`request=196`, where the first difference is at 101). None was executed against compiled code. |
| 5 | What cannot be established is named | **Yes.** The encoder returns a reason string for every refusal, and the spike prints it. |

On specification cost, for the shipping rule: the whole function is 311 `o200k` tokens. The region predicate is 49. A postcondition that pinned down the old behaviour would have to restate the twelve paths; it was not written, so that figure is an estimate, not a measurement.

## 5. Reach

The spike has a second mode that tries to encode every callable under a directory. Run on the same deduplicated current-syntax corpus the proposal's §3.2 used (3,171 callables):

| Corpus | Callables | Return a value | Body encodes | Share of value-returning |
|---|---:|---:|---:|---:|
| Test fixtures | 3,094 | 2,933 | 1,694 | 58% |
| Samples | 29 | 19 | 16 | 84% |
| Agent-task pairs | 48 | 36 | **0** | **0%** |

Why bodies are refused, across the corpus:

| Reason | Count |
|---|---:|
| References a name that is not a parameter (a field, constant or function) | 1,020 |
| Floating-point type | 61 |
| `while` loop | 51 |
| Dictionary iteration | 29 |
| String arithmetic outside the model | 27 |
| `for` loop | 19 |
| Everything else | 71 |

The agent-task pairs are converted FluentValidation code: string tables, `match` expressions on strings, and calls. None of it is integer rule code. So this corpus says the encoder does not reach that kind of code; it does not say how much real *rule* code it reaches. No corpus of real rule code exists in the repository. That is what the proposal's screen of public repositories would supply.

Two cheap extensions would widen reach. Neither was tried.

- **Unchanged callees as uninterpreted functions.** When both revisions call the same function and it is unchanged, the comparison could treat it as an opaque function of its arguments, with no callee contracts. *Corrected after review:* an empty effect row does not make this sound. Effect rows do not cover overflow or divide exceptions, non-termination, or reads of mutable state, and "unchanged" has to hold for everything the callee reaches. Example: old `if c return 0; return f(x)`, new `let t = f(x); if c return 0; return t`. An opaque `f` reports these as equal, yet the new one throws or diverges when `c` holds and `f(x)` does. A sound version needs the whole call tree unchanged and a matching "`f` returns" term on each path.
- **A syntactic layer first.** For the string tables above, an AST comparison can report "only this `case` arm changed" with no solver at all.

## 6. Against C# with the same reasoning

**Hand-written Z3.** The shipping rule's two revisions, written directly as Z3 expressions with 32-bit integers: 22 lines of Python, the same four verdicts, 13 to 36 ms each. So the capability is a property of the solver, not of Calor.

**Differential testing.** Calling the old and the new C# method on random inputs needs no solver and no specification. By arithmetic, not by running it: it would find all three wrong shipping candidates within 10⁸ samples (the rarest, the off-by-one, hits about 5 samples in 10⁸). It would not find a defect at one input pair, as the proposal's overage probe showed, and it never yields a proof.

**Automatic tools.** A search turned up V# (a symbolic execution engine for .NET assemblies), Microsoft's Zen (a modelling library with a Z3 backend) and SymDiff (a semantic diff tool over Boogie). None was run, and their current state was not established.

What comes from Calor being a language, and what does not:

| Comes from the language | Does not |
|---|---|
| The encoding is the compiler's own, with the language's checked-arithmetic and divide-by-zero rules. A hand encoding is an unverified translation: mine silently used wraparound arithmetic where Calor checks. | The solver query |
| An empty effect row rules out declared side effects, so the outcome (the returned value, or an overflow or divide exception) is what has to be compared. It does not cover non-termination or reads of mutable state. In C#, even that much has to be assumed or separately analysed. | The counterexample |
| Parameter refinements give the input domain in the signature. In C# it is written again beside the check. | Differential testing against the old code |
| Declaration IDs and `classify-change` approvals already tie a change to a named declaration. | |

Each item on the left is an integration advantage. None is a capability C# cannot reach.

## 7. Architecture, if built

- **Surface.** An additive flag, `calor verify --against <git-ref>`. Old declarations are matched by declaration ID and read from the named revision, as `classify-change` does.
- **Region.** A Boolean expression over the parameters. For a first version, a sidecar entry or a doc-comment clause; new `change` syntax only if the feature proves useful. The requested behaviour inside the region stays an ordinary postcondition.
- **Output.** *Corrected after review:* a new additive array of findings in the JSON envelope (`unauthorised-difference`, `no-op`, `introduced-exception`, `domain-narrowed`, `domain-widened`, `effects-changed`, `not-checked`). The envelope's status vocabulary is closed, so new statuses would be a breaking change. `classify-change` hashes source and does not read verify output, so it would not consume these.
- **Overflow policy.** *Found in review and reproduced:* overflow checking is a per-module setting, and the spike assumes it is on. On an `overflow unchecked` module it reported "old throws" for a product that wraps, and it can hide a real difference when both revisions wrap. A real version must build the query from the module's policy and refuse a pair whose policies differ.
- **Soundness.** "Preserved" is a proof claim and belongs under the soundness sweep. The spike skipped guards the production verifier applies and a real version must keep: the modelled-forms whitelist, the vacuity check for unsatisfiable preconditions, demotion to `Assumed` when the string or nullable-reference model is touched, and exit-state encoding when a body writes its parameters.

## 8. Cost

| Piece | Estimate | Basis |
|---|---|---|
| The spike | 128 lines, one session | built |
| Flag, declaration matching across revisions, the five queries with the production guards, JSON output, tests | S–M | the encoder and guards exist; the entry points were read, the guards were not all read |
| Unchanged callees as uninterpreted functions | M or more | not designed; not sound in the simple form (§5) |
| Inferred-effect diff | S | `calor query effects` exists |
| Region syntax | a decision, then S | — |

## 9. When to abandon

1. **Reach.** On real rule changes (the proposal's screen), fewer than half of the changes that have a stated request, a reproducible parent and an independent expected outcome fall inside what the encoder accepts. The one-half line is a judgment.
2. **Necessity.** On those same changes, differential testing in C# rejects every wrong candidate the comparison rejects. The capability would still be useful, but as shared .NET tooling and not as a reason for the language.
3. **Soundness.** A false "preserved" that cannot be closed by refusing the form.
4. **Region cost.** Authors get the region predicate wrong about as often as they would get a preservation postcondition wrong. Measurable by having agents write regions blind.

## 10. Limits

- Twelve cases, all written by the author of the spike, who also chose the wrong candidates.
- No witness was replayed against compiled code.
- The reach count uses fixtures and converted library code, not rule code.
- The C# side is one hand encoding. No automatic C# tool was run.
- Token counts are `o200k` proxies.
- The spike was built in a scratch directory. Its comparison method is reproduced in the appendix; the reach-count mode and the input files are not.
- All twelve cases are in checked-overflow modules. The spike is wrong on unchecked ones (§7).

Sources for §6: [V#](https://github.com/VSharp-team/VSharp), [Zen](https://github.com/Microsoft/Zen), [SymDiff](https://www.academia.edu/7277751/SymDiff_A_language_agnostic_semantic_diff_tool_for_imperative_programs).

## Appendix: the spike

Added to a scratch copy of `src/Calor.Compiler` at 0.35.0 and called from `Program.Main` for the argument `spike-compare`. Feasibility code only: it skips the production guards listed in §7.

```csharp
// SCRATCH SPIKE (feasibility only; not part of the repository).
using System.Diagnostics;
using Calor.Compiler.Ast;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Microsoft.Z3;

namespace Calor.Compiler.Spike;

internal static class ChangeCompare
{
    private static ModuleNode Parse(string path)
    {
        var d = new DiagnosticBag();
        var tokens = new Lexer(File.ReadAllText(path), d).TokenizeAllForParser();
        var m = new Parser(tokens, d).Parse();
        if (d.HasErrors) throw new InvalidDataException($"{path}: {d.Errors.First().Message}");
        return m;
    }

    // usage: spike-compare <old.calr> <new.calr> <function> [regionFunction]
    // regionFunction: a bool function in new.calr with the same parameters whose body says
    // where behaviour is ALLOWED to change. Absent = nothing may change (refactor check).
    public static int Run(string[] a)
    {
        var sw = Stopwatch.StartNew();
        var oldF = Parse(a[1]).Functions.Single(f => f.Name == a[3]);
        var newM = Parse(a[2]);
        var newF = newM.Functions.Single(f => f.Name == a[3]);
        var region = a.Length > 4 ? newM.Functions.Single(f => f.Name == a[4]) : null;

        string Sig(FunctionNode f) => string.Join(",", f.Parameters.Select(p => p.TypeName + ":" + p.Name)) + "->" + f.Output?.TypeName;
        if (Sig(oldF) != Sig(newF)) { Console.WriteLine($"SIGNATURE CHANGED: {Sig(oldF)} => {Sig(newF)}"); return 2; }

        using var ctx = Z3ContextFactory.Create();
        var t = new ContractTranslator(ctx);
        foreach (var p in newF.Parameters)
            if (!t.RegisterVariable(p.Name, p.TypeName)) { Console.WriteLine($"UNSUPPORTED type {p.TypeName}"); return 3; }
        var names = newF.Parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        // Domain: the OLD revision's effective preconditions (refinements included).
        var pre = new List<BoolExpr>();
        foreach (var r in ContractVerifier.EffectivePreconditions(oldF.Parameters, oldF.Preconditions))
        {
            var e = t.TranslateBoolExpr(r.Condition);
            if (e == null) { Console.WriteLine("UNSUPPORTED precondition"); return 3; }
            pre.Add(e);
        }
        // Precondition change is itself a behaviour change: report it.
        var preNew = new List<BoolExpr>();
        foreach (var r in ContractVerifier.EffectivePreconditions(newF.Parameters, newF.Preconditions))
        {
            var e = t.TranslateBoolExpr(r.Condition);
            if (e == null) { Console.WriteLine("UNSUPPORTED precondition"); return 3; }
            preNew.Add(e);
        }

        (Expr? r, BoolExpr? safe, string? why) Enc(FunctionNode f)
        {
            var (res, reason) = FunctionBodyEncoder.TryEncodeResult(t, ctx, f.Body, names);
            if (res == null) return (null, null, reason);
            var (s, sreason) = FunctionBodyEncoder.TryEncodeResult(t, ctx, f.Body, names, arithmeticSafetyOnly: true);
            if (s is not BoolExpr sb) return (null, null, "checked arithmetic: " + sreason);
            var (div, dfail) = FunctionBodyEncoder.CollectDivisorNonZeroConstraints(t, ctx, f.Body);
            if (dfail != null) return (null, null, dfail);
            return (res, ctx.MkAnd(new[] { sb }.Concat(div).ToArray()), null);
        }
        var (ro, so, wo) = Enc(oldF);
        var (rn, sn, wn) = Enc(newF);
        if (ro == null || rn == null) { Console.WriteLine($"UNSUPPORTED body: old={wo ?? "ok"}; new={wn ?? "ok"}"); return 3; }

        BoolExpr allowed = ctx.MkFalse();
        if (region != null)
        {
            var (rr, why) = FunctionBodyEncoder.TryEncodeResult(t, ctx, region.Body, names);
            if (rr is not BoolExpr rb) { Console.WriteLine($"UNSUPPORTED region: {why}"); return 3; }
            allowed = rb;
        }

        // Outcomes differ when: one throws (overflow / zero divisor) and the other does not,
        // or both return and the values differ.
        var differ = ctx.MkOr(ctx.MkXor(so!, sn!), ctx.MkAnd(so, sn, ctx.MkNot(ctx.MkEq(ro, rn))));

        int rc = 0;
        string Check(string label, params BoolExpr[] q)
        {
            var s = ctx.MkSolver();
            var prm = ctx.MkParams(); prm.Add("timeout", 10000u); s.Parameters = prm;
            foreach (var b in t.BindingConstraints) s.Assert(b);
            s.Assert(q);
            var st = s.Check();
            if (st == Status.SATISFIABLE)
            {
                var m = s.Model;
                var ins = string.Join(", ", newF.Parameters.Select(p => $"{p.Name}={m.Evaluate(t.Variables[p.Name].Expr, true)}"));
                string Out(Expr r, BoolExpr safe) => m.Evaluate(safe, true).IsTrue ? Show(m.Evaluate(r, true)) : "throws";
                return $"{label}: WITNESS {ins} | old={Out(ro, so!)} new={Out(rn, sn!)}";
            }
            return $"{label}: {(st == Status.UNSATISFIABLE ? "none (proved)" : "UNKNOWN")}";
        }
        static string Show(Expr e) { if (e is BitVecNum b) { var v = b.BigInteger; var half = System.Numerics.BigInteger.Pow(2, (int)b.SortSize - 1); return (v >= half ? v - 2 * half : v).ToString(); } return e.ToString(); }

        var preArr = pre.ToArray();
        var outside = Check("unauthorised difference", preArr.Append(ctx.MkNot(allowed)).Append(differ).ToArray());
        Console.WriteLine(outside);
        if (outside.Contains("WITNESS")) rc = 1;
        if (outside.Contains("UNKNOWN")) rc = 4;
        if (region != null)
        {
            var inside = Check("difference inside authorised region", preArr.Append(allowed).Append(differ).ToArray());
            Console.WriteLine(inside.Contains("none") ? "change is a no-op: no input in the authorised region behaves differently" : inside);
            if (inside.Contains("none") && rc == 0) rc = 5;
        }
        var thr = Check("new revision can throw where the old one returned", preArr.Append(so!).Append(ctx.MkNot(sn!)).ToArray());
        if (!thr.Contains("none")) Console.WriteLine(thr);
        var narrowed = Check("input accepted before, rejected now", preArr.Append(ctx.MkNot(ctx.MkAnd(preNew.ToArray()))).ToArray());
        var widened = Check("input rejected before, accepted now", preNew.Append(ctx.MkNot(ctx.MkAnd(preArr))).ToArray());
        if (!narrowed.Contains("none")) Console.WriteLine(narrowed.Split('|')[0]);
        if (!widened.Contains("none")) Console.WriteLine(widened.Split('|')[0]);
        string Eff(FunctionNode f) => f.Effects == null ? "(none declared)" : string.Join(",", f.Effects.Effects.Select(kv => kv.Key + ":" + kv.Value).OrderBy(x => x));
        if (Eff(oldF) != Eff(newF)) { Console.WriteLine($"DECLARED EFFECTS CHANGED: {Eff(oldF)} => {Eff(newF)}"); rc = rc == 0 ? 6 : rc; }
        Console.WriteLine($"[{sw.ElapsedMilliseconds} ms]");
        return rc;
    }

    // usage: spike-encodable <dir> : how many callables' bodies encode as one solver expression?
}
```

The shipping-fee rule used in §3 (old revision), and the region function added to each new revision:

```text
module Shipping
  func Fee (int:weight | ((# >= 0) && (# <= 50000)), int:zone | ((# >= 1) && (# <= 4)), bool:express, bool:member, int:subtotal | ((# >= 0) && (# <= 10000000))) → int
    !
    if (member && (subtotal >= 5000))
      if express
        return 900
      return 0
    if (subtotal >= 10000)
      if express
        return 900
      return 0
    let int:fee0 = ((zone * 250) + 300)
    if (weight <= 500)
      if express
        return ((fee0 * 2) + 400)
      return fee0
    if (weight <= 2000)
      let int:mid = (fee0 + (((weight - 500) / 100) * 45))
      if express
        return ((mid * 2) + 400)
      return mid
    let int:hv = ((fee0 + 675) + (((weight - 2000) / 500) * 180))
    if (zone == 4)
      let int:remote = (hv + ((hv * 15) / 100))
      if express
        return ((remote * 2) + 400)
      return remote
    if express
      return ((hv * 2) + 400)
    return hv

  func Changes (int:weight, int:zone, bool:express, bool:member, int:subtotal) → bool
    !
    return (member && ((subtotal >= 5000) && (subtotal < 7500)))
```
