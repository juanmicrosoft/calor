using System.Diagnostics;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Verification.Z3;
using Microsoft.Z3;

namespace Calor.Compiler.Verification.Obligations;

/// <summary>
/// Solves obligations using Z3 with the assume-negate-check pattern.
/// Follows the same pattern as Z3Verifier.VerifyPostcondition().
/// </summary>
public sealed class ObligationSolver : IDisposable
{
    private readonly Context _ctx;
    private readonly uint _timeoutMs;
    private HashSet<string> _propertyNames = new(StringComparer.Ordinal);
    private bool _opaqueMembers;
    private bool _checkIntegerOverflow = true;
    private bool _allowEstablishedReferences;
    private bool _disposed;

    public ObligationSolver(Context ctx, uint timeoutMs = VerificationOptions.DefaultTimeoutMs)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _timeoutMs = timeoutMs;
    }

    /// <summary>
    /// Solve all pending obligations in the tracker.
    /// </summary>
    public void SolveAll(
        ObligationTracker tracker,
        ModuleNode module)
        => SolveAll(tracker, module, null);

    internal void SolveAll(ObligationTracker tracker, ModuleNode module,
        Binder? binder)
    {
        _checkIntegerOverflow = module.ShouldCheckIntegerOverflow();
        _allowEstablishedReferences = !module.HasObliviousNullability();
        _propertyNames = FactCollector.PropertyNames(module);
        _opaqueMembers = FactCollector.HasOpaqueMembers(module);
        // Build a lookup of function info for parameter declarations
        var functionInfo = BuildFunctionInfo(module);
        var userTypeRegistry = ContractTranslator.BuildUserTypeRegistry(module);

        foreach (var obligation in tracker.Obligations)
        {
            if (obligation.Status != ObligationStatus.Pending)
                continue;

            if (functionInfo.TryGetValue(obligation.FunctionId, out var info))
            {
                SolveObligation(obligation, info, userTypeRegistry, binder);
            }
            else
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    $"Function '{obligation.FunctionId}' not found")));
            }
        }
    }

    private void SolveObligation(
        Obligation obligation,
        FunctionInfo info,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> userTypeRegistry,
        Binder? binder)
    {
        var sw = Stopwatch.StartNew();

        // #1413 review: a parameter named `result` would share the return value's solver
        // constant, turning the parameter's refinement into a "proof" of the return's.
        if (obligation.Kind == ObligationKind.RefinementReturn && info.Parameters.Any(p => p.Name == "result"))
        {
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                "a parameter is named 'result', which collides with the return value. Runtime check kept.")));
            return;
        }

        // #1413 review: raw C# in an entry predicate runs before the body and may change any state.
        if (info.Facts.HasOpaqueEntry || info.Preconditions.Any(pre => FactCollector.IsOpaque(pre.Condition)))
        {
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                "an entry predicate contains raw C#, whose effects are not modeled. Runtime check kept.")));
            return;
        }

        // The condition, and every assumption the query could use, must be free of nesting.
        if (QuantifierNesting.ContainsNestedQuantifier(obligation.Condition)
            || info.Preconditions.Any(pre => QuantifierNesting.ContainsNestedQuantifier(pre.Condition))
            || obligation.Kind != ObligationKind.RefinementEntry
               && info.CollectedFacts.Any(fact => fact.AppliesTo(obligation.Span)
                   && QuantifierNesting.ContainsNestedQuantifier(fact.Fact)))
        {
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(QuantifierNesting.Refusal)));
            obligation.SolverDuration = sw.Elapsed;
            return;
        }

        var translator = new ContractTranslator(_ctx)
        {
            AllowEstablishedStrings = _allowEstablishedReferences,
            BoundCalls = binder?.BoundVerificationCalls
        };
        if (_allowEstablishedReferences && info.Preconditions.Count == 0
            && obligation.Kind == ObligationKind.ProofObligation
            && !FunctionBodyEncoder.ContainsArrayElementRead(obligation.Condition)
            && info.Facts.GuardedParameterAtProof(obligation.Span, binder?.VerificationNullGuards) is { } guarded
            && info.Parameters.Any(p => p.Name == guarded && p.TypeName is "string" or "str"))
            translator.GuardedParameter = guarded;
        translator.SetUserTypeRegistry(userTypeRegistry);

        // Register each true type; only terms translated into this query mint sorts.
        foreach (var (name, type) in info.Parameters)
        {
            var solverType = ResolveRefinementBaseType(type, info.RefinementTypes);
            if (!translator.RegisterVariable(name, solverType))
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    ContractTranslator.DiagnoseUnsupportedType(solverType))));
                obligation.SolverDuration = sw.Elapsed;
                return;
            }
        }

        // Declare extra variables (e.g., indexed type size parameters)
        foreach (var (name, type) in info.ExtraVariables)
        {
            // Only declare if not already declared (could overlap with a parameter name)
            if (!translator.IsKnownVariable(name))
            {
                if (!translator.RegisterVariable(name, type))
                {
                    obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                        ContractTranslator.DiagnoseUnsupportedType(type))));
                    return;
                }
            }
        }

        if (obligation.Kind == ObligationKind.RefinementReturn
            && info.OutputType is not null
            && !translator.RegisterVariable(
                "result",
                ResolveRefinementBaseType(info.OutputType, info.RefinementTypes)))
        {
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                ContractTranslator.DiagnoseUnsupportedType(info.OutputType))));
            obligation.SolverDuration = sw.Elapsed;
            return;
        }

        // Keep immutable proofs on their original path. Only retry an unresolved
        // local with a complete scalar prefix, before declaring any local equations.
        var localEquations = new List<BoolExpr>();
        var localDefinitions = new List<ExpressionNode>();
        var resolvedLocals = new HashSet<string>(StringComparer.Ordinal);
        BoolExpr? scalarCondition = null;
        BoolExpr? scalarSafety = null;
        IReadOnlyList<string> bodyModels = [];
        if (obligation.Kind == ObligationKind.ProofObligation)
        {
            var locals = new List<(string Name, string? TypeName, ExpressionNode Definition)>();
            var refusal = info.Facts.ResolveProofLocals(
                obligation.Condition, translator.KnownVariableNames.ToHashSet(StringComparer.Ordinal), locals,
                translator.NormalizeBclExpression);
            if (refusal != null && info.Preconditions.Count == 0 && info.ExtraVariables.Count == 0
                && info.Parameters.All(p => p.TypeName is "int" or "i32" or "INT" or "bool" or "BOOL")
                && info.Facts.ScalarProofBody(obligation.Condition) is { } body)
            {
                var parameters = info.Parameters.Select(p => p.Name).ToArray();
                var (value, reason) = FunctionBodyEncoder.TryEncodeResult(
                    translator, _ctx, body, parameters, out bodyModels);
                scalarCondition = value as BoolExpr;
                if (scalarCondition != null && _checkIntegerOverflow)
                    scalarSafety = FunctionBodyEncoder.TryEncodeResult(
                        translator, _ctx, body, parameters, arithmeticSafetyOnly: true).Result as BoolExpr;
                refusal = scalarCondition == null ? reason ?? refusal : null;
                locals.Clear();
            }
            foreach (var (name, typeName, definition) in locals)
            {
                if (refusal != null)
                    break;
                var type = typeName == null ? null : ResolveRefinementBaseType(typeName, info.RefinementTypes);
                if (translator.DeclareBoundLocal(name, type, definition, out var why, immutableProofLocal: true) is { } equation)
                {
                    localEquations.Add(equation);
                    localDefinitions.Add(definition);
                    resolvedLocals.Add(name);
                }
                else
                {
                    refusal = $"local '{name}' {why}";
                }
            }
            if (refusal != null)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    translator.DeclarationRefusalReason ?? refusal + ". Runtime check kept.")));
                obligation.SolverDuration = sw.Elapsed;
                return;
            }
        }

        // Refinement predicates use # for the constrained entry or return value.
        // so # in the predicate resolves to the parameter being checked
        if (obligation.Kind is ObligationKind.RefinementEntry
                or ObligationKind.RefinementReturn
                or ObligationKind.Subtype
            && obligation.ParameterName != null)
        {
            translator.PushSelfVariable(obligation.ParameterName);
        }

        BoolExpr? indexBound = null;
        if (obligation.Kind == ObligationKind.IndexBounds && info.Preconditions.Count == 0)
        {
            if (info.Facts.AllocationAtIndex(obligation.Span) is { Initializer: ArrayCreationNode creation } binding)
            {
                translator.AllowEstablishedArrayAllocations = _allowEstablishedReferences;
                if (translator.BindArrayValue(creation, binding.TypeName, out var refusal,
                    !binding.IsMutable && !binding.IsCollectionStatementForm, binding.Name) == null)
                {
                    obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                        $"Array local '{binding.Name}' {refusal}. Runtime check kept.")));
                    return;
                }
            }
            // The throw establishes only non-nullness. The independent length test must
            // resolve to the same parameter, not a similarly named member or another array.
            else if (_allowEstablishedReferences
                && info.Facts.GuardedIndexAt(obligation.Span, binder?.VerificationNullGuards) is { } read
                && info.Parameters.Any(p => p.Name == read.Name && p.TypeName is "int[]" or "i32[]")
                && translator.NormalizeBclExpression(read.Condition) is BinaryOperationNode
                    { Left: ArrayLengthNode { Array: ReferenceNode receiver } } bound && receiver.Name == read.Name)
            {
                translator.GuardedParameter = read.Name;
                indexBound = translator.TranslateBoolExpr(bound);
                if (indexBound == null)
                {
                    obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "The guarded array length condition could not be modeled.")));
                    return;
                }
            }
        }

        // A write stores its value converted to the variable's type, and the runtime guard reads
        // the stored value. When the conversion changes the value's type, judge that value. A
        // literal condition means the substitution was refused, and stays as it is.
        var condition = obligation.Condition;
        if (obligation.Write is { } write && condition is not BoolLiteralNode)
        {
            if (!translator.TryBindStoredValue(write.Value, write.Type, out var stored, out var refusal))
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    $"The value written to '{obligation.ParameterName}' {refusal}. Runtime check kept.")));
                obligation.SolverDuration = sw.Elapsed;
                return;
            }
            if (stored != null)
            {
                condition = FactCollector.SubstituteSelfRefStatic(write.Predicate, stored);
                localDefinitions.Add(write.Value);
            }
        }

        // Translate the obligation condition
        var conditionExpr = scalarCondition ?? translator.TranslateBoolExpr(condition);
        if (conditionExpr == null)
        {
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                translator.DiagnoseBoolExprFailure(condition)
                ?? translator.DiagnoseTranslationFailure(condition)
                ?? "Obligation condition could not be translated to Z3")));
            obligation.SolverDuration = sw.Elapsed;

            if (obligation.Kind is ObligationKind.RefinementEntry
                    or ObligationKind.RefinementReturn
                    or ObligationKind.Subtype
                && obligation.ParameterName != null)
                translator.PopSelfVariable();
            return;
        }

        IsolatedSolver? solver = null;
        // #1943: the translator's binding constraints (fresh constants equal their literals, a BCL
        // Length/Count is at most int.MaxValue) are definitions, not assumptions. They hold for every
        // value the query reads and are asserted before each check, including constraints created
        // while translating preconditions, facts and arithmetic safety, and again after a reset.
        var assertedBindings = 0;
        void AssertBindings()
        {
            for (; assertedBindings < translator.BindingConstraints.Count; assertedBindings++)
                solver!.Assert(translator.BindingConstraints[assertedBindings]);
        }
        try
        {
            solver = new IsolatedSolver(_ctx, _timeoutMs);

            // #1413 (S1 OBL-MUTATION-KILL): a satisfying model is a counterexample only
            // when the asserted state is exactly the program's state at the obligation.
            // Every reason it is not is collected here; see the SAT handling below.
            var inexact = new List<string>();
            var usesThrowFallthrough = false;
            if (indexBound != null)
                solver.Assert(indexBound);
            IEnumerable<string> ModelDependencies() => scalarCondition != null
                ? translator.QueryModelDependencies.Concat(bodyModels)
                : usesThrowFallthrough
                ? translator.QueryModelDependencies.Append(ProofModelRegistry.ThrowFallthrough)
                : translator.QueryModelDependencies;
            var isEntry = obligation.Kind == ObligationKind.RefinementEntry;

            // ASSUME: Assert all translatable preconditions. A precondition describes the
            // ENTRY state: it is dropped for any obligation after entry when the body may
            // rebind a name it reads — asserting `§Q (> x -1)` after `§ASSIGN x -5`
            // discharged `§PROOF (> x -1)` and deleted its guard (a false proof).
            var preconditionExprs = new List<BoolExpr>();
            // A condition that held at run time was evaluated without throwing, so its divisions
            // completed. The solver's division never throws: say so, or a state that throws passes
            // for a counterexample. A quantifier may stop early, so its divisions may not have run.
            BoolExpr Completed(ExpressionNode source, BoolExpr held)
            {
                if (!FunctionBodyEncoder.ContainsDivision(source))
                    return held;
                if (!ContainsQuantifier(source) && translator.GetDivisionSafety(source) is { } completed)
                    return _ctx.MkAnd(held, completed);
                inexact.Add("a division in an assumed condition could not be modeled");
                return held;
            }
            foreach (var pre in info.Preconditions)
            {
                if (!isEntry && info.Facts.IsStaleAfterEntry(pre.Condition))
                {
                    inexact.Add("a precondition reads a variable or heap state the body may change");
                    continue;
                }
                var preExpr = translator.TranslateBoolExpr(pre.Condition);
                if (preExpr != null)
                {
                    preExpr = Completed(pre.Condition, preExpr);
                    preconditionExprs.Add(preExpr);
                    solver.Assert(preExpr);
                }
                else
                {
                    inexact.Add("a precondition could not be modeled");
                }
            }

            // ASSUME: Assert collected flow-sensitive facts (loop bounds, parameter
            // refinements, etc.) whose governed source range contains the obligation —
            // a guard fact must not leak into sibling branches or past its body.
            // For RefinementEntry obligations, skip collected facts to avoid circular
            // reasoning (the obligation IS the refinement, not an assumption for it).
            if (obligation.Kind != ObligationKind.RefinementEntry)
            {
                foreach (var fact in info.CollectedFacts)
                {
                    if (!fact.AppliesTo(obligation.Span))
                        continue;

                    var factExpr = translator.TranslateBoolExpr(fact.Fact);
                    if (factExpr != null)
                    {
                        usesThrowFallthrough |= fact.IsThrowFallthrough;
                        solver.Assert(Completed(fact.Fact, factExpr));
                    }
                    else
                    {
                        inexact.Add("a path fact could not be modeled");
                    }
                }
            }

            // #1516: each resolved local equals its definition at the proof.
            foreach (var equation in localEquations)
                solver.Assert(equation);
            AssertBindings();
            if (translator.DeclarationRefusalReason is { } declarationRefusal)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(declarationRefusal)));
                return;
            }

            // CONSISTENCY PRE-CHECK: an UNSAT assumption set would vacuously
            // discharge every obligation ("assume False, prove anything"). If the
            // assumptions are inconsistent, retry with preconditions only; if the
            // preconditions themselves are inconsistent, refuse to discharge.
            var consistency = solver.Check();
            if (obligation.BoundCallSite != null && consistency != Status.SATISFIABLE)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "Call assumptions are not established as satisfiable. Runtime guard kept.")));
                obligation.SolverDuration = sw.Elapsed;
                return;
            }
            if (scalarCondition != null && (consistency != Status.SATISFIABLE || inexact.Count != 0))
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "Scalar proof assumptions are not established as reachable. Runtime check kept.")));
                return;
            }
            if ((usesThrowFallthrough || indexBound != null) && consistency != Status.SATISFIABLE)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "Throwing guard fallthrough is not established as reachable. Runtime check kept.")));
                obligation.SolverDuration = sw.Elapsed;
                return;
            }
            if (consistency == Status.UNSATISFIABLE)
            {
                inexact.Add("the path facts at this obligation are inconsistent (it may be unreachable)");
                solver.Dispose();
                solver = new IsolatedSolver(_ctx, _timeoutMs);
                assertedBindings = 0;
                AssertBindings();
                foreach (var preExpr in preconditionExprs)
                {
                    solver.Assert(preExpr);
                }

                if (solver.Check() == Status.UNSATISFIABLE)
                {
                    obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "Assumption set is inconsistent (unsatisfiable preconditions); " +
                        "vacuous discharge prevented")));
                    obligation.SolverDuration = sw.Elapsed;
                    return;
                }
            }

            // #1516: a local's checked definition joins the condition's arithmetic safety, so a proof
            // that needs it to complete without overflow is Assumed (guard kept), not Discharged.
            var arithmeticSafety = !_checkIntegerOverflow ? _ctx.MkTrue()
                : scalarCondition != null ? scalarSafety
                : localDefinitions.Prepend(condition)
                    .Select(translator.GetCheckedArithmeticSafety)
                    .Aggregate((BoolExpr?)_ctx.MkTrue(), (all, next) => all == null || next == null ? null : _ctx.MkAnd(all, next));
            if (arithmeticSafety == null)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "Obligation checked-arithmetic safety could not be modeled. Runtime check kept.")));
                return;
            }
            // Division and remainder throw on a zero divisor and on MinValue by -1 whatever the
            // overflow mode, so a proof that needs them to complete is Assumed too. An operand that
            // throws before the check runs needs nothing: the check it skips is not missed.
            // A scalar proof never contains a division.
            BoolExpr? divisionSafety = _ctx.MkTrue();
            foreach (var evaluated in scalarCondition != null ? [] : localDefinitions.Prepend(condition).Where(FunctionBodyEncoder.ContainsDivision))
                divisionSafety = divisionSafety != null && translator.GetDivisionSafety(evaluated) is { } divides
                    ? _ctx.MkAnd(divisionSafety, divides) : null;
            if (divisionSafety == null)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "Whether the obligation's division completes could not be modeled. Runtime check kept.")));
                return;
            }
            AssertBindings();
            var divisionAssumed = !Z3Verifier.ArithmeticSafetyEntailed(_ctx, solver, [divisionSafety]);
            solver.Assert(divisionSafety);
            var arithmeticAssumed = !Z3Verifier.ArithmeticSafetyEntailed(_ctx, solver, [arithmeticSafety]);
            solver.Assert(arithmeticSafety);
            var safeState = solver.Check();
            if (safeState == Status.UNSATISFIABLE || scalarCondition != null && safeState != Status.SATISFIABLE)
            {
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    (divisionSafety.IsTrue ? "No overflow-free state" : "No state without overflow or a throwing division")
                    + " satisfies the modeled obligation assumptions. Runtime check kept.")));
                return;
            }

            // NEGATE: Assert NOT(obligation condition)
            // If UNSAT -> obligation always holds under preconditions -> Discharged
            solver.Assert(_ctx.MkNot(conditionExpr));

            // CHECK
            var status = solver.Check();

            obligation.SolverDuration = sw.Elapsed;

            // D3/D12: this is the SECOND channel where a proof deletes a runtime guard —
            // `Discharged` makes CSharpEmitter drop the `if (!(cond)) throw` for a refinement
            // obligation, exactly as `Proven` elides a postcondition. It shares the string theory
            // with the contract path, so it needs the same demotion: a refinement predicate like
            // `(> (len #) INT:0)` is carried by a null-blind model. Assumed maps
            // away from Discharged (ProofOutcome.ToObligationStatus), so the guard survives.
            if (status == Status.UNSATISFIABLE
                && (translator.RequiresStringAssumption || translator.TouchedNullableReferenceSort || arithmeticAssumed || divisionAssumed))
            {
                // Name the divergence that ACTUALLY carried the proof. An earlier revision
                // parameterized the assumption list but left the reason hardcoded to the string
                // wording, so an array- or user-type-carried obligation reported "the string
                // model" — on a condition containing no string at all.
                var assumptions = new List<string>();
                var reasons = new List<string>();
                if (arithmeticAssumed)
                {
                    assumptions.Add(Z3Verifier.CheckedArithmeticAssumption);
                    reasons.Add("checked arithmetic completing without overflow");
                }
                if (divisionAssumed)
                {
                    assumptions.Add(Z3Verifier.ObligationDivisionAssumption);
                    reasons.Add("every division completing (a zero divisor, or MinValue by -1, throws)");
                }
                if (translator.RequiresStringAssumption)
                {
                    assumptions.Add(Z3Verifier.StringModelAssumption);
                    reasons.Add("the solver's string theory, whose strings are non-null while .NET's are " +
                                "nullable (D3/D12; literals are UTF-16-encoded since #1413)");
                }
                if (translator.TouchedNullableReferenceSort)
                {
                    assumptions.Add(Z3Verifier.NullableReferenceModelAssumption);
                    reasons.Add("the solver's array and user-type sorts, which are total and " +
                                "non-null while .NET's are nullable references (D14)");
                }

                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.AssumedProof(
                    $"Proof is conditional on {string.Join("; and on ", reasons)}. Runtime check kept.",
                    assumptions)).WithModelDependencies(ModelDependencies()));
                return;
            }

            if (status == Status.SATISFIABLE && !isEntry)
            {
                if (obligation.Kind == ObligationKind.RefinementReturn)
                    inexact.Add("the returned value is not modeled (the solver's `result` is unconstrained)");
                // IsExact conservatively treats even unchecked addition as a
                // possible exit. Scalar prefixes model every branch and assert
                // safety for every executed checked operation before querying SAT.
                if (scalarCondition == null && !info.Facts.IsExact(obligation.Span))
                    inexact.Add("the path to the obligation is not fully modeled (an enclosing guard, loop, try, or earlier exit is not asserted)");
                if (scalarCondition == null && (obligation.Kind == ObligationKind.ProofObligation
                        ? info.Facts.IsStaleBefore(obligation.Condition, obligation.Span, resolvedLocals)
                        : info.Facts.IsStaleAfterEntry(obligation.Condition)))
                    inexact.Add("the obligation reads a variable or heap state the body may change, whose current value is not modeled");
                if (info.Preconditions.Select(pre => pre.Condition)
                        .Concat(info.CollectedFacts.Where(f => f.AppliesTo(obligation.Span)).Select(f => f.Fact))
                        .Append(obligation.Condition)
                        .Concat(localDefinitions)
                        .Any(e => FactCollector.ReferencedNames(e).Overlaps(info.Facts.DroppedFactNames)))
                    inexact.Add("a dropped entry refinement constrains a variable this query reads");
                if (info.Facts.ThrowsElsewhereInStatement(obligation.Span))
                    inexact.Add("another operand of the obligation's statement may throw");

            }
            // #1413 (D-OBL-PROOF-GETTER, D-OBL-THROWING-PREDECESSOR): entry obligations included.
            if (status == Status.SATISFIABLE && FactCollector.ReadsProperty(obligation.Condition, _propertyNames, _opaqueMembers))
                inexact.Add("the obligation reads a property, whose getter is not modeled");
            if (status == Status.SATISFIABLE
                && (info.Preconditions.Any(pre => info.Facts.MayThrow(pre.Condition)) || info.Facts.EntryMayThrow))
                inexact.Add("a precondition, constructor initializer, or entry guard may throw first");
            if (status == Status.SATISFIABLE && inexact.Count > 0)
            {
                // Not a refutation: the model may describe a state the program never
                // reaches at this obligation (S1 OBL-MUTATION-KILL/-BRANCH-FACTS/
                // -REFINEMENT-RETURN spurious refutations). Report Unsupported — visible,
                // guard kept, no compile error built on a fabricated counterexample.
                obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                    "No counterexample established: " + string.Join("; ", inexact.Distinct())
                    + ". Runtime check kept.")));
                return;
            }

            var witnesses = scalarCondition != null && status == Status.SATISFIABLE
                ? translator.ExitWitnesses(info.Parameters).Where(p => info.Parameters.Any(input => input.Name == p.Key)).ToDictionary()
                : translator.Variables.Where(p => !p.Key.StartsWith(ContractTranslator.StoredValuePrefix, StringComparison.Ordinal))
                    .ToDictionary();
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.SolverVerdict(
                status, solver.CheckedSolver, solver.TranslateVariables(witnesses), SatPolarity.SatIsRefutation))
                .WithModelDependencies(ModelDependencies()));
        }
        catch (Z3Exception ex)
        {
            obligation.ApplyOutcome(ProofOutcome.Assign(ProofEvidence.SolverError(ex)));
            obligation.SolverDuration = sw.Elapsed;
        }
        finally
        {
            solver?.Dispose();
            if (obligation.Kind is ObligationKind.RefinementEntry or ObligationKind.RefinementReturn
                && obligation.ParameterName != null)
                translator.PopSelfVariable();
        }
    }

    private static bool ContainsQuantifier(AstNode node)
        => node is ForallExpressionNode or ExistsExpressionNode
            || Analysis.RecursiveAstWalker.GetAllChildren(node).Any(ContainsQuantifier);

    private static Dictionary<string, FunctionInfo> BuildFunctionInfo(ModuleNode module)
    {
        var overloads = FactCollector.OverloadsOperators(module);
        var result = new Dictionary<string, FunctionInfo>(StringComparer.Ordinal);

        // Build indexed type lookup for size parameter injection
        var indexedTypes = new Dictionary<string, IndexedTypeNode>(StringComparer.Ordinal);
        foreach (var itype in module.IndexedTypes)
        {
            indexedTypes[itype.Name] = itype;
        }
        var refinementTypes = module.RefinementTypes.ToDictionary(
            type => type.Name,
            type => type.BaseTypeName,
            StringComparer.Ordinal);
        var refinementNodes = new Dictionary<string, RefinementTypeNode>(StringComparer.Ordinal);
        foreach (var type in module.RefinementTypes)
            refinementNodes[type.Name] = type;
        var refinementPredicates = refinementNodes.ToDictionary(
            pair => pair.Key,
            pair => ObligationGenerator.EffectiveRefinementPredicate(pair.Value, refinementNodes),
            StringComparer.Ordinal);

        foreach (var func in module.Functions)
        {
            var parameters = func.Parameters
                .Select(p => (p.Name, p.TypeName))
                .ToList();

            // Collect flow-sensitive facts (loop bounds, etc.)
            var factCollector = new FactCollector { OperatorsMayBeOverloaded = overloads };
            factCollector.CollectFromFunction(func, refinementPredicates);

            // Add size parameter variables for indexed-typed parameters
            var extraVars = new List<(string Name, string TypeName)>();
            foreach (var param in func.Parameters)
            {
                var baseTypeName = param.TypeName;
                var genericIdx = baseTypeName.IndexOf('<');
                if (genericIdx > 0)
                    baseTypeName = baseTypeName.Substring(0, genericIdx);

                if (indexedTypes.TryGetValue(baseTypeName, out var itype))
                {
                    // Add the size parameter as an integer variable
                    extraVars.Add((itype.SizeParam, "i32"));

                    // If the indexed type has a constraint, add it as a fact
                    if (factCollector.AssignedNames.Contains(param.Name))
                        factCollector.MarkAssigned(itype.SizeParam);
                    if (itype.Constraint != null)
                    {
                        factCollector.AddFunctionWideFact(
                            FactCollector.SubstituteSelfRefStatic(itype.Constraint, itype.SizeParam));
                    }
                }
            }

            result[func.Id] = new FunctionInfo(
                parameters,
                func.Preconditions,
                func.Output?.TypeName,
                factCollector,
                extraVars,
                refinementTypes);
        }

        foreach (var enumExtension in module.EnumExtensions)
        {
            foreach (var method in enumExtension.Methods)
            {
                var parameters = method.Parameters
                    .Select(p => (p.Name, p.TypeName))
                    .ToList();
                var factCollector = new FactCollector { OperatorsMayBeOverloaded = overloads };
                factCollector.CollectFromFunction(method, refinementPredicates);
                var extraVars = new List<(string Name, string TypeName)>();
                foreach (var param in method.Parameters)
                {
                    var baseTypeName = param.TypeName;
                    var genericIdx = baseTypeName.IndexOf('<');
                    if (genericIdx > 0)
                        baseTypeName = baseTypeName[..genericIdx];

                    if (indexedTypes.TryGetValue(baseTypeName, out var indexedType))
                    {
                        extraVars.Add((indexedType.SizeParam, "i32"));
                        if (factCollector.AssignedNames.Contains(param.Name))
                            factCollector.MarkAssigned(indexedType.SizeParam);
                        if (indexedType.Constraint != null)
                        {
                            factCollector.AddFunctionWideFact(
                                FactCollector.SubstituteSelfRefStatic(
                                    indexedType.Constraint,
                                    indexedType.SizeParam));
                        }
                    }
                }

                result[method.Id] = new FunctionInfo(
                    parameters,
                    method.Preconditions,
                    method.Output?.TypeName,
                    factCollector,
                    extraVars,
                    refinementTypes);
            }
        }

        foreach (var cls in module.Classes)
        {
            foreach (var constructor in cls.Constructors)
            {
                var parameters = constructor.Parameters
                    .Select(p => (p.Name, p.TypeName))
                    .ToList();
                var factCollector = new FactCollector { OperatorsMayBeOverloaded = overloads };
                factCollector.CollectFromCallable(constructor.Parameters, constructor.Body, refinementPredicates);
                // #1413 (review round 3): a base/this initializer runs before the body and may throw.
                if (constructor.Initializer != null)
                    factCollector.EntryMayThrow = true;
                result[constructor.Id] = new FunctionInfo(
                    parameters,
                    constructor.Preconditions,
                    null,
                    factCollector,
                    new List<(string, string)>(),
                    refinementTypes);
            }

            foreach (var method in cls.Methods)
            {
                var parameters = method.Parameters
                    .Select(p => (p.Name, p.TypeName))
                    .ToList();
                var factCollector = new FactCollector { OperatorsMayBeOverloaded = overloads };
                factCollector.CollectFromMethod(method, refinementPredicates);
                var extraVars = new List<(string Name, string TypeName)>();
                foreach (var param in method.Parameters)
                {
                    var baseTypeName = param.TypeName;
                    var genericIdx = baseTypeName.IndexOf('<');
                    if (genericIdx > 0)
                        baseTypeName = baseTypeName[..genericIdx];

                    if (indexedTypes.TryGetValue(baseTypeName, out var indexedType))
                    {
                        extraVars.Add((indexedType.SizeParam, "i32"));
                        if (factCollector.AssignedNames.Contains(param.Name))
                            factCollector.MarkAssigned(indexedType.SizeParam);
                        if (indexedType.Constraint != null)
                        {
                            factCollector.AddFunctionWideFact(
                                FactCollector.SubstituteSelfRefStatic(
                                    indexedType.Constraint,
                                    indexedType.SizeParam));
                        }
                    }
                }

                result[method.Id] = new FunctionInfo(
                    parameters,
                    method.Preconditions,
                    method.Output?.TypeName,
                    factCollector,
                    extraVars,
                    refinementTypes);
            }

            foreach (var operatorOverload in cls.OperatorOverloads)
            {
                var parameters = operatorOverload.Parameters
                    .Select(p => (p.Name, p.TypeName))
                    .ToList();
                var factCollector = new FactCollector { OperatorsMayBeOverloaded = overloads };
                factCollector.CollectFromCallable(operatorOverload.Parameters, operatorOverload.Body, refinementPredicates);
                var extraVars = new List<(string Name, string TypeName)>();
                foreach (var param in operatorOverload.Parameters)
                {
                    var baseTypeName = param.TypeName;
                    var genericIdx = baseTypeName.IndexOf('<');
                    if (genericIdx > 0)
                        baseTypeName = baseTypeName[..genericIdx];

                    if (indexedTypes.TryGetValue(baseTypeName, out var indexedType))
                    {
                        extraVars.Add((indexedType.SizeParam, "i32"));
                        if (factCollector.AssignedNames.Contains(param.Name))
                            factCollector.MarkAssigned(indexedType.SizeParam);
                        if (indexedType.Constraint != null)
                        {
                            factCollector.AddFunctionWideFact(
                                FactCollector.SubstituteSelfRefStatic(
                                    indexedType.Constraint,
                                    indexedType.SizeParam));
                        }
                    }
                }

                result[operatorOverload.Id] = new FunctionInfo(
                    parameters,
                    operatorOverload.Preconditions,
                    operatorOverload.Output?.TypeName,
                    factCollector,
                    extraVars,
                    refinementTypes);
            }
        }

        return result;
    }

    private sealed record FunctionInfo(
        List<(string Name, string TypeName)> Parameters,
        IReadOnlyList<RequiresNode> Preconditions,
        string? OutputType,
        FactCollector Facts,
        List<(string Name, string TypeName)> ExtraVariables,
        IReadOnlyDictionary<string, string> RefinementTypes)
    {
        public List<ScopedFact> CollectedFacts => Facts.ScopedFacts;
    }

    private static string ResolveRefinementBaseType(
        string typeName,
        IReadOnlyDictionary<string, string> refinementTypes)
    {
        var resolvedType = typeName;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(resolvedType)
               && refinementTypes.TryGetValue(
                   resolvedType,
                   out var baseType))
        {
            resolvedType = baseType;
        }
        return resolvedType;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _ctx.Dispose();
        }
    }
}
