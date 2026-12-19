namespace Calor.Compiler.Verification.Z3.Cache;

/// <summary>
/// Represents a cached verification result entry.
/// </summary>
public sealed class VerificationCacheEntry
{
    /// <summary>
    /// Current cache format version.
    /// Increment this when the cache entry structure changes.
    /// 1.2: added choke-point proof outcome fields (ProofStatus, ProofReason,
    /// CounterexampleBindings) so cache hits keep the five-status vocabulary
    /// and structured counterexamples (loop plan D1.2).
    /// 1.3: added ProofVacuous (guarantees plan D-G1.3) and body-aware
    /// postcondition keys (D-G1.1) — the bump invalidates every pre-G1 entry,
    /// which is required: old entries were keyed without the function body and
    /// may hold result-unbound verdicts.
    /// 1.4: signed-modulo translation fixed (bvsmod → bvsrem, C# remainder
    /// semantics) — the bump evicts every pre-fix entry, which is required:
    /// a warm cache holding a bvsmod-based Proven verdict would keep eliding
    /// a runtime guard the fixed verifier refutes (G1 re-verification C-cache).
    /// Translation-semantics changes MUST bump this version: the Z3-binary
    /// check does not cover our own translation layer.
    /// 1.5: division-carrying proofs report Assumed instead of Proven
    /// (D-G2.5) — the bump evicts pre-producer entries, which is required: a
    /// warm cache holding a plain-Proven verdict for a division body would
    /// keep eliding the runtime guard the Assumed verdict deliberately keeps
    /// (confirmed live by the slice-2 review). Verdict-SEMANTICS changes bump
    /// this version too, same rule as translation-semantics changes.
    /// 1.6: precautionary bump alongside the positive modeled-forms whitelist
    /// (D-G2.3). After deriving the gate exactly from the translator's surface,
    /// no known verdict tightening remains (float-typed quantifier bound vars
    /// were never provable, and unsupported is never cached) — the bump guards
    /// any tightening the review failed to construct, at the cost of one cold
    /// re-verify (#822 review C2 + re-verification m-new-2).
    /// 1.7: out-of-signed-32-bit integer literals are refused instead of
    /// silently wrapped mod 2^32 (#826 review C4 follow-through) — the bump
    /// evicts pre-fix entries, which is required: a warm cache may hold
    /// verdicts computed from wrapped (corrupted) literal values in either
    /// polarity (false refuted with nonsense counterexamples, inverted
    /// implication verdicts).
    /// </summary>
    // 1.8 (2026-07-31, W1 Slice 1): verdict semantics changed in both polarities —
    // string.Replace un-whitelisted (first-vs-all-occurrence divergence); narrow-int
    // arithmetic, mixed-signedness comparisons, unknown field/array widths refused
    // (previously mis-modeled behind guessed widths/signedness); contract-expression
    // division/modulo now carries divisor-nonzero side conditions and demotes proofs
    // to Assumed (previously totalized). Warm caches from 1.7 could serve stale
    // Proven/Refuted verdicts for all of these shapes.
    // 1.9 (2026-08-04, v0.12 PP-A1 item 6): divergence D4 closed by refusal. A non-ordinal string
    // comparison mode was translated as ORDINAL after a warning, and the mode-bearing form was
    // whitelisted in ModeledForms, so the solver returned a genuine false `Proven` — which the
    // emitter acts on by ELIDING the runtime check (`Proven && !IsVacuous`, D-G1.3). Reproduced
    // end-to-end on a shipped path: the same program threw ContractViolationException without
    // --verify and ran clean with it. Warm 1.8 caches hold exactly those false `Proven` verdicts,
    // so the bump is required for the fix to take effect at all, not merely for hygiene.
    // 1.10 (2026-08-05, D4 second half): StartsWith/EndsWith/IndexOf WITHOUT an explicit ':ordinal'
    // are refused. .NET resolves those single-argument overloads to CurrentCulture while the solver
    // models them ordinally, so the no-mode spelling carried the same false-`Proven`-elides vector
    // 1.9 closed for explicit non-ordinal modes — on the far more common spelling. Warm 1.9 caches
    // hold exactly those verdicts, so the bump is again required for the fix to take effect.
    // 1.11 (2026-08-05, D3/D12): proofs carried by the solver's string theory are demoted to
    // Assumed, which never elides. Warm 1.10 caches hold those verdicts as Proven — the status a
    // false string proof needs in order to delete a runtime check — so the bump is load-bearing.
    // 1.12 (2026-08-05, D3/D12 trigger correction): 1.11 derived the string-model demotion from
    // the contract AST and missed the function BODY, so entries written by 1.11 can hold a Proven
    // for a proof carried entirely by body-side string terms — the exact verdict that elides.
    // Found by adversarial review; the bump is what makes the corrected trigger take effect.
    // 1.13 (2026-08-05, D14): array and user-type sorts join the string demotion. 1.12 entries
    // hold `Proven` for array-carried proofs — `a.Length >= 0` is a solver tautology and a runtime
    // NullReferenceException — which is precisely the verdict that elides.
    // 1.14 (2026-08-11, #778): keys become semantics-versioned and solver-config-aware. New
    // fields: SemanticsVersion (the compiler semantics ledger constant — a semantics change no
    // longer relies solely on a manual format bump here) and SolverTimeoutMs (an Unproven verdict
    // is timeout-DEPENDENT: one cached at 5s must not be reused by a 30s run that might prove).
    // 1.13 entries lack both fields; the bump evicts them, which is required for the new
    // validity rules to hold from the first warm read.
    // 1.15: parameter-only postconditions require a state-preserving body.
    // Evict entry-state-only proofs produced before the exit-state gate (#1183).
    // 1.16: contract simplification preserves typed evaluation and IEEE equality.
    // Recheck proofs made from predicates rewritten by the former untyped rules.
    // 1.19 (#1135): on Windows, non-ASCII string literals reached Z3 in the code page instead of
    // UTF-8, so a Windows entry for one may hold a verdict the byte model does not give. Linux and
    // macOS output is unchanged, so SemanticsVersion stays; the bump evicts every entry instead.
    // 1.20 (#1413, S1 CACHE-LITERAL-WIDTH): integer literal keys include width and
    // signedness. Older keys hashed only the value, so `x + INT:1` and `x + LONG:1`
    // shared one entry and a warm cache served the LONG proof for the INT text — a
    // false Proven that elides the guard. The bump evicts every entry written under the old keys.
    // 1.21 (#1413, S1 STR-NULL-NONASCII; #1493): string literals reach Z3 per UTF-16 code unit
    // (not per UTF-8 byte) and non-ASCII identifiers get injective ASCII symbol names, on every
    // platform, so verdicts over non-ASCII text change. SemanticsVersion stays (the translator
    // fixture output is unchanged); the bump evicts every entry instead. (1.20 is the
    // #1413 cache-literal-width repair, merged first.)
    // 1.22 (#1413, S2 R-NUM): sub-32-bit arithmetic/negation (D1) and INT: literals outside the
    // int32 range (D2) are refused, and checked arithmetic that can overflow on some input is
    // Assumed even when the preconditions rule it out. Older entries may hold Proven for them.
    // (1.21 is taken by the S2 text-encoding repair, #1497.)
    // 1.23: escaped null/true/false names retain symbol identity throughout binding and proof
    // translation. Their REF keys can match older entries produced with literal-name semantics.
    // 1.24: non-scalar type names retain case. Recheck verdicts produced with merged
    // user-type field registries and solver sorts.
    // 1.25: counterexample bindings print signed integer values in two's complement. Older
    // refuted entries store the rendered text with the unsigned numeral (a negative int as a
    // number above int.MaxValue); the bump evicts them so a warm cache shows the fixed text.
    // 1.26: persist new-form dependencies and reapply the current elision registry
    // on cache hits. Entries predating provenance must be reverified.
    // 1.27: early v23 builds could cache a corrected uint proof without its
    // elision hold. Reverify rather than trusting missing dependency data.
    public const string CurrentFormatVersion = "1.27";

    /// <summary>#778: the compiler-semantics ledger version that produced this entry.
    /// A verdict computed under different compile semantics must not be served, even
    /// when the contract text and cache format are unchanged.</summary>
    public string? SemanticsVersion { get; set; }

    /// <summary>#778: the Z3 timeout (ms) in effect when this verdict was produced.
    /// Null when the producing surface did not track it (treated as unknown).</summary>
    public uint? SolverTimeoutMs { get; set; }

    /// <summary>
    /// Cache format version for invalidation on format changes.
    /// </summary>
    public string Version { get; set; } = CurrentFormatVersion;

    /// <summary>
    /// Z3 library version that produced this result.
    /// Results are invalidated when Z3 version changes.
    /// </summary>
    public string? Z3Version { get; set; }

    /// <summary>
    /// The verification status.
    /// </summary>
    public ContractVerificationStatus Status { get; set; }

    /// <summary>
    /// Description of counterexample if Disproven.
    /// </summary>
    public string? CounterexampleDescription { get; set; }

    /// <summary>
    /// Choke-point proof status wire name (proven|refuted|assumed|unknown|timeout|unsupported|unavailable).
    /// </summary>
    public string? ProofStatus { get; set; }

    /// <summary>
    /// Choke-point outcome reason detail (unsupported diagnosis, solver error, unknown-reason).
    /// </summary>
    public string? ProofReason { get; set; }

    /// <summary>
    /// Structured counterexample bindings when the contract was refuted with a model.
    /// </summary>
    public List<Verification.CounterexampleBinding>? CounterexampleBindings { get; set; }

    /// <summary>
    /// True when the proof is vacuous (unsatisfiable precondition set). Must survive
    /// the cache round-trip: a rehydrated vacuous proof must still never elide checks.
    /// </summary>
    public bool ProofVacuous { get; set; }

    /// <summary>
    /// Named assumption set for Assumed outcomes (guarantees plan D-G2.1). Additive
    /// within the current format: no pre-existing entry can hold an Assumed status
    /// (the status shipped with this field), so a missing field (older writer)
    /// never mispresents a real assumption set.
    /// </summary>
    public List<string>? ProofAssumptions { get; set; }

    public List<string>? ProofModelForms { get; set; }

    /// <summary>
    /// Original verification duration in milliseconds.
    /// </summary>
    public double OriginalDurationMs { get; set; }

    /// <summary>
    /// When this cache entry was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// SHA256 hash of the contract expression for integrity verification.
    /// </summary>
    public string ContractHash { get; set; } = "";

    /// <summary>
    /// Creates a ContractVerificationResult from this cache entry.
    /// </summary>
    public ContractVerificationResult ToResult()
    {
        var outcome = ProofStatus != null
            ? Verification.ProofOutcome.Rehydrate(ProofStatus, CounterexampleBindings, ProofReason, ProofVacuous, ProofAssumptions)
            : null;
        if (outcome != null && ProofModelForms is { Count: > 0 })
            outcome = outcome.WithModelDependencies(ProofModelForms);

        return new ContractVerificationResult(
            Status,
            CounterexampleDescription: CounterexampleDescription,
            Warnings: null, // Warnings are not cached
            Duration: TimeSpan.FromMilliseconds(OriginalDurationMs),
            Outcome: outcome);
    }

    /// <summary>
    /// Creates a cache entry from a verification result.
    /// </summary>
    public static VerificationCacheEntry FromResult(
        ContractVerificationResult result,
        string contractHash,
        string? z3Version,
        string? semanticsVersion = null,
        uint? solverTimeoutMs = null)
    {
        return new VerificationCacheEntry
        {
            Version = CurrentFormatVersion,
            Z3Version = z3Version,
            SemanticsVersion = semanticsVersion,
            SolverTimeoutMs = solverTimeoutMs,
            Status = result.Status,
            CounterexampleDescription = result.CounterexampleDescription,
            ProofStatus = result.Outcome?.StatusName,
            ProofReason = result.Outcome?.Reason,
            ProofVacuous = result.Outcome?.IsVacuous ?? false,
            ProofAssumptions = result.Outcome is { Assumptions.Count: > 0 } o ? o.Assumptions.ToList() : null,
            ProofModelForms = result.Outcome is { ModelDependencies.Count: > 0 } modeled
                ? modeled.ModelDependencies.Select(model => model.Form).ToList()
                : null,
            CounterexampleBindings = result.Outcome?.Counterexample?.Bindings.ToList(),
            OriginalDurationMs = result.Duration?.TotalMilliseconds ?? 0,
            CreatedAt = DateTime.UtcNow,
            ContractHash = contractHash
        };
    }

    /// <summary>
    /// Checks if this cache entry is valid for the given Z3 version, compiler
    /// semantics version, and solver timeout (#778).
    /// </summary>
    public bool IsValidFor(
        string? currentZ3Version,
        string? currentSemanticsVersion = null,
        uint? currentTimeoutMs = null)
    {
        // Format version must match
        if (Version != CurrentFormatVersion)
            return false;

        // Z3 version must match (both null is OK for tests)
        if (Z3Version != currentZ3Version)
            return false;

        // #778: compiler semantics version must match (both null is OK for tests —
        // production callers always pass the ledger constant).
        if (SemanticsVersion != currentSemanticsVersion)
            return false;

        // #778: an Unproven verdict is timeout-dependent — "could not prove within
        // the budget". Reusable only when the entry's budget was at least the
        // current one (a bigger current budget might prove what the smaller one
        // could not). Proven/Disproven are sound regardless of budget (proofs and
        // models are budget-free). NOTE (#914 review F2): Assumed proofs are stored
        // with Status == Unproven (the frozen D-G2.2 mapping), so they ARE
        // budget-gated here — deliberately: an Assumed can be a budget-limited
        // downgrade of Proven (the divisor-nonzero entailment sub-check yields
        // Assumed on solver UNKNOWN, including timeout), so a bigger budget might
        // genuinely upgrade it. Unknown budgets (null on either side) are treated
        // as not-reusable for Unproven — conservative: a cold re-verify, never a
        // stale inconclusive.
        if (Status == ContractVerificationStatus.Unproven)
        {
            if (SolverTimeoutMs is null || currentTimeoutMs is null)
                return false;
            // #914 review F1: Z3 treats timeout 0 (and uint.MaxValue) as NO timeout —
            // 0 must rank as the LARGEST budget, not the smallest, or an
            // infinite-budget run accepts any finite-budget Unproven (the exact
            // stale-inconclusive vector this rule exists to close).
            static ulong Effective(uint ms) => ms is 0 or uint.MaxValue ? ulong.MaxValue : ms;
            if (Effective(SolverTimeoutMs.Value) < Effective(currentTimeoutMs.Value))
                return false;
        }

        return true;
    }
}
