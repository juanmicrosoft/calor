using System.Diagnostics;
using System.Text;
using Calor.Compiler.Ast;
using Microsoft.Z3;

namespace Calor.Compiler.Verification.Z3;

/// <summary>
/// Core Z3 verification logic for Calor contracts.
/// </summary>
/// <remarks>
/// <para>
/// <b>Thread Safety:</b> This class is NOT thread-safe. Each verification operation creates
/// and uses a new <see cref="ContractTranslator"/> instance internally, but the Z3
/// <see cref="Microsoft.Z3.Context"/> is shared and Z3 contexts are not thread-safe by default.
/// For concurrent verification, either create separate Z3Verifier instances with separate
/// Z3 contexts, or synchronize access externally.
/// </para>
/// </remarks>
public sealed class Z3Verifier : IDisposable
{
    /// <summary>
    /// The canonical assumption-set entry for proofs conditional on exceptional-path
    /// division semantics (guarantees plan D-G2.5; strategy 2b item 6). Content-stable:
    /// this exact string is what envelopes carry and assumption-set hashing keys on.
    /// </summary>
    public const string ExceptionalPathDivisionAssumption =
        "exceptional-paths:division — every division/modulo divisor on a verified path is nonzero; a zero divisor throws before §S is evaluated (normal-return semantics)";

    /// <summary>
    /// The canonical assumption-set entry for proofs conditional on the contract
    /// expressions' own evaluability (W1 Slice 1, D8): §Q/§S contain division/modulo,
    /// and a zero divisor would make the runtime contract check itself throw rather
    /// than pass or fail. Content-stable: envelopes carry this exact string.
    /// </summary>
    public const string ContractExpressionDivisionAssumption =
        "exceptional-paths:contract-division — every division/modulo divisor inside §Q/§S on a verified state is nonzero; a zero divisor makes the runtime contract check itself throw";

    /// <summary>
    /// The same for a refinement or <c>proof</c> obligation (#2270). It also names the second
    /// throwing case, which a nonzero divisor does not rule out.
    /// </summary>
    public const string ObligationDivisionAssumption =
        "exceptional-paths:obligation-division — every division/modulo the obligation evaluates completes: its divisor is nonzero and it is not the smallest signed value by -1; otherwise it throws and runtime guards are retained";

    public const string CheckedArithmeticAssumption =
        "checked-arithmetic — modeled integer operations complete without overflow; overflowing operations throw and runtime guards are retained";

    /// <summary>
    /// The array / user-type sibling of <see cref="StringModelAssumption"/>, D14. Same defect one
    /// sort over: Z3's array and uninterpreted sorts are TOTAL and non-null, while C#'s <c>T[]</c>
    /// and class types are nullable references — so <c>a.Length &gt;= 0</c> is a solver tautology
    /// and a runtime throw.
    /// <para>Only a read mints a sort. Every user type and every array without
    /// allocation or selected guard evidence sets the flag for the whole query.</para>
    /// </summary>
    public const string NullableReferenceModelAssumption =
        "reference-model — the solver's arrays and user-type sorts are total and non-null, while .NET's are nullable references (D14); a proof touching them is conditional on the value being non-null";

    public const string ArrayParameterSeparationAssumption =
        "array-parameter-separation — distinct array parameters are modeled as non-aliasing; aliased callers remain unchecked and runtime guards are retained";

    /// <summary>
    /// D3/D12 (v0.12). Z3's string sort is <b>total and null-free</b>, and its literals are UTF-8
    /// <b>bytes</b>; .NET strings are nullable and counted in UTF-16 <b>code units</b>. Both gaps
    /// produced genuine false <c>Proven</c>s that ELIDED a failing runtime check on the shipped
    /// <c>calor run --verify</c> path: <c>len(s)=0 ⟺ s=""</c> is a Z3 tautology while in C#
    /// <c>null</c> satisfies <c>IsNullOrEmpty</c> and <c>null == ""</c> is false; and
    /// <c>"é".Length</c> is 1 in .NET, 2 under the byte model. Since #1413 literals are encoded
    /// one code unit per character (\u{h}), so the length gap is closed; the null gap remains,
    /// and this content-stable text is kept unchanged because assumption sets hash on it.
    /// <para>Unlike D4 and D9 these are <b>not closable by refusing an operation</b> — every total
    /// axiom of the sort is affected — so the proof is <b>demoted</b> rather than suppressed, and
    /// <c>Assumed</c> never elides. Only established predicates lift the assumption
    /// (#875); count, index and substring operations remain conditional.</para>
    /// </summary>
    public const string StringModelAssumption =
        "string-model — the solver's strings are total, non-null and UTF-8-byte-counted, while .NET's are nullable and UTF-16-code-unit-counted (D3/D12); a proof touching string semantics is conditional on the value being non-null and ASCII";

    private readonly Context _ctx;
    private readonly uint _timeoutMs;
    private readonly bool _checkIntegerOverflow;
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _userTypeRegistry;
    internal IReadOnlyDictionary<ExpressionNode, Calor.Compiler.Binding.BoundCallExpression>? BoundCalls { get; init; }
    internal bool AllowEstablishedReferences { get; init; }
    internal IReadOnlyDictionary<BinaryOperationNode, string>? NullGuards { get; init; }
    private bool _disposed;

    /// <summary>#1413 (S2 R-NUM, amendments 1.3.1 and 1.3.2): whether the checked arithmetic is
    /// overflow-sensitive, decided by rule with no solver call. It is not sensitive only when the
    /// operand-width rule (ContractTranslator.StaticallyCannotOverflow) proves every operation's
    /// result fits, which leaves the conditions simplifying to <c>true</c>; otherwise it is, so the
    /// verdict depends only on operand types and literal values, never on solver time.</summary>
    internal static bool IsOverflowSensitive(Context context, IReadOnlyCollection<BoolExpr> conditions)
        => conditions.Count > 0
           && !IsolatedSolver.Simplify(context, context.MkAnd(conditions.ToArray())).IsTrue;
    /// <summary>#1413 review: an unsatisfiable precondition set containing a null-tolerant string,
    /// array, or user-type form may be satisfiable by a null the solver cannot represent.</summary>
    private const string NonNullModelUnsat =
        "The precondition set is unsatisfiable only in the solver's non-null string/reference model (a null may satisfy it); no vacuity or unsatisfiability is claimed. Runtime check kept.";

    internal static bool ArithmeticSafetyEntailed(Context context, IsolatedSolver solver, IEnumerable<BoolExpr> conditions)
    {
        var safety = IsolatedSolver.Simplify(context, context.MkAnd(conditions.ToArray()));
        if (safety.IsTrue)
            return true;
        solver.Push();
        try
        {
            solver.Assert(context.MkNot(safety));
            return solver.Check() == Status.UNSATISFIABLE;
        }
        finally
        {
            solver.Pop();
        }
    }

    public Z3Verifier(
        Context ctx,
        uint timeoutMs = VerificationOptions.DefaultTimeoutMs,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? userTypeRegistry = null,
        bool checkIntegerOverflow = true)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _timeoutMs = timeoutMs;
        _checkIntegerOverflow = checkIntegerOverflow;
        _userTypeRegistry = userTypeRegistry
            ?? new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Verifies a precondition contract.
    /// For preconditions, we check if the precondition itself is satisfiable.
    /// If it's never satisfiable, the function can never be called correctly.
    /// </summary>
    public ContractVerificationResult VerifyPrecondition(
        IReadOnlyList<(string Name, string Type)> parameters,
        RequiresNode precondition)
    {
        var sw = Stopwatch.StartNew();

        if (QuantifierNesting.ContainsNestedQuantifier(precondition.Condition))
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.Unsupported(QuantifierNesting.Refusal)),
                Duration: sw.Elapsed);
        }

        var translator = CreateTranslator();

        // Register true types without minting unused solver sorts.
        foreach (var (name, type) in parameters)
        {
            if (!translator.RegisterVariable(name, type))
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        ContractTranslator.DiagnoseUnsupportedType(type))),
                    Duration: sw.Elapsed);
            }
        }

        precondition = new RequiresNode(precondition.Span,
            translator.NormalizeBclExpression(precondition.Condition), precondition.Message, precondition.Attributes);

        // Positive-whitelist gate (guarantees plan D-G2.3): unsupported is decided by
        // ModeledForms, not by whichever translator branch happens to return null.
        if (!ModeledForms.TryValidate(precondition.Condition, out var preOffending))
        {
            return GateReject(translator, precondition.Condition, preOffending!, sw);
        }

        // Translate the precondition (a raised solver exception is unsupported,
        // never a crash — #822 review M3)
        BoolExpr? preconditionExpr;
        try
        {
            preconditionExpr = translator.TranslateBoolExpr(precondition.Condition);
        }
        catch (Z3Exception ex)
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.Unsupported(
                    $"contract translation raised a solver exception: {ex.Message}. Runtime check kept.")),
                Duration: sw.Elapsed);
        }
        if (preconditionExpr == null)
        {
            return AcceptedButUntranslatable(translator, precondition.Condition, "precondition", sw);
        }

        // For preconditions, we just check if they're satisfiable
        // (i.e., there exists some input that satisfies them)
        // This is informational - preconditions are always kept as runtime checks
        try
        {
            using var solver = new IsolatedSolver(_ctx, _timeoutMs);
            solver.Assert(preconditionExpr);
            foreach (var binding in translator.BindingConstraints)
                solver.Assert(binding);

            var status = solver.Check();
            var warnings = translator.Warnings.Count > 0 ? translator.Warnings.ToList() : null;
            if (status == Status.UNSATISFIABLE && (translator.TouchedStringTheory || translator.TouchedNullableReferenceSort) && translator.TouchedNullTolerantReferenceForm)
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(NonNullModelUnsat)), warnings, sw.Elapsed);

            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.SolverVerdict(
                    status, solver.CheckedSolver, solver.TranslateVariables(translator.Variables), SatPolarity.SatIsProof,
                    unsatNote: "Precondition is never satisfiable - function can never be called correctly"))
                    .WithModelDependencies(translator.QueryModelDependencies),
                warnings,
                sw.Elapsed);
        }
        catch (Z3Exception ex)
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.SolverError(ex)),
                Duration: sw.Elapsed);
        }
    }

    /// <summary>
    /// Verifies a postcondition contract given preconditions.
    /// </summary>
    /// <remarks>
    /// The verification logic:
    /// 1. Assume all preconditions hold (after a vacuity pre-check: an unsatisfiable
    ///    precondition set yields Proven(vacuous) — never a proof that elides checks).
    /// 2. When the postcondition references <c>result</c>, bind it to the function body:
    ///    assert <c>result == encode(body)</c> for bodies inside the encodable surface
    ///    (return-expression and if/else-return compositions). Bodies outside it make the
    ///    obligation Unsupported — never Refuted against an unconstrained result (#807).
    /// 3. Check if (preconditions && result-binding && !postcondition) is satisfiable
    ///    - UNSAT → Proven (no counterexample exists, postcondition always holds when preconditions hold)
    ///    - SAT → Disproven (found a counterexample)
    ///    - UNKNOWN → Unproven (timeout or too complex)
    /// </remarks>
    public ContractVerificationResult VerifyPostcondition(
        IReadOnlyList<(string Name, string Type)> parameters,
        string? outputType,
        IReadOnlyList<RequiresNode> preconditions,
        EnsuresNode postcondition,
        IReadOnlyList<StatementNode>? body = null)
        => VerifyPostconditionForDeclaration(parameters, outputType, preconditions, postcondition, body,
            parametersAreByValue: false);

    internal ContractVerificationResult VerifyPostconditionForDeclaration(
        IReadOnlyList<(string Name, string Type)> parameters,
        string? outputType,
        IReadOnlyList<RequiresNode> preconditions,
        EnsuresNode postcondition,
        IReadOnlyList<StatementNode>? body,
        bool parametersAreByValue)
    {
        var sw = Stopwatch.StartNew();
        if (string.Equals(outputType, "void", StringComparison.OrdinalIgnoreCase))
            outputType = null;

        var translator = CreateTranslator();

        if (preconditions.Select(p => p.Condition).Append(postcondition.Condition)
            .Any(QuantifierNesting.ContainsNestedQuantifier))
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.Unsupported(QuantifierNesting.Refusal)),
                Duration: sw.Elapsed);
        }

        // A parameter named `result` collides with the postcondition result variable:
        // DeclareVariable("result") would silently overwrite it, aliasing the two into one
        // solver constant — a contradictory body binding (e.g. `result == result + 1`) then
        // makes the whole query UNSAT and mints a FALSE Proven that elides the runtime
        // check (G1 review C1). Refuse the shape outright.
        if (!string.IsNullOrEmpty(outputType) && parameters.Any(p => p.Name == "result"))
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "a parameter is named 'result', which collides with the postcondition result variable; rename the parameter. Runtime check kept.")),
                Duration: sw.Elapsed);
        }

        // Register true types; translation mints only the variables this query reads.
        foreach (var (name, type) in parameters)
        {
            if (!translator.RegisterVariable(name, type))
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        ContractTranslator.DiagnoseUnsupportedType(type))),
                    Duration: sw.Elapsed);
            }
        }

        // Result is also lazy: a parameter-only clause need not model its sort.
        if (!string.IsNullOrEmpty(outputType))
        {
            if (!translator.RegisterVariable("result", outputType))
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        ContractTranslator.DiagnoseUnsupportedType(outputType))),
                    Duration: sw.Elapsed);
            }
        }

        var entryPredicates = preconditions;
        preconditions = preconditions.Select(pre => new RequiresNode(pre.Span,
            translator.NormalizeBclExpression(pre.Condition), pre.Message, pre.Attributes)).ToArray();
        postcondition = new EnsuresNode(postcondition.Span,
            translator.NormalizeBclExpression(postcondition.Condition), postcondition.Message, postcondition.Attributes);
        if (AllowEstablishedReferences && parametersAreByValue && preconditions.Count == 0
            && body is [_, ReturnStatementNode { Expression: { } returned }]
            && FunctionBodyEncoder.LeadingNullGuard(body, NullGuards) is { } guarded
            && (returned is ReferenceNode reference && reference.Name == guarded
                    && parameters.Any(p => p.Name == guarded && p.Type is "string" or "str")
                || translator.NormalizeBclExpression(returned) is ArrayLengthNode { Array: ReferenceNode array }
                    && array.Name == guarded && outputType is "int" or "i32")
            && !FunctionBodyEncoder.ContainsArrayElementRead(postcondition.Condition))
        {
            translator.GuardedParameter = guarded;
            body = [body[1]];
        }
        if (body != null)
            body = translator.NormalizeBclBody(body);

        // Positive-whitelist gate over every contract expression in this obligation
        // (guarantees plan D-G2.3).
        foreach (var contractExpr in preconditions.Select(p => p.Condition).Append(postcondition.Condition))
        {
            if (!ModeledForms.TryValidate(contractExpr, out var gateOffending))
            {
                return GateReject(translator, contractExpr, gateOffending!, sw);
            }
        }

        // Translate preconditions
        var preconditionExprs = new List<BoolExpr>();
        if (body != null && FunctionBodyEncoder.ContainsArrayState(body))
        {
            if (preconditions.Any(pre => FunctionBodyEncoder.ContainsArrayElementRead(pre.Condition)))
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "Array-state entry predicates with element reads require modeled refinement rechecks. Runtime check kept.")),
                    Duration: sw.Elapsed);
            translator.EnableArrayState(preconditionExprs, _timeoutMs,
                parameters.Where(parameter => parameter.Type.EndsWith("[]", StringComparison.Ordinal))
                    .Select(parameter => parameter.Name));
        }
        foreach (var pre in preconditions)
        {
            BoolExpr? preExpr;
            try
            {
                preExpr = translator.TranslateBoolExpr(pre.Condition);
            }
            catch (Z3Exception ex)
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        $"contract translation raised a solver exception: {ex.Message}. Runtime check kept.")),
                    Duration: sw.Elapsed);
            }
            if (preExpr == null)
            {
                return AcceptedButUntranslatable(translator, pre.Condition, "precondition", sw);
            }
            preconditionExprs.Add(preExpr);
        }

        // Vacuity pre-check (guarantees plan D-G1.3), run BEFORE postcondition translation
        // and body encoding so a vacuous precondition set reports Calor0719 even when the
        // rest of the obligation is unencodable (G1 review m2). An unsatisfiable
        // precondition set would make the main check UNSAT — a "proof" that holds only
        // because no valid call exists. NOTE: an UNKNOWN pre-check verdict falls through
        // to the main check, so a vacuous-but-hard precondition set can still surface as
        // plain Proven and elide the postcondition check; that elision is runtime-safe
        // ONLY because D-G1.2 always emits precondition guards (an unsatisfiable set makes
        // the body unreachable through them) — the two invariants are load-bearing
        // together (G1 review m1).
        if (preconditionExprs.Count > 0)
        {
            try
            {
                using var preSolver = new IsolatedSolver(_ctx, _timeoutMs);
                foreach (var binding in translator.BindingConstraints)
                    preSolver.Assert(binding);
                foreach (var preExpr in preconditionExprs)
                {
                    preSolver.Assert(preExpr);
                }
                var preconditionStatus = preSolver.Check();
                if (preconditionStatus == Status.UNKNOWN && body != null
                    && FunctionBodyEncoder.ContainsArrayState(body))
                    return ContractVerificationResult.FromOutcome(
                        ProofOutcome.Assign(ProofEvidence.Unsupported(
                            "Array-state entry consistency could not be established. Runtime check kept.")),
                        Duration: sw.Elapsed);
                if (preconditionStatus == Status.UNSATISFIABLE)
                {
                    if ((translator.TouchedStringTheory || translator.TouchedNullableReferenceSort) && translator.TouchedNullTolerantReferenceForm)
                        return ContractVerificationResult.FromOutcome(
                            ProofOutcome.Assign(ProofEvidence.Unsupported(NonNullModelUnsat)), Duration: sw.Elapsed);
                    return ContractVerificationResult.FromOutcome(
                        ProofOutcome.Assign(ProofEvidence.VacuousProof(
                            "Precondition set is unsatisfiable: the postcondition holds vacuously because no valid call exists. Runtime check kept.")),
                        translator.Warnings.Count > 0 ? translator.Warnings.ToList() : null,
                        sw.Elapsed);
                }
                // SAT or UNKNOWN: proceed with the main check.
            }
            catch (Z3Exception ex)
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.SolverError(ex)),
                    Duration: sw.Elapsed);
            }
        }

        var parameterNames = parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        translator.AllowEstablishedStrings = AllowEstablishedReferences;
        translator.EstablishedStringResult = outputType is "string" or "str"
            && FunctionBodyEncoder.ReturnsEstablishedString(body, translator.GuardedParameter);
        var encodeExitState = body != null
            && (FunctionBodyEncoder.WritesParameter(body, parameterNames)
                || FunctionBodyEncoder.ContainsArrayState(body)
                || (!FunctionBodyEncoder.ReferencesResult(postcondition.Condition)
                    && !FunctionBodyEncoder.PreservesEntryState(body, parameterNames)));
        IReadOnlyList<string> bodyModels = Array.Empty<string>();
        BoolExpr? bodyArithmeticSafety = null;
        BoolExpr? normalExit = null;

        // Translate the postcondition
        BoolExpr? postconditionExpr;
        try
        {
            if (encodeExitState)
            {
                translator.AllowEstablishedArrayAllocations = AllowEstablishedReferences;
                Dictionary<string, ExpressionNode>? rechecks = null;
                if (entryPredicates.Count > 0 && FunctionBodyEncoder.WritesParameter(body!, parameterNames))
                {
                    if (!parametersAreByValue || !FunctionBodyEncoder.SupportsRefinedReturn(
                        body!, parameters, outputType, entryPredicates, postcondition.Condition))
                        return ContractVerificationResult.FromOutcome(
                            ProofOutcome.Assign(ProofEvidence.Unsupported(
                                "Parameter writes with entry predicates require a modeled scalar exit claim and assignment-refinement rechecks. Runtime check kept.")),
                            Duration: sw.Elapsed);
                    rechecks = entryPredicates.Where(pre => pre.AssignmentRefinement.HasValue)
                        .ToDictionary(pre => pre.AssignmentRefinement!.Value.Parameter,
                            pre => pre.AssignmentRefinement!.Value.Predicate, StringComparer.Ordinal);
                    var (normal, refusal) = FunctionBodyEncoder.TryEncodePostcondition(
                        translator, _ctx, body!, parameters, parametersAreByValue,
                        outputType, postcondition.Condition, out _, rechecks: rechecks);
                    if (normal is not BoolExpr reachable)
                        return ContractVerificationResult.FromOutcome(
                            ProofOutcome.Assign(ProofEvidence.Unsupported(
                                $"Assignment rechecks cannot be modeled: {refusal}. Runtime check kept.")),
                            Duration: sw.Elapsed);
                    normalExit = reachable;
                }
                var (encoded, reason) = FunctionBodyEncoder.TryEncodePostcondition(
                    translator, _ctx, body!, parameters, parametersAreByValue,
                    outputType, postcondition.Condition, out bodyModels);
                if (encoded is not BoolExpr exitPostcondition)
                    return ContractVerificationResult.FromOutcome(
                        ProofOutcome.Assign(ProofEvidence.Unsupported(
                            translator.DeclarationRefusalReason ??
                            $"The postcondition's exit state cannot be modeled: {reason}. Runtime check kept.")),
                        Duration: sw.Elapsed);
                postconditionExpr = exitPostcondition;
                if (_checkIntegerOverflow)
                {
                    var (safety, safetyReason) = FunctionBodyEncoder.TryEncodePostcondition(
                        translator, _ctx, body!, parameters, parametersAreByValue,
                        outputType, postcondition.Condition, out _, arithmeticSafetyOnly: true, rechecks: rechecks);
                    if (safety is not BoolExpr checkedSafety)
                        return ContractVerificationResult.FromOutcome(
                            ProofOutcome.Assign(ProofEvidence.Unsupported(
                                $"Exit-state checked arithmetic cannot be modeled: {safetyReason}. Runtime check kept.")),
                            Duration: sw.Elapsed);
                    bodyArithmeticSafety = checkedSafety;
                }
            }
            else
                postconditionExpr = translator.TranslateBoolExpr(postcondition.Condition);
        }
        catch (Z3Exception ex)
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.Unsupported(
                    $"contract translation raised a solver exception: {ex.Message}. Runtime check kept.")),
                Duration: sw.Elapsed);
        }
        if (postconditionExpr == null)
        {
            return AcceptedButUntranslatable(translator, postcondition.Condition, "postcondition", sw);
        }

        // Bind `result` to the function body (guarantees plan D-G1.1, #807). Without this
        // binding a result-referencing postcondition is checked against a free variable and
        // "refuted" with a fabricated model. Bodies outside the encodable surface make the
        // obligation honestly Unsupported instead.
        BoolExpr? resultBinding = null;
        IReadOnlyList<BoolExpr> pathConditions = Array.Empty<BoolExpr>();
        if (!encodeExitState && !string.IsNullOrEmpty(outputType)
            && FunctionBodyEncoder.ReferencesResult(postcondition.Condition))
        {
            // Array-returning bodies: the binding `result == xs` does not link the
            // synthetic `result$length`/`xs$length` variables, so a §LEN-carrying
            // postcondition would still see a free length — the #807 hole through a side
            // door (G1 review M2). Unsupported until length linkage is modeled.
            if (outputType.Contains('['))
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "Postcondition references 'result' but array-returning bodies are not yet modeled (result length linkage). Runtime check kept.")),
                    Duration: sw.Elapsed);
            }

            var resultVar = translator.Variables["result"].Expr;
            var (encoded, reason) = FunctionBodyEncoder.TryEncodeResult(
                translator, _ctx, body, parameterNames, out bodyModels);
            if (encoded == null || !encoded.Sort.Equals(resultVar.Sort))
            {
                var why = encoded == null
                    ? reason ?? "the function body is outside the modeled surface"
                    : "the encoded body's solver sort does not match the declared result type";
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        translator.DeclarationRefusalReason ??
                        $"Postcondition references 'result' but {why}. Runtime check kept.")),
                    Duration: sw.Elapsed);
            }
            resultBinding = _ctx.MkEq(resultVar, encoded);
            if (_checkIntegerOverflow)
            {
                var (bodySafety, safetyReason) = FunctionBodyEncoder.TryEncodeResult(
                    translator, _ctx, body, parameterNames, arithmeticSafetyOnly: true);
                if (bodySafety is not BoolExpr safety)
                    return ContractVerificationResult.FromOutcome(
                        ProofOutcome.Assign(ProofEvidence.Unsupported(
                            $"The body's checked arithmetic cannot be modeled: {safetyReason}. Runtime check kept.")),
                        Duration: sw.Elapsed);
                bodyArithmeticSafety = safety;
            }

            // Division/modulo in the body: Z3 totalizes x/0 (bvsdiv(x,0) = -1), so a model
            // exercising a zero divisor is not runtime-reproducible — at runtime that path
            // throws and the postcondition is never evaluated (G1 review M4). Conjoin
            // divisor-nonzero side conditions: refutations become runtime-genuine, and
            // proofs remain elision-safe under §S's normal-return semantics (a throwing
            // path never reaches the check). WS-G2's D-G2.5 will surface this as a named
            // `assumed` condition instead of silently strengthening the query.
            var (divisorConstraints, divisorFailure) =
                FunctionBodyEncoder.CollectDivisorNonZeroConstraints(translator, _ctx, body!);
            if (divisorFailure != null)
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        $"Postcondition references 'result' but {divisorFailure}. Runtime check kept.")),
                    Duration: sw.Elapsed);
            }
            pathConditions = divisorConstraints;
        }

        // W1 Slice 1 (D8): division/modulo INSIDE the contract expressions themselves
        // was totalized (bvsdiv/bvsrem are total) with no side conditions — a proof
        // could rely on x/0 = -1 while runtime evaluation of the same §Q/§S throws.
        // Collect divisor-nonzero side conditions from every contract expression with
        // the same position rules as the body collector; a proof reached under them
        // is demoted to Assumed below (never elides), and a refutation model becomes
        // runtime-genuine (its divisors are nonzero).
        var contractDivisorConditions = new List<BoolExpr>();
        var checkedArithmeticConditions = new List<BoolExpr>();
        var entryContracts = preconditions.Select(p => p.Condition);
        foreach (var contractExpr in encodeExitState ? entryContracts : entryContracts.Append(postcondition.Condition))
        {
            var (contractConstraints, contractDivFailure) =
                FunctionBodyEncoder.CollectDivisorNonZeroConstraintsFromExpression(translator, _ctx, contractExpr);
            if (contractDivFailure != null)
            {
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        $"{contractDivFailure}. Runtime check kept.")),
                    Duration: sw.Elapsed);
            }
            contractDivisorConditions.AddRange(contractConstraints);
            var arithmeticSafety = _checkIntegerOverflow
                ? translator.GetCheckedArithmeticSafety(contractExpr) : _ctx.MkTrue();
            if (arithmeticSafety == null)
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "Contract checked-arithmetic safety could not be modeled. Runtime check kept.")),
                    Duration: sw.Elapsed);
            checkedArithmeticConditions.Add(arithmeticSafety);
        }
        if (encodeExitState && bodyArithmeticSafety != null)
            checkedArithmeticConditions.Add(bodyArithmeticSafety);

        // Create solver and perform verification
        try
        {
            using var solver = new IsolatedSolver(_ctx, _timeoutMs);

            // Assert all preconditions
            foreach (var binding in translator.BindingConstraints)
                solver.Assert(binding);
            foreach (var preExpr in preconditionExprs)
            {
                solver.Assert(preExpr);
            }

            // Constrain result by the function body
            if (resultBinding != null)
            {
                solver.Assert(resultBinding);
            }

            // Divisor-nonzero path conditions (normal-return semantics; see above)
            foreach (var pathCondition in pathConditions)
            {
                solver.Assert(pathCondition);
            }

            // Divisor-nonzero side conditions for the contract expressions (D8).
            // Entailment refinement: when §Q (+ the result binding) already entails
            // every side condition — the guard idiom `§Q (!= y 0)`, or an equality
            // pinning the divisor — the runtime check cannot throw on any valid
            // call, so the proof needs no Assumed demotion. Only side conditions
            // that genuinely restrict the verified state force the demotion.
            var contractDivisionAssumed = false;
            if (contractDivisorConditions.Count > 0)
            {
                solver.Push();
                solver.Assert(_ctx.MkNot(_ctx.MkAnd(contractDivisorConditions.ToArray())));
                var entailed = solver.Check() == Status.UNSATISFIABLE;
                solver.Pop();
                contractDivisionAssumed = !entailed;

                foreach (var contractCondition in contractDivisorConditions)
                {
                    solver.Assert(contractCondition);
                }
            }

            if (bodyArithmeticSafety != null)
                solver.Assert(bodyArithmeticSafety);
            // #1413 (S1 NUM-OVERFLOW-CHECKED, registered assumed): a contract whose checked
            // arithmetic is overflow-sensitive gets Assumed, the strongest outcome the registration
            // allows for it — even when the preconditions rule the overflow out (the entailment the
            // solver used to accept as an unconditional Proven). Only arithmetic the operand-width
            // rule proves cannot overflow stays unconditional (amendment 1.3.2: by rule, no solver).
            var checkedArithmeticAssumed = IsOverflowSensitive(_ctx, checkedArithmeticConditions);
            foreach (var condition in checkedArithmeticConditions)
                solver.Assert(condition);
            if (normalExit != null)
            {
                solver.Assert(normalExit);
                if (solver.Check() != Status.SATISFIABLE)
                    return ContractVerificationResult.FromOutcome(
                        ProofOutcome.Assign(ProofEvidence.Unsupported(
                            "No feasible normal return established after assignment rechecks. Runtime check kept.")),
                        Duration: sw.Elapsed);
            }
            if ((checkedArithmeticAssumed || bodyArithmeticSafety is { IsTrue: false })
                && solver.Check() == Status.UNSATISFIABLE)
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "No overflow-free execution satisfies the modeled assumptions. Runtime check kept.")),
                    Duration: sw.Elapsed);

            // Assert the negation of the postcondition
            // If this is UNSAT, the postcondition always holds when preconditions hold
            solver.Assert(_ctx.MkNot(postconditionExpr));

            var status = solver.Check();
            var warnings = translator.Warnings.Count > 0 ? translator.Warnings.ToList() : null;

            // D-G2.5 (Assumed's first producer): a proof reached under divisor-nonzero
            // side conditions is conditional on §S's normal-return semantics — paths
            // where a divisor is zero throw before the postcondition is evaluated and
            // are unverified. Surface that as `assumed` with the named assumption
            // instead of a silent strengthening: Assumed never elides the runtime
            // check and never aggregates into proven. A refutation under the same
            // side conditions needs no assumption — its model is a genuine
            // non-throwing execution.
            // Includes terms created only while binding the body, not just the contract.
            var stringModelAssumed = translator.RequiresStringAssumption;

            // D14, found the FIFTH time this bar was audited. The string demotion closed the
            // string sort and the docs said in as many words that "numeric and array contracts are
            // unaffected" — which was true and was the hole. Arrays and user-type sorts have the
            // identical total-vs-nullable mismatch.
            var referenceModelAssumed = translator.TouchedNullableReferenceSort;

            if (status == Status.UNSATISFIABLE
                && (pathConditions.Count > 0 || contractDivisionAssumed || stringModelAssumed
                    || referenceModelAssumed || checkedArithmeticAssumed || translator.AssumesArrayParameterSeparation))
            {
                var assumptions = new List<string>();
                var reasons = new List<string>();
                if (checkedArithmeticAssumed)
                {
                    assumptions.Add(CheckedArithmeticAssumption);
                    reasons.Add("checked arithmetic completes without overflow");
                }
                if (pathConditions.Count > 0)
                {
                    assumptions.Add(ExceptionalPathDivisionAssumption);
                    reasons.Add("the body divides or takes a substring, and paths where that throws never reach the postcondition");
                }
                if (contractDivisionAssumed)
                {
                    assumptions.Add(ContractExpressionDivisionAssumption);
                    reasons.Add("the contract expressions divide or take a substring, and a zero divisor (or MinValue ÷ -1 overflow, or an out-of-range substring) would make the runtime contract check itself throw (W1 Slice 1, D8)");
                }
                if (stringModelAssumed)
                {
                    assumptions.Add(StringModelAssumption);
                    reasons.Add("the obligation is carried by the solver's string theory, whose strings are non-null while .NET's are nullable (v0.12, D3/D12); literals are encoded per UTF-16 code unit since #1413, and the canonical assumption text is kept for hash stability");
                }
                if (referenceModelAssumed)
                {
                    assumptions.Add(NullableReferenceModelAssumption);
                    reasons.Add("the obligation is carried by the solver's array or user-type sorts, which are total and non-null while .NET's are nullable references (v0.12, D14)");
                }
                if (translator.AssumesArrayParameterSeparation)
                {
                    assumptions.Add(ArrayParameterSeparationAssumption);
                    reasons.Add("distinct array parameters are modeled as non-aliasing");
                }
                return ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.AssumedProof(
                        $"Proof is conditional on the postcondition's normal-return semantics: {string.Join("; ", reasons)}. Runtime check kept.",
                        assumptions)).WithModelDependencies(bodyModels.Concat(translator.QueryModelDependencies)),
                    warnings,
                    sw.Elapsed);
            }

            // Each exit binds its own SSA return. Model completion would invent a
            // value for the unused public result, not the return on the failing path.
            var witnesses = translator.Variables;
            if (encodeExitState && status == Status.SATISFIABLE)
                witnesses = translator.ExitWitnesses(parameters);
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.SolverVerdict(
                    status, solver.CheckedSolver, solver.TranslateVariables(witnesses), SatPolarity.SatIsRefutation))
                    .WithModelDependencies(bodyModels.Concat(translator.QueryModelDependencies)),
                warnings,
                sw.Elapsed);
        }
        catch (Z3Exception ex)
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.SolverError(ex)),
                Duration: sw.Elapsed);
        }
    }

    /// <summary>
    /// Outcome for a contract expression the whitelist REJECTS (guarantees plan
    /// D-G2.3; labeling per #822 review C1/M2): if the translator nevertheless
    /// supports the form, that IS whitelist drift (the whitelist is too narrow) —
    /// labeled as such; otherwise the legacy diagnosis is composed into the
    /// whitelist framing without duplication.
    /// </summary>
    private static ContractVerificationResult GateReject(
        ContractTranslator translator,
        ExpressionNode expr,
        string offending,
        Stopwatch sw)
    {
        bool translates;
        try
        {
            translates = translator.TranslateBoolExpr(expr) != null;
        }
        catch (Z3Exception)
        {
            translates = false;
        }

        if (translates)
        {
            return ContractVerificationResult.FromOutcome(
                ProofOutcome.Assign(ProofEvidence.Unsupported(
                    $"whitelist drift — the whitelist rejects a form the translator supports ({offending}); please report. Runtime check kept.")),
                Duration: sw.Elapsed);
        }

        // A deliberate refusal (W1 Slice 1: narrow-int arithmetic, mixed-signedness
        // comparison, unknown field/array widths, string.Replace) carries its own
        // reason — prefer it over the generic diagnosis walk.
        string? detail = translator.LastRefusalReason;
        if (detail == null)
        {
            try
            {
                detail = translator.DiagnoseBoolExprFailure(expr) ?? translator.DiagnoseTranslationFailure(expr);
            }
            catch (Z3Exception)
            {
            }
        }

        return ContractVerificationResult.FromOutcome(
            ProofOutcome.Assign(ProofEvidence.Unsupported(
                $"Contract uses a form outside the modeled whitelist ({offending})"
                + (detail != null ? $": {detail}" : ". Runtime check kept."))),
            Duration: sw.Elapsed);
    }

    /// <summary>
    /// Outcome for a whitelist-ACCEPTED contract expression that failed to
    /// translate: a typed diagnosis means unmodeled operand typing (routine,
    /// not drift); no diagnosis at all is genuine whitelist/translator drift
    /// (#822 review C1 — the drift bucket must not be noise).
    /// </summary>
    private static ContractVerificationResult AcceptedButUntranslatable(
        ContractTranslator translator,
        ExpressionNode expr,
        string where,
        Stopwatch sw)
    {
        // A deliberate refusal (W1 Slice 1: narrow-int arithmetic, mixed-signedness
        // comparison, unknown field/array widths, string.Replace) carries its own
        // reason — prefer it over the generic diagnosis walk.
        string? detail = translator.LastRefusalReason;
        if (detail == null)
        {
            try
            {
                detail = translator.DiagnoseBoolExprFailure(expr) ?? translator.DiagnoseTranslationFailure(expr);
            }
            catch (Z3Exception)
            {
            }
        }

        return ContractVerificationResult.FromOutcome(
            ProofOutcome.Assign(ProofEvidence.Unsupported(
                translator.DeclarationRefusalReason ?? (detail != null
                    ? $"Contract form is in the modeled whitelist but its operand typing is not modeled: {detail}. Runtime check kept."
                    : $"whitelist drift — whitelist-accepted form failed to translate with no diagnosis (in {where}). Runtime check kept."))),
            Duration: sw.Elapsed);
    }

    internal (ContractVerificationResult Entry, ContractVerificationResult Preservation,
        ContractVerificationResult? Exit)? VerifyWrittenWhile(
        FunctionNode function, IReadOnlyList<RequiresNode> preconditions)
    {
        if (function.IsAsync || function.Postconditions.Count > 1
            || !IsInt(function.Output?.TypeName)
            || function.Parameters.Any(p => !IsInt(p.TypeName) || p.Modifier != ParameterModifier.None
                || p.Name == "result")
            || function.Body is not [BindStatementNode { IsMutable: true, Initializer: { } initial } local,
                WhileStatementNode { Invariants: [var clause] } loop,
                ReturnStatementNode { Expression: ReferenceNode returned }]
            || !IsInt(local.TypeName) || local.Name == "result" || returned.Name != local.Name
            || loop.Body.Count == 0)
            return null;

        var branch = loop.Body[0] as IfStatementNode;
        var index = branch == null ? 0 : 1;
        if (branch != null && (branch.ElseIfClauses.Count != 0 || branch.ElseBody != null
                || branch.ThenBody is not [BreakStatementNode or ContinueStatementNode or ReturnStatementNode]
                || !Predicate(branch.Condition)
                || branch.ThenBody[0] is ReturnStatementNode ret && (ret.Expression == null || !Atom(ret.Expression)))
            || loop.Body.Count <= index || loop.Body.Count > index + 2
            || loop.Body.Count == index + 2 && loop.Body[^1] is not ContinueStatementNode
            || loop.Body[index] is not AssignmentStatementNode { Target: ReferenceNode target } update
            || target.Name != local.Name)
            return null;

        static bool IsInt(string? type) => type is "int" or "i32";
        bool Atom(ExpressionNode node, bool post = false) => node is ReferenceNode { IsNullLiteral: false } r
            && (r.Name == (post ? "result" : local.Name) || function.Parameters.Any(p => p.Name == r.Name))
            || node is IntLiteralNode { IsUnsigned: false, IsLong: false } literal
                && !ContractTranslator.IsRefusedLiteral(literal);
        bool Predicate(ExpressionNode node, bool post = false) => node switch
        {
            BoolLiteralNode => true,
            BinaryOperationNode { Operator: BinaryOperator.And or BinaryOperator.Or } b =>
                Predicate(b.Left, post) && Predicate(b.Right, post),
            BinaryOperationNode { Operator: BinaryOperator.Equal or BinaryOperator.NotEqual
                or BinaryOperator.LessThan or BinaryOperator.LessOrEqual
                or BinaryOperator.GreaterThan or BinaryOperator.GreaterOrEqual } b => Atom(b.Left, post) && Atom(b.Right, post),
            _ => false
        };

        if (!Atom(initial) || update.Value is not BinaryOperationNode
            { Operator: BinaryOperator.Add or BinaryOperator.Subtract } step
            || !Atom(step.Left) || !Atom(step.Right)
            || !Predicate(loop.Condition) || !Predicate(clause.Condition)
            || preconditions.Any(p => !Predicate(p.Condition) || !ModeledForms.TryValidate(p.Condition, out _))
            || function.Postconditions.Any(p => !Predicate(p.Condition, post: true) || !ModeledForms.TryValidate(p.Condition, out _))
            || !ModeledForms.TryValidate(clause.Condition, out _))
            return null;

        static ContractVerificationResult Refuse(string reason) =>
            ContractVerificationResult.FromOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(reason)));
        try
        {
            var translator = CreateTranslator();
            foreach (var parameter in function.Parameters)
                if (!translator.RegisterVariable(parameter.Name, parameter.TypeName))
                    return null;
            var domain = _ctx.MkTrue();
            foreach (var pre in preconditions)
            {
                if (translator.TranslateBoolExpr(pre.Condition) is not { } condition)
                    return null;
                domain = _ctx.MkAnd(domain, condition);
            }
            if (translator.Translate(initial) is not BitVecExpr start || translator.IsKnownVariable(local.Name)
                || !translator.DeclareVariable(local.Name, "i32"))
                return null;

            // The only write is to this local. Its unconstrained head value is the
            // havoc state; the initializer must constrain entry only, never induction.
            var head = translator.Variables[local.Name].Expr;
            if (translator.TranslateBoolExpr(clause.Condition) is not { } invariant
                || translator.TranslateBoolExpr(loop.Condition) is not { } guard
                || translator.BindSsaValue(step, "i32", out _) is not { } version)
                return null;
            var next = translator.Variables[version.Name].Expr;
            var entryDomain = _ctx.MkAnd(domain, _ctx.MkEq(head, start));
            var enters = _ctx.MkAnd(domain, invariant, guard);
            var backEdge = enters;
            var exits = _ctx.MkAnd(domain, invariant, _ctx.MkNot(guard));
            Expr exitValue = head;
            if (branch != null)
            {
                if (translator.TranslateBoolExpr(branch.Condition) is not { } taken)
                    return null;
                backEdge = _ctx.MkAnd(enters, _ctx.MkNot(taken));
                // A leading continue preserves the unchanged head. A break or
                // return bypasses the update and need not satisfy !guard.
                if (branch.ThenBody[0] is not ContinueStatementNode)
                {
                    var early = _ctx.MkAnd(enters, taken);
                    exits = _ctx.MkOr(exits, early);
                    if (branch.ThenBody[0] is ReturnStatementNode earlyReturn)
                    {
                        if (translator.Translate(earlyReturn.Expression!) is not BitVecExpr value)
                            return null;
                        exitValue = _ctx.MkITE(early, value, head);
                    }
                }
            }
            var entry = Check(entryDomain, invariant);
            var preservation = !Established(entry)
                ? Refuse("Loop preservation requires a non-vacuous entry proof.")
                : _checkIntegerOverflow && (translator.GetCheckedArithmeticSafety(step) is not { } safe
                    || !Entails(backEdge, safe))
                ? Refuse("Checked loop update may overflow; preservation is not established.")
                : Check(backEdge, (BoolExpr)invariant.Substitute(head, next), showTransition: true);
            if (function.Postconditions.Count == 0)
                return (entry, preservation, null);
            if (!Established(entry) || !Established(preservation))
                return (entry, preservation, Refuse("Loop exit requires non-vacuous entry and preservation proofs."));

            var post = function.Postconditions[0].Condition;
            if (!translator.DeclareVariable("result", "i32")
                || translator.TranslateBoolExpr(post) is not { } goal)
                return null;
            var result = translator.Variables["result"].Expr;
            var exitDomain = _ctx.MkAnd(exits, _ctx.MkEq(result, exitValue));
            var exit = Check(exitDomain, goal);
            if (exit.EffectiveOutcome.Status == ProofStatus.Refuted)
            {
                // An arbitrary invariant state need not be reachable. Only report a
                // function counterexample for an exit witnessed at the initial head.
                var reachable = Check(_ctx.MkAnd(exitDomain, entryDomain), goal);
                exit = reachable.EffectiveOutcome.Status == ProofStatus.Refuted ? reachable
                    : Refuse("The invariant is insufficient at loop exit; no reachable refutation was established.");
            }
            return (entry, preservation, exit);

            static bool Established(ContractVerificationResult result) =>
                result.EffectiveOutcome is { Status: ProofStatus.Proven, IsVacuous: false };

            bool Entails(BoolExpr premise, BoolExpr goal)
            {
                using var solver = new IsolatedSolver(_ctx, _timeoutMs);
                solver.Assert(premise, _ctx.MkNot(goal));
                return solver.Check() == Status.UNSATISFIABLE;
            }

            ContractVerificationResult Check(BoolExpr premise, BoolExpr goal, bool showTransition = false)
            {
                using var solver = new IsolatedSolver(_ctx, _timeoutMs);
                solver.Assert(premise);
                if (showTransition)
                    solver.Assert(translator.BindingConstraints.ToArray());
                var feasibility = solver.Check();
                if (feasibility == Status.UNKNOWN)
                    return ContractVerificationResult.FromOutcome(ProofOutcome.Assign(ProofEvidence.SolverVerdict(
                        feasibility, solver.CheckedSolver, solver.TranslateVariables(translator.Variables),
                        SatPolarity.SatIsRefutation)));
                if (feasibility != Status.SATISFIABLE)
                    return Refuse("Loop proof requires a satisfiable, non-vacuous path.");
                solver.Assert(_ctx.MkNot(goal));
                var status = solver.Check();
                var variables = status == Status.SATISFIABLE
                    ? translator.ExitWitnesses(function.Parameters.Select(p => (p.Name, p.TypeName)).ToList()).ToDictionary()
                    : [];
                variables.Remove(version.Name);
                if (showTransition)
                {
                    variables.Remove(local.Name);
                    variables["pre." + local.Name] = (head, "i32");
                    variables["post." + local.Name] = (next, "i32");
                }
                var evidence = ProofEvidence.SolverVerdict(status, solver.CheckedSolver,
                    solver.TranslateVariables(variables), SatPolarity.SatIsRefutation);
                return ContractVerificationResult.FromOutcome(ProofOutcome.Assign(evidence)
                    .WithModelDependencies([ProofModelRegistry.WrittenWhile, ProofModelRegistry.ScalarSsa,
                        .. translator.QueryModelDependencies]));
            }
        }
        catch (Z3Exception ex)
        {
            var error = ContractVerificationResult.FromOutcome(ProofOutcome.Assign(ProofEvidence.SolverError(ex)));
            return (error, error, function.Postconditions.Count == 0 ? null : error);
        }
    }

    private ContractTranslator CreateTranslator()
    {
        var translator = new ContractTranslator(_ctx);
        translator.SetUserTypeRegistry(_userTypeRegistry);
        translator.BoundCalls = BoundCalls;
        return translator;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            // Context is managed externally, don't dispose it here
            _disposed = true;
        }
    }
}

/// <summary>
/// Encodes a function body into a solver expression for the value of <c>result</c>
/// (guarantees plan D-G1.1). The encodable surface is deliberately small and fully sound:
/// value-carrying returns, immutable bindings, typed mutable scalar locals and bounded
/// branching, over expressions the <see cref="ContractTranslator"/> models. Selected
/// by-value parameter writes and straight-line int32 array states are modeled too.
/// Loops, other heap writes and unmodeled calls report Unsupported; a body
/// outside this surface must never be verified against an unconstrained <c>result</c>.
/// </summary>
public static class FunctionBodyEncoder
{
    internal static string? LeadingNullGuard(IReadOnlyList<StatementNode> body,
        IReadOnlyDictionary<BinaryOperationNode, string>? guards) =>
        body is [IfStatementNode { Condition: BinaryOperationNode comparison, ThenBody: [ThrowStatementNode],
            ElseBody: null, ElseIfClauses.Count: 0 }, ..]
            ? guards?.GetValueOrDefault(comparison) : null;

    internal static bool ReturnsEstablishedString(IReadOnlyList<StatementNode>? body, string? guarded)
    {
        if (body is null)
            return false;
        var established = new HashSet<string>(StringComparer.Ordinal);
        if (guarded != null)
            established.Add(guarded);
        static bool Known(ExpressionNode value, HashSet<string> names) => value switch
        {
            StringLiteralNode => true,
            ReferenceNode reference => names.Contains(reference.Name),
            StringOperationNode { Operation: StringOp.Concat } concat => concat.Arguments.All(arg => Known(arg, names)),
            _ => false
        };
        return AllReturns(body, established, 0);

        static bool AllReturns(IReadOnlyList<StatementNode> statements, HashSet<string> names, int depth)
        {
            if (depth > MaxEncodeDepth)
                return false;
            for (var i = 0; i < statements.Count; i++)
            {
                var statement = statements[i];
                if (statement is ReturnStatementNode { Expression: { } result })
                    return i == statements.Count - 1 && Known(result, names);
                if (statement is IfStatementNode { ElseBody: { } otherwise } branch)
                    return i == statements.Count - 1
                        && AllReturns(branch.ThenBody, new(names, StringComparer.Ordinal), depth + 1)
                        && branch.ElseIfClauses.All(c => AllReturns(c.Body, new(names, StringComparer.Ordinal), depth + 1))
                        && AllReturns(otherwise, names, depth + 1);
                if (statement is not BindStatementNode
                    { IsMutable: false, TypeName: null or "string" or "str", Initializer: { } init } binding
                    || !Known(init, names) || !names.Add(binding.Name))
                    return false;
            }
            return false;
        }
    }

    private sealed record BodyBinding(ExpressionNode Value, bool Mutable, string? Type = null,
        ExpressionNode? Recheck = null);
    private sealed class EncodingBudget
    {
        public int Remaining { get; set; } = MaxEncodedSteps;
    }

    internal static bool ContainsArrayState(IReadOnlyList<StatementNode> body)
        => body.Any(statement => ContainsArrayState(statement));

    private static bool ContainsArrayState(AstNode node)
        => node is ArrayCreationNode
            or AssignmentStatementNode { Target: ArrayAccessNode }
            || node is BindStatementNode { TypeName: { } type } && type.EndsWith("[]", StringComparison.Ordinal)
            || Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node).Any(ContainsArrayState);

    internal static bool ContainsArrayElementRead(AstNode node)
        => node is ArrayAccessNode
            || Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node).Any(ContainsArrayElementRead);

    internal static IReadOnlyList<string> GetArrayWriteSet(IReadOnlyList<StatementNode> body)
    {
        var writes = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        void Visit(AstNode node)
        {
            if (!seen.Add(node) || node is LocalFunctionStatementNode or LambdaExpressionNode)
                return;
            var target = node switch
            {
                AssignmentStatementNode assignment => assignment.Target,
                CompoundAssignmentStatementNode compound => compound.Target,
                UnaryOperationNode { Operator: UnaryOperator.PreIncrement or UnaryOperator.PostIncrement
                    or UnaryOperator.PreDecrement or UnaryOperator.PostDecrement } unary => unary.Operand,
                _ => null
            };
            foreach (var location in target == null ? [] : TupleLiteralNode.AssignedLocations(target))
            {
                if (location is ArrayAccessNode access)
                    writes.Add(access.Array is ReferenceNode reference ? reference.Name : "<computed>");
                if (location is MultiDimArrayAccessNode)
                    writes.Add("<computed>");
            }
            foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node))
                Visit(child);
        }
        foreach (var statement in body)
            Visit(statement);
        return writes.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    }

    internal static bool WritesParameter(
        IReadOnlyList<StatementNode> body, IReadOnlySet<string> parameters)
        => body.Any(statement => statement switch
        {
            AssignmentStatementNode assignment => TupleLiteralNode.AssignedLocations(assignment.Target)
                .Any(location => location is ReferenceNode target && parameters.Contains(target.Name)),
            IfStatementNode conditional => WritesParameter(conditional.ThenBody, parameters)
                || conditional.ElseIfClauses.Any(clause => WritesParameter(clause.Body, parameters))
                || (conditional.ElseBody != null && WritesParameter(conditional.ElseBody, parameters)),
            _ => false
        });

    internal static bool SupportsRefinedReturn(
        IReadOnlyList<StatementNode> body, IReadOnlyList<(string Name, string Type)> parameters,
        string? outputType, IReadOnlyList<RequiresNode> predicates, ExpressionNode goal)
    {
        static bool Scalar(string? type) => type is "int" or "i32" or "INT" or "bool" or "BOOL";
        static bool Simple(AstNode node) =>
            (node is not ExpressionNode || node is IntLiteralNode or BoolLiteralNode or ReferenceNode
                or SelfRefNode or BinaryOperationNode or UnaryOperationNode or ConditionalExpressionNode)
            && (node is not BindStatementNode { TypeName: { } type } || Scalar(type))
            && Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node).All(Simple);

        var referenced = parameters.Where(p => ReferencesName(goal, p.Name))
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var readsResult = ReferencesResult(goal);
        var readsReassignedParameter = WritesParameter(body, referenced);
        if (!readsReassignedParameter && !readsResult)
            return false;
        // Inline predicates supply rechecks only for their own targets. A peer
        // write updates its SSA value without refreshing any entry predicate.
        if (readsReassignedParameter && !predicates.Any(pre => pre.AssignmentRefinement.HasValue))
            return false;
        return (outputType == null ? !readsResult : Scalar(outputType))
            && parameters.All(p => Scalar(p.Type))
            && Simple(goal) && body.All(Simple)
            && predicates.All(pre => Simple(pre.Condition) && !ContainsDivision(pre.Condition)
                && !ReferencesResult(pre.Condition));
    }

    internal static (Expr? Result, string? Reason) TryEncodePostcondition(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode> body,
        IReadOnlyList<(string Name, string Type)> parameters,
        bool parametersAreByValue,
        string? outputType,
        ExpressionNode postcondition,
        out IReadOnlyList<string> modelDependencies,
        bool arithmeticSafetyOnly = false,
        IReadOnlyDictionary<string, ExpressionNode>? rechecks = null)
    {
        modelDependencies = Array.Empty<string>();
        if (ContainsDivision(postcondition) || body.Any(ContainsDivision))
            return (null, "division in an exit-state query requires state-aware exceptional-path constraints");
        if (ContainsArrayState(body) && body.Any(statement => statement is not (
            BindStatementNode or AssignmentStatementNode or ReturnStatementNode)))
            return (null, "array-state encoding currently requires a straight-line body");
        var goalParameters = parameters.Select(p => p.Name).ToList();
        if (outputType != null)
            goalParameters.Add("result");
        var undeclared = FindUndeclaredInExpression(postcondition, goalParameters,
            new HashSet<string>(StringComparer.Ordinal));
        if (undeclared != null)
            return (null, $"the postcondition references '{undeclared}', which is not a declared parameter or result");
        if (!parametersAreByValue && WritesParameter(body, parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal)))
            return (null, "parameter writes require declarations confirming value parameters; ref/out aliasing is not modeled");

        var initial = new Dictionary<string, BodyBinding>(StringComparer.Ordinal);
        foreach (var (name, type) in parameters)
            if (parametersAreByValue || type.EndsWith("[]", StringComparison.Ordinal))
                initial.Add(name, new BodyBinding(new ReferenceNode(postcondition.Span, name), Mutable: true, type,
                    rechecks?.GetValueOrDefault(name)));

        (Expr?, string?) AtExit(ExpressionNode? returned, Dictionary<string, BodyBinding> env)
        {
            if ((returned == null) != (outputType == null))
                return (null, "a normal exit does not match the declared return type");
            // A separate Boolean fold through the same branch continuations computes
            // which executions reach a return, independent of the truth of the goal.
            if (rechecks != null && !arithmeticSafetyOnly)
                return (ctx.MkTrue(), null);
            var goalEnv = env;
            if (returned != null)
            {
                // Translate even an unused return: unsupported body operations must
                // not disappear merely because this clause only names parameters.
                if (translator.Translate(returned) == null)
                    return (null, translator.DiagnoseTranslationFailure(returned)
                        ?? "the returned expression is outside the modeled surface");
                if (ReferencesResult(postcondition))
                {
                    string? refusal;
                    var result = translator.IsArrayReference(returned)
                        ? translator.BindArrayValue(returned, outputType, out refusal)
                        : translator.BindSsaValue(returned, outputType, out refusal);
                    if (result == null)
                        return (null, $"the return value {refusal}");
                    goalEnv = new Dictionary<string, BodyBinding>(env, StringComparer.Ordinal)
                    {
                        ["result"] = new BodyBinding(result, Mutable: false)
                    };
                }
            }
            var (goal, reason) = SubstituteBindings(postcondition, goalEnv);
            if (goal == null)
                return (null, reason);
            if (!arithmeticSafetyOnly)
            {
                var translated = translator.TranslateBoolExpr(goal);
                return (translated, translated == null ? translator.DiagnoseTranslationFailure(goal)
                    ?? "the exit postcondition is outside the modeled surface" : null);
            }
            var goalSafety = translator.GetCheckedArithmeticSafety(goal);
            var returnSafety = returned == null ? ctx.MkTrue() : translator.GetCheckedArithmeticSafety(returned);
            return goalSafety == null || returnSafety == null
                ? (null, "return or postcondition arithmetic is outside the modeled surface")
                : (ctx.MkAnd(goalSafety, returnSafety), null);
        }

        return TryEncodeBody(translator, ctx, body, parameters.Select(p => p.Name).ToArray(),
            out modelDependencies, arithmeticSafetyOnly, initial, AtExit, outputType == null);
    }

    internal static bool ContainsDivision(AstNode node)
        => node is BinaryOperationNode { Operator: BinaryOperator.Divide or BinaryOperator.Modulo }
            || Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node).Any(ContainsDivision);

    internal static bool PreservesEntryState(
        IReadOnlyList<StatementNode> body, IReadOnlySet<string> parameters,
        IReadOnlySet<string>? enclosingLocals = null)
    {
        var locals = new HashSet<string>(enclosingLocals ?? parameters, StringComparer.Ordinal);
        foreach (var statement in body)
        {
            var safe = statement switch
            {
                ReturnStatementNode ret => ret.Expression == null || IsStatePreservingExpression(ret.Expression, locals),
                BindStatementNode bind => !parameters.Contains(bind.Name)
                    && IsWidthNeutralBindingType(bind.TypeName)
                    && bind.Initializer != null && IsStatePreservingExpression(bind.Initializer, locals),
                IfStatementNode conditional => IsStatePreservingExpression(conditional.Condition, locals)
                    && PreservesEntryState(conditional.ThenBody, parameters, locals)
                    && conditional.ElseIfClauses.All(c => IsStatePreservingExpression(c.Condition, locals)
                        && PreservesEntryState(c.Body, parameters, locals))
                    && (conditional.ElseBody == null || PreservesEntryState(conditional.ElseBody, parameters, locals)),
                _ => false
            };
            if (!safe)
                return false;
            if (statement is BindStatementNode binding)
                locals.Add(binding.Name);
        }
        return true;
    }

    private static bool IsStatePreservingExpression(ExpressionNode expression, IReadOnlySet<string> locals) => expression switch
    {
        IntLiteralNode or BoolLiteralNode or StringLiteralNode or FloatLiteralNode => true,
        ReferenceNode reference => locals.Contains(reference.Name),
        UnaryOperationNode unary => unary.Operator is UnaryOperator.Negate or UnaryOperator.Not or UnaryOperator.BitwiseNot
            && IsStatePreservingExpression(unary.Operand, locals),
        BinaryOperationNode binary => IsStatePreservingExpression(binary.Left, locals)
            && IsStatePreservingExpression(binary.Right, locals),
        ConditionalExpressionNode conditional => IsStatePreservingExpression(conditional.Condition, locals)
            && IsStatePreservingExpression(conditional.WhenTrue, locals)
            && IsStatePreservingExpression(conditional.WhenFalse, locals),
        _ => false
    };

    /// <summary>
    /// Attempts to encode the body as a single solver expression for the returned value.
    /// Returns the expression, or null with a human-readable reason.
    /// Every reference in the body's expressions must be a declared parameter
    /// (<paramref name="declaredParameters"/>) or a scoped local. Validate this before
    /// encoding as well as refusing undeclared references in the translator.
    /// </summary>
    public static (Expr? Result, string? Reason) TryEncodeResult(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode>? body,
        IReadOnlyCollection<string> declaredParameters,
        bool arithmeticSafetyOnly = false)
        => TryEncodeResult(translator, ctx, body, declaredParameters, out _, arithmeticSafetyOnly);

    internal static (Expr? Result, string? Reason) TryEncodeResult(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode>? body,
        IReadOnlyCollection<string> declaredParameters,
        out IReadOnlyList<string> modelDependencies,
        bool arithmeticSafetyOnly = false)
        => TryEncodeBody(translator, ctx, body, declaredParameters, out modelDependencies,
            arithmeticSafetyOnly, new Dictionary<string, BodyBinding>(StringComparer.Ordinal));

    private static (Expr? Result, string? Reason) TryEncodeBody(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode>? body,
        IReadOnlyCollection<string> declaredParameters,
        out IReadOnlyList<string> modelDependencies,
        bool arithmeticSafetyOnly,
        Dictionary<string, BodyBinding> initial,
        Func<ExpressionNode?, Dictionary<string, BodyBinding>, (Expr?, string?)>? atExit = null,
        bool allowFallthrough = false)
    {
        modelDependencies = Array.Empty<string>();
        if (body == null || body.Count == 0)
            return (null, "the function body is empty or unavailable");

        // Immutable §B bindings encode by SSA-style AST substitution (guarantees
        // plan D-G3.1): the env maps a bound name to its (already-substituted)
        // initializer tree, applied at each use site before translation. The env
        // is copy-on-extend. Branch continuations preserve outer mutable versions
        // without leaking branch-local bindings and cache by exit state. Semantics note:
        // unused immutable values need not appear in the result, but array
        // bounds and divisor conditions still apply at the binding site.
        // M1 (#824 review): a binding whose name collides with a parameter makes
        // the divisor collector (which walks UNSUBSTITUTED trees) resolve the
        // name to the parameter while the encoder sees the binding — a wrong
        // Assumed on API-driven ASTs. Calor0255 forbids the shape in legal
        // source; refuse it here for unchecked-AST callers.
        var shadowing = FindParameterShadowingBinding(body, declaredParameters);
        if (shadowing != null)
            return (null, $"the body binds '{shadowing}', which shadows a parameter of the same name");

        var undeclared = FindUndeclaredReference(
            body, declaredParameters, boundNames: new HashSet<string>(StringComparer.Ordinal));
        if (undeclared != null)
            return (null, $"the body references '{undeclared}', which is not a declared parameter");

        var models = new HashSet<string>(StringComparer.Ordinal);
        if (atExit != null)
            models.Add(ProofModelRegistry.ScalarSsa);
        if (ContainsArrayState(body))
            models.Add(ProofModelRegistry.ArrayState);
        var result = EncodeSequence(
            translator, ctx, body, 0,
            env: initial,
            depth: 0,
            continuation: allowFallthrough && atExit != null ? env => atExit(null, env) : null,
            arithmeticSafetyOnly,
            models, new EncodingBudget(), atExit);
        if (result.Result != null)
            modelDependencies = models.OrderBy(model => model, StringComparer.Ordinal).ToArray();
        return result;
    }

    /// <summary>
    /// Binding type annotations the encoder can preserve under substitution:
    /// the translator's default 32-bit integer family, bool, and string. Any
    /// other width changes runtime arithmetic semantics the substituted tree
    /// would not reflect (#824 review C1).
    /// </summary>
    private static bool IsWidthNeutralBindingType(string? typeName) =>
        // Two spelling families: compact/source ("i32") for direct-AST callers,
        // and the parser's expanded forms ("INT"; width-annotated variants like
        // "INT[bits=64][signed=true]" are deliberately NOT listed — width or
        // signedness changes are exactly what substitution cannot preserve).
        typeName is null
            or "i32" or "int" or "Int32" or "System.Int32" or "INT"
            or "bool" or "BOOL"
            or "str" or "string" or "STRING";

    /// <summary>Maximum branch-nesting depth the encoder follows (D-G3.1 "bounded").</summary>
    private const int MaxEncodeDepth = 32;
    private const int MaxEncodedSteps = 1_024;

    /// <summary>Maximum node count of a substituted expression (guards SSA blowup on chains).</summary>
    private const int MaxSubstitutedNodes = 10_000;

    private static string? FindParameterShadowingBinding(
        IReadOnlyList<StatementNode> statements,
        IReadOnlyCollection<string> declaredParameters)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case BindStatementNode bind when declaredParameters.Contains(bind.Name):
                    return bind.Name;
                case IfStatementNode ifStmt:
                    var hit = FindParameterShadowingBinding(ifStmt.ThenBody, declaredParameters)
                        ?? ifStmt.ElseIfClauses
                            .Select(c => FindParameterShadowingBinding(c.Body, declaredParameters))
                            .FirstOrDefault(h => h != null)
                        ?? (ifStmt.ElseBody != null
                            ? FindParameterShadowingBinding(ifStmt.ElseBody, declaredParameters)
                            : null);
                    if (hit != null)
                        return hit;
                    break;
            }
        }
        return null;
    }

    /// <summary>
    /// Walks the encodable statement surface (returns, bindings, if/elseif/else) and
    /// reports the first reference whose base identifier is neither a declared
    /// parameter nor a §B name bound EARLIER in flow order — or a marker for an
    /// expression kind the walker does not model (conservative: such bodies fail
    /// encoding rather than risk translating against an auto-declared free
    /// variable). Branch-local bindings do not escape their branch.
    /// </summary>
    private static string? FindUndeclaredReference(
        IReadOnlyList<StatementNode> statements,
        IReadOnlyCollection<string> declaredParameters,
        HashSet<string> boundNames)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case ReturnStatementNode ret:
                    if (ret.Expression != null)
                    {
                        var hit = FindUndeclaredInExpression(ret.Expression, declaredParameters, boundNames);
                        if (hit != null)
                            return hit;
                    }
                    break;

                case BindStatementNode bind:
                    if (bind.Initializer != null)
                    {
                        var initHit = FindUndeclaredInExpression(bind.Initializer, declaredParameters, boundNames);
                        if (initHit != null)
                            return initHit;
                    }
                    boundNames = new HashSet<string>(boundNames, StringComparer.Ordinal) { bind.Name };
                    break;

                case AssignmentStatementNode assignment when assignment.Target is ReferenceNode target:
                    var targetHit = FindUndeclaredInExpression(target, declaredParameters, boundNames);
                    if (targetHit != null)
                        return targetHit;
                    var assignedHit = FindUndeclaredInExpression(assignment.Value, declaredParameters, boundNames);
                    if (assignedHit != null)
                        return assignedHit;
                    break;

                case AssignmentStatementNode assignment:
                    var storeHit = FindUndeclaredInExpression(assignment.Target, declaredParameters, boundNames)
                        ?? FindUndeclaredInExpression(assignment.Value, declaredParameters, boundNames);
                    if (storeHit != null)
                        return storeHit;
                    break;

                case IfStatementNode ifStmt:
                    var condHit = FindUndeclaredInExpression(ifStmt.Condition, declaredParameters, boundNames);
                    if (condHit != null)
                        return condHit;
                    var thenHit = FindUndeclaredReference(
                        ifStmt.ThenBody, declaredParameters, new HashSet<string>(boundNames, StringComparer.Ordinal));
                    if (thenHit != null)
                        return thenHit;
                    foreach (var clause in ifStmt.ElseIfClauses)
                    {
                        var clauseCondHit = FindUndeclaredInExpression(clause.Condition, declaredParameters, boundNames);
                        if (clauseCondHit != null)
                            return clauseCondHit;
                        var clauseHit = FindUndeclaredReference(
                            clause.Body, declaredParameters, new HashSet<string>(boundNames, StringComparer.Ordinal));
                        if (clauseHit != null)
                            return clauseHit;
                    }
                    if (ifStmt.ElseBody != null)
                    {
                        var elseHit = FindUndeclaredReference(
                            ifStmt.ElseBody, declaredParameters, new HashSet<string>(boundNames, StringComparer.Ordinal));
                        if (elseHit != null)
                            return elseHit;
                    }
                    break;

                // Other statement kinds make EncodeSequence bail before translating,
                // so their expressions are never handed to the translator.
            }
        }
        return null;
    }

        private static string? FindUndeclaredInExpression(
        ExpressionNode expr,
        IReadOnlyCollection<string> declaredParameters,
        IReadOnlyCollection<string> boundNames)
    {
        switch (expr)
        {
            case IntLiteralNode or FloatLiteralNode or BoolLiteralNode or StringLiteralNode:
                return null;
            case ReferenceNode r:
            {
                var baseName = r.Name.Split('.')[0];
                return declaredParameters.Contains(baseName) || boundNames.Contains(baseName) ? null : r.Name;
            }
            case BinaryOperationNode b:
                return FindUndeclaredInExpression(b.Left, declaredParameters, boundNames)
                    ?? FindUndeclaredInExpression(b.Right, declaredParameters, boundNames);
            case UnaryOperationNode u:
                return FindUndeclaredInExpression(u.Operand, declaredParameters, boundNames);
            case ConditionalExpressionNode c:
                return FindUndeclaredInExpression(c.Condition, declaredParameters, boundNames)
                    ?? FindUndeclaredInExpression(c.WhenTrue, declaredParameters, boundNames)
                    ?? FindUndeclaredInExpression(c.WhenFalse, declaredParameters, boundNames);
            case ArrayAccessNode a:
                return FindUndeclaredInExpression(a.Array, declaredParameters, boundNames)
                    ?? FindUndeclaredInExpression(a.Index, declaredParameters, boundNames);
            case ArrayLengthNode al:
                return FindUndeclaredInExpression(al.Array, declaredParameters, boundNames);
            case ArrayCreationNode creation:
                foreach (var child in creation.Initializer.Concat(
                    creation.Size == null ? [] : new[] { creation.Size }))
                {
                    var hit = FindUndeclaredInExpression(child, declaredParameters, boundNames);
                    if (hit != null)
                        return hit;
                }
                return null;
            case FieldAccessNode fa:
                return FindUndeclaredInExpression(fa.Target, declaredParameters, boundNames);
            case StringOperationNode sop:
            {
                foreach (var arg in sop.Arguments)
                {
                    var hit = FindUndeclaredInExpression(arg, declaredParameters, boundNames);
                    if (hit != null)
                        return hit;
                }
                return null;
            }
            default:
                // Unknown expression kind: refuse rather than risk the translator
                // auto-declaring something inside it.
                return $"<{expr.GetType().Name}>";
        }
    }

    /// <summary>
    /// Collects divisor-nonzero side conditions for division/modulo in the body's
    /// encodable expressions (G1 review M4): Z3 totalizes x/0, so without these a
    /// refutation model may exercise a divisor of zero — a path that throws at runtime
    /// and never evaluates the postcondition. SOUNDNESS RULE (G1 re-verification
    /// C1-new): a bare `divisor != 0` assumption is only valid for a divisor that is
    /// evaluated on EVERY normal-return execution — a divisor inside a branch body,
    /// an elseif condition, a statement after branching, the right operand of a
    /// short-circuiting &amp;&amp;/||, or a conditional-expression arm is evaluated only on
    /// some paths, and asserting it globally excludes violating inputs on the OTHER
    /// paths (a false Proven that deletes the runtime check). Conditionally-evaluated
    /// division therefore reports a failure and the obligation becomes Unsupported —
    /// until a path-guarded encoding (guard =&gt; divisor != 0) lands with D-G2.5.
    /// Collection stops at the first return in a statement list: dead code must not
    /// constrain the query either.
    /// </summary>
    /// <summary>
    /// W1 Slice 1 (D8): collects divisor-nonzero side conditions for division/modulo
    /// inside a CONTRACT expression (§Q/§S), which the translator otherwise totalizes
    /// (bvsdiv/bvsrem are total; runtime evaluation of the same expression throws on a
    /// zero divisor). Same position rules as the body collector: a divisor in a
    /// conditionally-evaluated position (short-circuit RHS, ?: arm) reports a failure
    /// and the obligation becomes Unsupported.
    /// </summary>
    public static (IReadOnlyList<BoolExpr> Constraints, string? Failure) CollectDivisorNonZeroConstraintsFromExpression(
        ContractTranslator translator,
        Context ctx,
        ExpressionNode expr)
    {
        var constraints = new List<BoolExpr>();
        var failure = CollectDivisorsFromExpression(translator, ctx, expr, constraints, conditional: false);
        if (failure != null)
        {
            failure = failure.Replace("the body contains", "the contract expression contains");
        }
        return (constraints, failure);
    }

    public static (IReadOnlyList<BoolExpr> Constraints, string? Failure) CollectDivisorNonZeroConstraints(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode> statements)
    {
        var constraints = new List<BoolExpr>();
        var failure = CollectDivisorsFromStatements(translator, ctx, statements, constraints, conditional: false);
        return (constraints, failure);
    }

    private static string? CollectDivisorsFromStatements(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode> statements,
        List<BoolExpr> constraints,
        bool conditional)
    {
        // #1413 review round 3: a side condition over a body local is not substituted (that would
        // re-evaluate the initializer at each use and change its integer promotion); the
        // translator cannot see the local, so the condition fails to model and the result is
        // Unsupported.
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case ReturnStatementNode ret:
                    if (ret.Expression != null)
                    {
                        var retFailure = CollectDivisorsFromExpression(translator, ctx, ret.Expression, constraints, conditional);
                        if (retFailure != null)
                            return retFailure;
                    }
                    // Everything after a return is dead code — it is never evaluated
                    // and must not contribute constraints.
                    return null;

                case BindStatementNode bind when bind.Initializer != null:
                    // A binding's initializer evaluates AT THE BINDING SITE (eagerly,
                    // once) — divisors inside it take the binding's own position
                    // conditionality, not the use sites' (D-G3.1: SSA substitution
                    // moves the expression to use sites for the ENCODING, but runtime
                    // evaluation order stays here). An unused dividing initializer
                    // still throws at runtime on a zero divisor, so its side
                    // condition genuinely holds on every normal-return path.
                    var bindFailure = CollectDivisorsFromExpression(translator, ctx, bind.Initializer, constraints, conditional);
                    if (bindFailure != null)
                        return bindFailure;
                    break;

                case AssignmentStatementNode assignment:
                    var assignmentFailure = CollectDivisorsFromExpression(
                        translator, ctx, assignment.Value, constraints, conditional);
                    if (assignmentFailure != null)
                        return assignmentFailure;
                    break;

                case IfStatementNode ifStmt:
                {
                    // The if's own condition is evaluated whenever this statement is
                    // reached; branch bodies, elseif conditions (evaluated only when
                    // prior conditions were false), the else body, and every statement
                    // AFTER the if (reached only via fall-through) are conditional.
                    var condFailure = CollectDivisorsFromExpression(translator, ctx, ifStmt.Condition, constraints, conditional);
                    if (condFailure != null)
                        return condFailure;
                    var thenFailure = CollectDivisorsFromStatements(translator, ctx, ifStmt.ThenBody, constraints, conditional: true);
                    if (thenFailure != null)
                        return thenFailure;
                    foreach (var clause in ifStmt.ElseIfClauses)
                    {
                        var clauseCondFailure = CollectDivisorsFromExpression(translator, ctx, clause.Condition, constraints, conditional: true);
                        if (clauseCondFailure != null)
                            return clauseCondFailure;
                        var clauseFailure = CollectDivisorsFromStatements(translator, ctx, clause.Body, constraints, conditional: true);
                        if (clauseFailure != null)
                            return clauseFailure;
                    }
                    if (ifStmt.ElseBody != null)
                    {
                        var elseFailure = CollectDivisorsFromStatements(translator, ctx, ifStmt.ElseBody, constraints, conditional: true);
                        if (elseFailure != null)
                            return elseFailure;
                    }
                    conditional = true;
                    break;
                }
            }
        }
        return null;
    }

    private static string? CollectDivisorsFromExpression(
        ContractTranslator translator,
        Context ctx,
        ExpressionNode expr,
        List<BoolExpr> constraints,
        bool conditional)
    {
        switch (expr)
        {
            case BinaryOperationNode b:
            {
                // Short-circuit operators: the right operand is evaluated only when
                // the left didn't decide the result — conditional territory.
                var rightConditional = conditional
                    || b.Operator is BinaryOperator.And or BinaryOperator.Or;

                var leftFailure = CollectDivisorsFromExpression(translator, ctx, b.Left, constraints, conditional);
                if (leftFailure != null)
                    return leftFailure;
                var rightFailure = CollectDivisorsFromExpression(translator, ctx, b.Right, constraints, rightConditional);
                if (rightFailure != null)
                    return rightFailure;
                if (b.Operator is BinaryOperator.Divide or BinaryOperator.Modulo)
                {
                    // A literal divisor that is neither 0 nor −1 can never throw
                    // (no DivideByZeroException, no MinValue÷−1 OverflowException):
                    // no side condition, no demotion (W1 Slice 1).
                    var literalDivisor = b.Right as IntLiteralNode;
                    var isSafeLiteral = literalDivisor != null
                        && (literalDivisor.IsUnsigned
                            ? literalDivisor.UnsignedValue != 0
                            : literalDivisor.Value != 0 && literalDivisor.Value != -1);
                    if (isSafeLiteral)
                    {
                        return null;
                    }
                    if (conditional)
                    {
                        return "the body contains division/modulo in a conditionally-evaluated position, "
                            + "which is not yet modeled for exception-path soundness (a path-guarded encoding is planned)";
                    }
                    var operands = translator.GetDivModOperands(b.Left, b.Right);
                    if (operands == null)
                        return "a division/modulo divisor could not be modeled for the non-zero side condition";
                    var (dividend, divisor, signedDivision) = operands.Value;

                    // A literal −1 divisor cannot be zero — skip the zero condition.
                    var isNegOneLiteral = literalDivisor != null
                        && !literalDivisor.IsUnsigned && literalDivisor.Value == -1;
                    if (!isNegOneLiteral)
                    {
                        constraints.Add(ctx.MkNot(ctx.MkEq(divisor, ctx.MkBV(0, divisor.SortSize))));
                    }

                    // Signed division: MinValue ÷ −1 throws OverflowException in C#
                    // (checked AND unchecked) while bvsdiv wraps to MinValue — a
                    // proof relying on that state would elide a check that throws
                    // (review #833 C4). Same demote-unless-entailed machinery.
                    if (signedDivision)
                    {
                        var w = dividend.SortSize;
                        var minValue = ctx.MkBVSHL(ctx.MkBV(1, w), ctx.MkBV(w - 1, w));
                        var negOne = ctx.MkBVNeg(ctx.MkBV(1, w));
                        constraints.Add(ctx.MkNot(ctx.MkAnd(
                            ctx.MkEq(dividend, minValue),
                            ctx.MkEq(divisor, negOne))));
                    }
                }
                return null;
            }
            case UnaryOperationNode u:
                return CollectDivisorsFromExpression(translator, ctx, u.Operand, constraints, conditional);
            case ConditionalExpressionNode c:
                return CollectDivisorsFromExpression(translator, ctx, c.Condition, constraints, conditional)
                    ?? CollectDivisorsFromExpression(translator, ctx, c.WhenTrue, constraints, conditional: true)
                    ?? CollectDivisorsFromExpression(translator, ctx, c.WhenFalse, constraints, conditional: true);
            // Review #833 C5: these previously fell to the default (no constraints,
            // no failure) — a division inside `(-> p q)`'s consequent or a
            // quantifier body was silently uncovered, and the emitted short-circuit
            // check could throw where the proof said nothing. The consequent of an
            // implication is conditionally evaluated (`!p || q`); quantifier bodies
            // are evaluated per-element with varying bound values — both take the
            // conditional-position rule (division there → Unsupported).
            case ImplicationExpressionNode imp:
                return CollectDivisorsFromExpression(translator, ctx, imp.Antecedent, constraints, conditional)
                    ?? CollectDivisorsFromExpression(translator, ctx, imp.Consequent, constraints, conditional: true);
            case ForallExpressionNode forall:
                return CollectDivisorsFromExpression(translator, ctx, forall.Body, constraints, conditional: true);
            case ExistsExpressionNode exists:
                return CollectDivisorsFromExpression(translator, ctx, exists.Body, constraints, conditional: true);
            case ArrayAccessNode a:
                return CollectDivisorsFromExpression(translator, ctx, a.Array, constraints, conditional)
                    ?? CollectDivisorsFromExpression(translator, ctx, a.Index, constraints, conditional);
            case ArrayLengthNode al:
                return CollectDivisorsFromExpression(translator, ctx, al.Array, constraints, conditional);
            case FieldAccessNode fa:
                return CollectDivisorsFromExpression(translator, ctx, fa.Target, constraints, conditional);
            case StringOperationNode sop:
            {
                foreach (var arg in sop.Arguments)
                {
                    var failure = CollectDivisorsFromExpression(translator, ctx, arg, constraints, conditional);
                    if (failure != null)
                        return failure;
                }
                // #1413 (S1 STR-OPS-COUNT-INDEX): Substring and IndexOf-with-start throw
                // outside their range while the solver's versions are total. Same rule as a
                // divisor: an unconditional range condition is a side condition; one in a
                // conditionally-evaluated position is not modeled.
                var range = translator.GetStringRangeCondition(sop);
                if (range == null)
                    return "a string operation's index range could not be modeled";
                if (range.IsTrue)
                    return null;
                if (conditional)
                {
                    return "the body contains an indexed string operation (Substring/IndexOf with a start) "
                        + "in a conditionally-evaluated position, which is not yet modeled for exception-path soundness";
                }
                constraints.Add(range);
                return null;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Encodes a statement list starting at <paramref name="index"/>. When control can fall
    /// past the end of the list, <paramref name="continuation"/> encodes the statements that
    /// follow (guard-clause style: an if without an else falls through to the next statement).
    /// <paramref name="env"/> carries immutable substitutions and fresh mutable versions.
    /// Continuations receive the branch's exit state and restore its lexical scope.
    /// </summary>
    private static (Expr? Result, string? Reason) EncodeSequence(
        ContractTranslator translator,
        Context ctx,
        IReadOnlyList<StatementNode> statements,
        int index,
        Dictionary<string, BodyBinding> env,
        int depth,
        Func<Dictionary<string, BodyBinding>, (Expr?, string?)>? continuation,
        bool arithmeticSafetyOnly,
        ISet<string> modelDependencies,
        EncodingBudget budget,
        Func<ExpressionNode?, Dictionary<string, BodyBinding>, (Expr?, string?)>? atExit = null)
    {
        if (depth > MaxEncodeDepth)
            return (null, $"branch nesting exceeds the encoder's bound ({MaxEncodeDepth})");
        if (--budget.Remaining < 0)
            return (null, $"the body exceeds the encoder's state budget ({MaxEncodedSteps} steps)");

        if (index >= statements.Count)
        {
            return continuation != null
                ? continuation(env)
                : (null, "not all paths through the body end in a value-carrying return");
        }

        switch (statements[index])
        {
            case ReturnStatementNode ret when ret.Expression != null:
            {
                var (substituted, substReason) = SubstituteBindings(ret.Expression, env);
                if (substituted == null)
                    return (null, substReason);
                if (substituted is ArrayCreationNode creation)
                {
                    substituted = translator.BindArrayValue(substituted, null, out substReason);
                    if (substituted == null)
                        return (null, substReason);
                    if (arithmeticSafetyOnly && atExit != null)
                    {
                        var (exit, reason) = atExit(substituted, env);
                        var safety = translator.GetCheckedArithmeticSafety(creation);
                        return exit is BoolExpr exitSafety && safety != null
                            ? (ctx.MkAnd(safety, exitSafety), null)
                            : (null, reason ?? "returned array initializer arithmetic is not modeled");
                    }
                }
                if (atExit != null)
                    return atExit(substituted, env);
                var value = arithmeticSafetyOnly
                    ? translator.GetCheckedArithmeticSafety(substituted)
                    : translator.Translate(substituted);
                return value != null
                    ? (value, null)
                    : (null, translator.DiagnoseTranslationFailure(substituted)
                        ?? "a returned expression is outside the modeled surface");
            }

            case ReturnStatementNode:
                return atExit != null ? atExit(null, env) : (null, "a return statement carries no value");

            case BindStatementNode bind:
            {
                if (bind.Initializer == null)
                    return (null, "the body contains a binding without an initializer");
                if (bind.Name == "result")
                    return (null, "the body binds the name 'result', which collides with the postcondition result variable");
                // C1 (#824 review): substitution ERASES the binding's type
                // annotation, but the annotation changes runtime arithmetic width
                // at every use site (§B{t:i64} INT:2147483647 → t+1 is 64-bit at
                // runtime, 32-bit-wrapped in the encoding → false Proven, check
                // deleted). Only width-neutral annotations are encodable;
                // widening/narrowing bindings refuse. Conservative loss recorded:
                // an i64 binding over i64-typed operands would be consistent but
                // is refused too — width-matching inference is future work.
                var arrayType = bind.TypeName?.EndsWith("[]", StringComparison.Ordinal) == true;
                if (!arrayType && !IsWidthNeutralBindingType(bind.TypeName))
                    return (null, $"the body binds '{bind.Name}' with type '{bind.TypeName}', whose width semantics substitution cannot preserve");

                var (substInit, initReason) = SubstituteBindings(bind.Initializer, env);
                if (substInit == null)
                    return (null, initReason);

                if (arrayType || substInit is ArrayCreationNode || translator.IsArrayReference(substInit))
                {
                    if (env.ContainsKey(bind.Name))
                        return (null, "rebinding a local with another declaration is not modeled");
                    var array = translator.BindArrayValue(substInit, bind.TypeName, out var arrayRefusal,
                        immutableSource: !bind.IsMutable);
                    if (array == null)
                        return (null, $"array local '{bind.Name}' {arrayRefusal}");
                    var arrays = new Dictionary<string, BodyBinding>(env, StringComparer.Ordinal)
                    {
                        [bind.Name] = new BodyBinding(array, bind.IsMutable, bind.TypeName ?? "i32[]")
                    };
                    var tail = EncodeSequence(translator, ctx, statements, index + 1, arrays, depth,
                        continuation, arithmeticSafetyOnly, modelDependencies, budget, atExit);
                    if (!arithmeticSafetyOnly || tail.Result == null)
                        return tail;
                    var arraySafety = translator.GetCheckedArithmeticSafety(substInit);
                    return arraySafety == null ? (null, "array initializer arithmetic is not modeled")
                        : (ctx.MkAnd(arraySafety, (BoolExpr)tail.Result), null);
                }

                // An int local is not a constant expression: uint + intVariable
                // promotes to long, while uint + positiveIntLiteral promotes to uint.
                ExpressionNode? boundValue;
                if (bind.IsMutable)
                {
                    if (env.ContainsKey(bind.Name))
                        return (null, "rebinding a mutable local with another declaration is not yet modeled");
                    boundValue = translator.BindSsaValue(substInit, bind.TypeName, out var refusal);
                    if (boundValue == null)
                        return (null, $"mutable local '{bind.Name}' {refusal}");
                    modelDependencies.Add(ProofModelRegistry.ScalarSsa);
                }
                else
                {
                    // An unused initializer still executes, including length and element reads.
                    if (modelDependencies.Contains(ProofModelRegistry.ArrayState)
                        && translator.Translate(substInit) == null)
                        return (null, translator.DiagnoseTranslationFailure(substInit)
                            ?? "binding initializer is outside the array-state model");
                    boundValue = substInit is IntLiteralNode { IsUnsigned: false, IsLong: false } literal
                        ? translator.BindInt32Constant(literal)
                        : substInit.AsSubstitutedValue();
                }
                if (boundValue == null)
                    return (null, "the binding initializer is an INT: literal outside the int32 range (D2)");
                var extended = new Dictionary<string, BodyBinding>(env, StringComparer.Ordinal)
                {
                    [bind.Name] = new BodyBinding(boundValue, bind.IsMutable)
                };
                var result = EncodeSequence(
                    translator, ctx, statements, index + 1, extended, depth, continuation,
                    arithmeticSafetyOnly, modelDependencies, budget, atExit);
                if (!arithmeticSafetyOnly || result.Result == null)
                    return result;
                var initializerSafety = translator.GetCheckedArithmeticSafety(substInit);
                return initializerSafety == null
                    ? (null, "binding initializer arithmetic safety is outside the modeled surface")
                    : (ctx.MkAnd(initializerSafety, (BoolExpr)result.Result), null);
            }

            case AssignmentStatementNode { Target: ArrayAccessNode { Array: ReferenceNode target } access } store:
            {
                if (!env.TryGetValue(target.Name, out var binding) || binding.Value is not ReferenceNode previous)
                    return (null, $"array store target '{target.Name}' has no modeled reference");
                var (offset, offsetReason) = SubstituteBindings(access.Index, env);
                var (value, valueReason) = SubstituteBindings(store.Value, env);
                if (offset == null || value == null)
                    return (null, offsetReason ?? valueReason);
                var next = translator.BindArrayStore(previous, offset, value, out var refusal);
                if (next == null)
                    return (null, $"array store {refusal}");
                var identity = translator.GetArrayIdentity(previous);
                var updated = new Dictionary<string, BodyBinding>(env, StringComparer.Ordinal);
                foreach (var (name, alias) in env)
                    if (alias.Value is ReferenceNode reference && translator.IsArrayReference(reference)
                        && translator.GetArrayIdentity(reference) == identity)
                        updated[name] = alias with { Value = next };
                var tail = EncodeSequence(translator, ctx, statements, index + 1, updated, depth,
                    continuation, arithmeticSafetyOnly, modelDependencies, budget, atExit);
                if (!arithmeticSafetyOnly || tail.Result == null)
                    return tail;
                var offsetSafety = translator.GetCheckedArithmeticSafety(offset);
                var valueSafety = translator.GetCheckedArithmeticSafety(value);
                return offsetSafety == null || valueSafety == null
                    ? (null, "array store arithmetic is outside the modeled surface")
                    : (ctx.MkAnd(offsetSafety, valueSafety, (BoolExpr)tail.Result), null);
            }

            case AssignmentStatementNode assignment when assignment.Target is ReferenceNode target:
            {
                if (!env.TryGetValue(target.Name, out var binding)
                    || !binding.Mutable || binding.Value is not ReferenceNode previous)
                {
                    return (null, $"assignment to '{target.Name}' is not a modeled mutable local");
                }
                if (!IsWidthNeutralBindingType(binding.Type))
                    return (null, $"parameter '{target.Name}' has a width outside the modeled mutation surface");
                var (value, reason) = SubstituteBindings(assignment.Value, env);
                if (value == null)
                    return (null, reason);
                var next = translator.BindSsaValue(
                    value, binding.Type ?? translator.Variables[previous.Name].Type, out var refusal);
                if (next == null)
                    return (null, $"assignment to '{target.Name}' {refusal}");
                modelDependencies.Add(ProofModelRegistry.ScalarSsa);
                var updated = new Dictionary<string, BodyBinding>(env, StringComparer.Ordinal)
                {
                    [target.Name] = binding with { Value = next }
                };
                var result = EncodeSequence(
                    translator, ctx, statements, index + 1, updated, depth, continuation,
                    arithmeticSafetyOnly, modelDependencies, budget, atExit);
                if (binding.Recheck != null && result.Result is BoolExpr tail)
                {
                    // Named reads still see the pre-write environment. Only # reads the candidate.
                    var (predicate, failure) = SubstituteBindings(binding.Recheck, env);
                    if (predicate == null)
                        return (null, failure);
                    var condition = RefinementPreconditions.SubstituteSelf(predicate, next);
                    var guard = arithmeticSafetyOnly
                        ? translator.GetCheckedArithmeticSafety(condition)
                        : translator.TranslateBoolExpr(condition);
                    if (guard == null)
                        return (null, "the assignment refinement is outside the modeled surface");
                    result = (ctx.MkAnd(guard, tail), null);
                }
                if (!arithmeticSafetyOnly || result.Result == null)
                    return result;
                var safety = translator.GetCheckedArithmeticSafety(value);
                return safety == null
                    ? (null, "assignment arithmetic safety is outside the modeled surface")
                    : (ctx.MkAnd(safety, (BoolExpr)result.Result), null);
            }

            case IfStatementNode ifStmt:
            {
                var tails = new Dictionary<Dictionary<string, BodyBinding>, (Expr?, string?)>();
                (Expr?, string?) FallThrough(Dictionary<string, BodyBinding> branchEnv)
                {
                    // Only existing mutable names escape a branch. Cache by actual
                    // exit state, not the pre-branch state that a write invalidates.
                    var changed = env.Any(pair => pair.Value.Mutable && pair.Value != branchEnv[pair.Key]);
                    var key = changed ? branchEnv : env;
                    if (tails.TryGetValue(key, out var cached))
                        return cached;
                    var scoped = env;
                    if (changed)
                    {
                        scoped = new Dictionary<string, BodyBinding>(env, StringComparer.Ordinal);
                        foreach (var (name, binding) in env)
                            if (binding.Mutable)
                                scoped[name] = branchEnv[name];
                    }
                    var tail = EncodeSequence(translator, ctx, statements, index + 1,
                        scoped, depth, continuation, arithmeticSafetyOnly, modelDependencies, budget, atExit);
                    tails.Add(key, tail);
                    return tail;
                }

                var (elseValue, elseReason) = ifStmt.ElseBody != null
                    ? EncodeSequence(translator, ctx, ifStmt.ElseBody, 0, env, depth + 1, FallThrough,
                        arithmeticSafetyOnly, modelDependencies, budget, atExit)
                    : FallThrough(env);
                if (elseValue == null)
                    return (null, elseReason);

                for (int i = ifStmt.ElseIfClauses.Count - 1; i >= 0; i--)
                {
                    var clause = ifStmt.ElseIfClauses[i];
                    var (clauseCondSubst, clauseCondReason) = SubstituteBindings(clause.Condition, env);
                    if (clauseCondSubst == null)
                        return (null, clauseCondReason);
                    var clauseCond = translator.TranslateBoolExpr(clauseCondSubst);
                    if (clauseCond == null)
                        return (null, "an elseif condition is outside the modeled surface");
                    var (clauseValue, clauseReason) = EncodeSequence(
                        translator, ctx, clause.Body, 0, env, depth + 1, FallThrough,
                        arithmeticSafetyOnly, modelDependencies, budget, atExit);
                    if (clauseValue == null)
                        return (null, clauseReason);
                    if (!clauseValue.Sort.Equals(elseValue.Sort))
                        return (null, "branches return values of different solver sorts");
                    elseValue = ctx.MkITE(clauseCond, clauseValue, elseValue);
                    if (arithmeticSafetyOnly)
                    {
                        var clauseSafety = translator.GetCheckedArithmeticSafety(clauseCondSubst);
                        if (clauseSafety == null)
                            return (null, "elseif arithmetic safety is outside the modeled surface");
                        elseValue = ctx.MkAnd(clauseSafety, (BoolExpr)elseValue);
                    }
                }

                var (condSubst, condReason) = SubstituteBindings(ifStmt.Condition, env);
                if (condSubst == null)
                    return (null, condReason);
                var cond = translator.TranslateBoolExpr(condSubst);
                if (cond == null)
                    return (null, "an if condition is outside the modeled surface");
                var (thenValue, thenReason) = EncodeSequence(
                    translator, ctx, ifStmt.ThenBody, 0, env, depth + 1, FallThrough,
                    arithmeticSafetyOnly, modelDependencies, budget, atExit);
                if (thenValue == null)
                    return (null, thenReason);
                if (!thenValue.Sort.Equals(elseValue.Sort))
                    return (null, "branches return values of different solver sorts");

                var combined = ctx.MkITE(cond, thenValue, elseValue);
                if (!arithmeticSafetyOnly)
                    return (combined, null);
                var conditionSafety = translator.GetCheckedArithmeticSafety(condSubst);
                return conditionSafety == null
                    ? (null, "if arithmetic safety is outside the modeled surface")
                    : (ctx.MkAnd(conditionSafety, (BoolExpr)combined), null);
            }

            default:
                return (null, $"the body contains a statement outside the modeled surface ({statements[index].GetType().Name})");
        }
    }

    /// <summary>
    /// Applies the SSA env to an expression: every reference to a bound name is replaced
    /// by its (already-substituted) initializer tree. Returns null with a reason when the
    /// expression contains a kind substitution does not model (conservative: such
    /// expressions must not slip through with a bound reference intact) or when the
    /// result exceeds the size bound.
    /// </summary>
    private static (ExpressionNode? Result, string? Reason) SubstituteBindings(
        ExpressionNode expr,
        Dictionary<string, BodyBinding> env)
    {
        if (env.Count == 0)
            return (expr, null);

        var substituted = SubstituteCore(expr, env, out var failure);
        if (substituted == null)
            return (null, failure ?? "substitution failed");

        if (CountNodes(substituted) > MaxSubstitutedNodes)
            return (null, $"the binding chain expands past the encoder's size bound ({MaxSubstitutedNodes} nodes)");

        return (substituted, null);
    }

    private static ExpressionNode? SubstituteCore(
        ExpressionNode expr,
        Dictionary<string, BodyBinding> env,
        out string? failure)
    {
        failure = null;
        switch (expr)
        {
            case IntLiteralNode or BoolLiteralNode or StringLiteralNode or FloatLiteralNode or SelfRefNode:
                return expr;

            case ReferenceNode r:
                return env.TryGetValue(r.Name, out var replacement) ? replacement.Value : expr;

            case BinaryOperationNode b:
            {
                var left = SubstituteCore(b.Left, env, out failure);
                if (left == null) return null;
                var right = SubstituteCore(b.Right, env, out failure);
                if (right == null) return null;
                return ReferenceEquals(left, b.Left) && ReferenceEquals(right, b.Right)
                    ? b
                    : new BinaryOperationNode(b.Span, b.Operator, left, right);
            }

            case UnaryOperationNode u:
            {
                var operand = SubstituteCore(u.Operand, env, out failure);
                if (operand == null) return null;
                return ReferenceEquals(operand, u.Operand) ? u : new UnaryOperationNode(u.Span, u.Operator, operand);
            }

            case ConditionalExpressionNode c:
            {
                var condition = SubstituteCore(c.Condition, env, out failure);
                if (condition == null) return null;
                var whenTrue = SubstituteCore(c.WhenTrue, env, out failure);
                if (whenTrue == null) return null;
                var whenFalse = SubstituteCore(c.WhenFalse, env, out failure);
                if (whenFalse == null) return null;
                return ReferenceEquals(condition, c.Condition)
                        && ReferenceEquals(whenTrue, c.WhenTrue)
                        && ReferenceEquals(whenFalse, c.WhenFalse)
                    ? c
                    : new ConditionalExpressionNode(c.Span, condition, whenTrue, whenFalse);
            }

            case ArrayAccessNode a:
            {
                var array = SubstituteCore(a.Array, env, out failure);
                if (array == null) return null;
                var indexExpr = SubstituteCore(a.Index, env, out failure);
                if (indexExpr == null) return null;
                return ReferenceEquals(array, a.Array) && ReferenceEquals(indexExpr, a.Index)
                    ? a
                    : new ArrayAccessNode(a.Span, array, indexExpr);
            }

            case ArrayLengthNode al:
            {
                var array = SubstituteCore(al.Array, env, out failure);
                if (array == null) return null;
                return ReferenceEquals(array, al.Array) ? al : new ArrayLengthNode(al.Span, array);
            }

            case ArrayCreationNode creation:
            {
                ExpressionNode? size = null;
                if (creation.Size != null)
                {
                    size = SubstituteCore(creation.Size, env, out failure);
                    if (size == null) return null;
                }
                var initializer = new List<ExpressionNode>();
                foreach (var element in creation.Initializer)
                {
                    var substituted = SubstituteCore(element, env, out failure);
                    if (substituted == null) return null;
                    initializer.Add(substituted);
                }
                return new ArrayCreationNode(creation.Span, creation.Id, creation.Name, creation.ElementType,
                    size, initializer, creation.Attributes, creation.ElementTypeSpan);
            }

            case FieldAccessNode fa:
            {
                var target = SubstituteCore(fa.Target, env, out failure);
                if (target == null) return null;
                return ReferenceEquals(target, fa.Target) ? fa : new FieldAccessNode(fa.Span, target, fa.FieldName);
            }

            case StringOperationNode sop:
            {
                var args = new List<ExpressionNode>(sop.Arguments.Count);
                var changed = false;
                foreach (var arg in sop.Arguments)
                {
                    var substArg = SubstituteCore(arg, env, out failure);
                    if (substArg == null) return null;
                    changed |= !ReferenceEquals(substArg, arg);
                    args.Add(substArg);
                }
                return changed ? new StringOperationNode(sop.Span, sop.Operation, args, sop.ComparisonMode) : sop;
            }

            default:
                // Conservative: an unmodeled expression kind could carry a bound
                // reference we cannot rewrite — refuse rather than translate a
                // stale name (the translator would auto-declare arrays, G1 M3).
                failure = $"the body contains an expression kind substitution does not model ({expr.GetType().Name})";
                return null;
        }
    }

    private static int CountNodes(ExpressionNode expr) =>
        1 + Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(expr)
            .Sum(CountAstNodes);

    private static int CountAstNodes(AstNode node) =>
        1 + Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node)
            .Sum(CountAstNodes);

    /// <summary>
    /// True when the expression references the special <c>result</c> identifier — bare or
    /// as the base of a dotted reference (<c>result.Field</c> lexes as a single dotted
    /// ReferenceNode, G1 review M1) — ignoring occurrences shadowed by a quantifier bound
    /// variable of the same name.
    /// </summary>
    public static bool ReferencesResult(ExpressionNode expr) => ReferencesName(expr, "result");

    private static bool ReferencesName(ExpressionNode expr, string name)
    {
        if (expr is ReferenceNode reference)
        {
            return reference.Name == name
                   || reference.Name.StartsWith(name + ".", StringComparison.Ordinal);
        }

        if (expr is ForallExpressionNode forall
            && forall.BoundVariables.Any(variable => variable.Name == name))
        {
            return false;
        }

        if (expr is ExistsExpressionNode exists
            && exists.BoundVariables.Any(variable => variable.Name == name))
        {
            return false;
        }

        return Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(expr)
            .Any(child => ReferencesNameInNode(child, name));
    }

    private static bool ReferencesNameInNode(AstNode node, string name)
    {
        if (node is ExpressionNode expression)
            return ReferencesName(expression, name);

        return Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node)
            .Any(child => ReferencesNameInNode(child, name));
    }

}

/// <summary>
/// A solver whose every <see cref="Check"/> runs in a fresh Z3 context, so that its verdict
/// depends only on the asserted formulas and the context configuration, not on the history of the
/// context that built them (#1135).
/// </summary>
/// <remarks>
/// <para>
/// Why: the .NET Z3 binding releases a native AST when the garbage collector finalizes its
/// wrapper, and Z3 recycles the ids of released ASTs. In a long-lived context the ids of the
/// terms a query creates, and so the order Z3's heuristics visit them in, therefore depend on
/// when the GC ran. On the same tree the solver's work (rlimit count) for one query varied up to
/// threefold between runs, and was identical when no GC ran. The F-4 oracle's one observed flip
/// on an identical tree was such a query, a 64-bit array-element precondition, timing out at the
/// 5 s per-check limit (#1135, run 33139062112, <c>case-000307</c>); its siblings take 30 to 65 ms.
/// </para>
/// <para>
/// How: assertions are recorded in their push scopes. <see cref="Check"/> translates them into a
/// new context with the building context's settings (<see cref="Z3ContextFactory.CreateLike"/>; a
/// deterministic traversal, and nothing else lives there), creates a solver with the same timeout,
/// and checks. Z3's default solver picks its engine by whether it has seen a push or an assertion
/// after a check (its incremental mode); that choice is replayed, so each check runs the engine the
/// shared-context solver ran. The query, the timeout, the settings, and the engine are unchanged.
/// What is lost is the incremental solver's state from earlier checks of the same solver (learned
/// clauses, phases): a satisfiable check can return a different, equally valid model (so a
/// different counterexample), and a check near the timeout can finish differently. That state was
/// itself GC-dependent.
/// </para>
/// <para>
/// A context this factory did not create has unknown settings; then the check runs in that
/// context itself, as before, without the isolation.
/// </para>
/// <para>
/// With this class and <see cref="Simplify"/>, two runs of the oracle, one under GC stress, one
/// with the server GC and no tiered compilation, issued byte-identical queries with identical
/// rlimit counts (2,382 checks).
/// </para>
/// <para>
/// The checked solver and its context stay alive until the next <see cref="Check"/> or
/// <see cref="Dispose"/>, so the model and the unknown-reason can be read through
/// <see cref="CheckedSolver"/> with variables mapped by <see cref="TranslateVariables"/>.
/// </para>
/// </remarks>
public sealed class IsolatedSolver : IDisposable
{
    private readonly List<List<BoolExpr>> _scopes = [[]];
    private readonly Context _source;
    private readonly uint _timeoutMs;
    private bool _incremental;
    private bool _checked;
    private Context? _checkContext;
    private bool _ownsCheckContext;
    private Solver? _checkSolver;

    /// <param name="source">The context the asserted terms are built in.</param>
    /// <param name="timeoutMs">The per-check timeout.</param>
    public IsolatedSolver(Context source, uint timeoutMs)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _timeoutMs = timeoutMs;
    }

    /// <summary>Adds constraints to the current scope.</summary>
    public void Assert(params BoolExpr[] constraints)
    {
        // Z3's default solver switches to incremental mode on an assertion after a check.
        if (_checked)
            _incremental = true;
        _scopes[^1].AddRange(constraints);
    }

    /// <summary>Opens a scope. Like Z3's default solver, this switches to incremental mode.</summary>
    public void Push()
    {
        _incremental = true;
        _scopes.Add([]);
    }

    /// <summary>Discards the innermost scope and its constraints.</summary>
    public void Pop()
    {
        if (_scopes.Count == 1)
            throw new InvalidOperationException("Pop without a matching Push.");
        _scopes.RemoveAt(_scopes.Count - 1);
    }

    /// <summary>
    /// Checks the current constraints in a fresh context. Releases the previous check's
    /// solver and context.
    /// </summary>
    public Status Check()
    {
        ReleaseCheck();
        _checked = true;

        var fresh = Z3ContextFactory.CreateLike(_source);
        var context = fresh ?? _source;
        _checkContext = context;
        _ownsCheckContext = fresh != null;
        var solver = context.MkSolver();
        _checkSolver = solver;
        solver.Set("timeout", _timeoutMs);
        if (_incremental)
        {
            // A push switches Z3's default solver to incremental mode for good; popping it
            // again keeps the base-level assertions at the base level, as in the source solver.
            solver.Push();
            solver.Pop();
        }

        for (var level = 0; level < _scopes.Count; level++)
        {
            if (level > 0)
                solver.Push();
            foreach (var constraint in _scopes[level])
                solver.Assert(fresh == null ? constraint : (BoolExpr)constraint.Translate(fresh));
        }

        return solver.Check();
    }

    /// <summary>
    /// <see cref="Expr.Simplify"/> run in a fresh context with <paramref name="context"/>'s
    /// settings, with the result translated back into <paramref name="context"/>. Z3's rewriter
    /// orders the arguments of commutative operators by term id, so simplifying in a long-lived
    /// context gives an argument order that depends on when the GC released earlier terms
    /// (#1135), and the order reaches the solver.
    /// </summary>
    public static BoolExpr Simplify(Context context, BoolExpr expr)
    {
        using var isolated = Z3ContextFactory.CreateLike(context);
        if (isolated == null)
            return (BoolExpr)expr.Simplify();
        var simplified = (BoolExpr)expr.Translate(isolated).Simplify();
        return (BoolExpr)simplified.Translate(context);
    }

    /// <summary>The solver of the last <see cref="Check"/>, for its model and unknown-reason.</summary>
    public Solver CheckedSolver =>
        _checkSolver ?? throw new InvalidOperationException("Check has not been called.");

    /// <summary>
    /// Maps translator variables into the last check's context, so the model of
    /// <see cref="CheckedSolver"/> can evaluate them.
    /// </summary>
    public IReadOnlyDictionary<string, (Expr Expr, string Type)> TranslateVariables(
        IReadOnlyDictionary<string, (Expr Expr, string Type)> variables)
    {
        var context = _checkContext
            ?? throw new InvalidOperationException("Check has not been called.");
        if (!_ownsCheckContext)
            return variables;
        var translated = new Dictionary<string, (Expr Expr, string Type)>(variables.Count);
        foreach (var (name, (expr, type)) in variables)
        {
            try
            {
                translated[name] = (expr.Translate(context), type);
            }
            catch (Z3Exception)
            {
                // Keep the original: evaluating it fails, and Counterexample.FromModel records
                // that binding as "<eval failed>" instead of losing the whole verdict.
                translated[name] = (expr, type);
            }
        }
        return translated;
    }

    public void Dispose() => ReleaseCheck();

    private void ReleaseCheck()
    {
        _checkSolver?.Dispose();
        _checkSolver = null;
        if (_ownsCheckContext)
            _checkContext?.Dispose();
        _checkContext = null;
        _ownsCheckContext = false;
    }
}

/// <summary>
/// #1413 (S1 row QNT-NESTED, registered unsupported-refused): for the registered nested bounded
/// forall the emitter rejects the runtime lowering (<c>Calor0326</c>), yet the verifier reported
/// it <c>Proven</c>. As a conservative restriction, the verifier channels (contracts,
/// obligations and their assumptions, implications, guard validation) refuse any quantifier
/// inside another — including forms the emitter can lower, such as a bounded inner quantifier
/// under <c>(cast bool …)</c>. It applies to the expression the verifier sees, after
/// simplification.
/// </summary>
internal static class QuantifierNesting
{
    public const string Refusal =
        "nested quantifiers are not verified (the runtime lowering of a quantifier inside another is generally rejected, Calor0326). Runtime check kept.";

    public static bool ContainsNestedQuantifier(ExpressionNode expression)
        => DescendantsAndSelf(expression)
            .Where(IsQuantifier)
            .Any(quantifier => DescendantsAndSelf(quantifier).Skip(1).Any(IsQuantifier));

    private static bool IsQuantifier(AstNode node)
        => node is ForallExpressionNode or ExistsExpressionNode;

    private static IEnumerable<AstNode> DescendantsAndSelf(AstNode node)
    {
        yield return node;
        foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
        {
            foreach (var descendant in DescendantsAndSelf(child))
                yield return descendant;
        }
    }
}
