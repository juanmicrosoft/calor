using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification.Z3.Cache;
using System.Runtime.CompilerServices;

namespace Calor.Compiler.Verification.Z3;

/// <summary>
/// Compiler pass that performs static contract verification using Z3.
/// </summary>
public sealed class ContractVerificationPass
{
    private readonly DiagnosticBag _diagnostics;
    private readonly VerificationOptions _options;

    public ContractVerificationPass(DiagnosticBag diagnostics)
        : this(diagnostics, VerificationOptions.Default)
    {
    }

    public ContractVerificationPass(DiagnosticBag diagnostics, VerificationOptions options)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Verifies all contracts in the given module.
    /// </summary>
    public ModuleVerificationResult Verify(ModuleNode module)
        => Verify(module, null);

    internal ModuleVerificationResult Verify(ModuleNode module,
        IReadOnlyDictionary<ExpressionNode, BoundCallExpression>? boundCalls)
    {
        // Check if Z3 is available
        if (!Z3ContextFactory.IsAvailable)
        {
            _diagnostics.ReportInfo(
                module.Span,
                DiagnosticCode.Z3Unavailable,
                "Static contract verification skipped: Z3 SMT solver is not available. " +
                "Install the Z3 native library for static verification support.");

            return CreateSkippedResult(module);
        }

        // Call the core verification method which uses Z3 types
        // This is in a separate method to prevent JIT from loading Z3 types when Z3 is unavailable
        if (boundCalls == null)
        {
            var binder = new Binder(new DiagnosticBag());
            binder.Bind(module);
            boundCalls = binder.BoundVerificationCalls;
        }
        return VerifyCore(module, boundCalls);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ModuleVerificationResult VerifyCore(ModuleNode module,
        IReadOnlyDictionary<ExpressionNode, BoundCallExpression> boundCalls)
    {
        var results = new List<FunctionVerificationResult>();
        var userTypeRegistry = ContractTranslator.BuildUserTypeRegistry(module);

        using var ctx = Z3ContextFactory.Create();
        using var verifier = new Z3Verifier(
            ctx, _options.TimeoutMs, userTypeRegistry, module.ShouldCheckIntegerOverflow())
        {
            BoundCalls = boundCalls,
            AllowEstablishedArrayAllocations = !module.HasObliviousNullability()
        };
        // #778: the cache key/validity is solver-config-aware — pass the live timeout
        // so a cached Unproven from a smaller budget is not served to a larger one.
        using var cache = new VerificationCache(
            _options.CacheOptions,
            _options.TimeoutMs,
            $"{ContractTranslator.BuildUserTypeRegistryCacheScope(userTypeRegistry)}|overflow={module.ShouldCheckIntegerOverflow()}|array-establishment={!module.HasObliviousNullability()}");

        foreach (var function in EnumerateContractBearers(module))
        {
            _options.CancellationToken.ThrowIfCancellationRequested();

            var preconditions = ContractVerifier.EffectivePreconditions(function.Parameters, function.Preconditions);
            var loopInvariants = GetLoopInvariants(function.Body);
            if (preconditions.Count == 0 && function.Postconditions.Count == 0 && loopInvariants.Count == 0)
                continue;

            var result = VerifyFunction(verifier, cache, function, preconditions, module);
            if (result.LoopPreservationResults.Count != 0)
            {
                ReportLoopPhase("entry", DiagnosticCode.LoopEntryRefuted, result.LoopInvariantResults[0]);
                ReportLoopPhase("preservation", DiagnosticCode.LoopPreservationRefuted, result.LoopPreservationResults[0]);

                void ReportLoopPhase(string phase, string code, ContractVerificationResult check)
                {
                    var outcome = check.EffectiveOutcome;
                    var refuted = outcome.Status == ProofStatus.Refuted;
                    _diagnostics.ReportVerification(loopInvariants[0].Span,
                        refuted ? code : outcome.Status switch
                        {
                            ProofStatus.Proven => DiagnosticCode.LoopPhaseProven,
                            ProofStatus.Timeout => DiagnosticCode.ContractVerificationTimeout,
                            ProofStatus.Unknown => DiagnosticCode.ContractVerificationInconclusive,
                            _ => DiagnosticCode.ContractVerificationUnsupported
                        },
                        $"Loop {phase} in function '{function.Name}': {outcome.DisplayStatus}. " +
                            (refuted && phase == "preservation" ? "Induction step, not necessarily reachable. " : "") +
                            (check.CounterexampleDescription ?? outcome.Reason),
                        refuted ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info, outcome);
                }
            }
            else if (loopInvariants.Count != 0)
            {
                result = result with
                {
                    LoopInvariantResults = loopInvariants.Select(_ =>
                        ContractVerificationResult.FromOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                            "Unsupported loop shape; runtime checks follow the selected contract mode."))))
                        .ToArray()
                };
                for (var i = 0; i < loopInvariants.Count; i++)
                    _diagnostics.ReportVerification(
                        loopInvariants[i].Span, DiagnosticCode.ContractVerificationUnsupported,
                        $"Loop invariant in function '{function.Name}' is outside the modeled loop fragment.",
                        DiagnosticSeverity.Info, result.LoopInvariantResults[i].EffectiveOutcome);
            }
            results.Add(result);
            ReportDiagnostics(function, result, preconditions);
        }

        // Report summary if any contracts were verified
        if (results.Count > 0)
        {
            var summary = new ModuleVerificationResult(results).GetSummary();
            ReportSummary(module, summary);

            // Report cache statistics in verbose mode
            if (_options.Verbose && cache.IsEnabled)
            {
                var stats = cache.GetStatistics();
                if (stats.TotalLookups > 0)
                {
                    _diagnostics.ReportInfo(
                        module.Span,
                        DiagnosticCode.VerificationCacheStats,
                        $"Verification cache: {stats.Hits} hits, {stats.Misses} misses ({stats.HitRate:F1}% hit rate)");
                }
            }
        }

        return new ModuleVerificationResult(results);
    }

    private FunctionVerificationResult VerifyFunction(
        Z3Verifier verifier,
        VerificationCache cache,
        FunctionNode function,
        IReadOnlyList<RequiresNode> preconditions,
        ModuleNode module)
    {
        // Extract parameter information
        var parameters = function.Parameters
            .Select(p => (p.Name, p.TypeName))
            .ToList();
        var parametersAreByValue = function.Parameters.All(parameter =>
            (parameter.Modifier & (ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In)) == 0);

        var outputType = Analysis.ReturnShape.GetAsyncReturnTypes(
            function.Output?.TypeName ?? "void", function.IsAsync, module,
            function.TypeParameters.Select(parameter => parameter.Name)).BodyType;
        if (Analysis.ReturnShape.IsVoidType(outputType))
            outputType = null;

        // Verify preconditions with cache
        var preconditionResults = new List<ContractVerificationResult>();
        foreach (var pre in preconditions)
        {
            // Try cache first
            if (cache.TryGetPreconditionResult(parameters, pre, out var cached))
            {
                preconditionResults.Add(cached!);
                continue;
            }

            // Cache miss - run Z3 verification
            var result = verifier.VerifyPrecondition(parameters, pre);
            cache.CachePreconditionResult(parameters, pre, result);
            preconditionResults.Add(result);
        }

        // Induction depends on the guard, update and invariant even for a result-free
        // postcondition. Never reuse the ordinary postcondition cache for these checks.
        if (verifier.VerifyWrittenWhile(function, preconditions) is { } loop)
            return new FunctionVerificationResult(function.Id, function.Name, preconditionResults,
                loop.Exit is { } exit ? [exit] : [])
            {
                LoopInvariantResults = [loop.Entry],
                LoopPreservationResults = [loop.Preservation]
            };

        if (GetLoopInvariants(function.Body).Count != 0)
            return new FunctionVerificationResult(function.Id, function.Name, preconditionResults,
                function.Postconditions.Select(_ => ContractVerificationResult.FromOutcome(
                    ProofOutcome.Assign(ProofEvidence.Unsupported("Unsupported written loop shape.")))).ToArray())
            {
                ArrayWriteSet = FunctionBodyEncoder.GetArrayWriteSet(function.Body)
            };

        // Verify postconditions with cache
        var postconditionResults = new List<ContractVerificationResult>();
        foreach (var post in function.Postconditions)
        {
            // Try cache first (the key covers the body when the postcondition references
            // `result` — a body edit must never reuse a stale result-bound proof)
            if (cache.TryGetPostconditionResultForDeclaration(parameters, outputType, preconditions, post, function.Body,
                out var cached, parametersAreByValue))
            {
                postconditionResults.Add(cached!);
                continue;
            }

            // Cache miss - run Z3 verification
            var result = verifier.VerifyPostconditionForDeclaration(
                parameters,
                outputType,
                preconditions,
                post,
                function.Body,
                parametersAreByValue);
            cache.CachePostconditionResultForDeclaration(parameters, outputType, preconditions, post, function.Body,
                result, parametersAreByValue);
            postconditionResults.Add(result);
        }

        return new FunctionVerificationResult(
            function.Id,
            function.Name,
            preconditionResults,
            postconditionResults)
        {
            ArrayWriteSet = FunctionBodyEncoder.GetArrayWriteSet(function.Body)
        };
    }

    private void ReportDiagnostics(FunctionNode function, FunctionVerificationResult result,
        IReadOnlyList<RequiresNode> preconditions)
    {
        for (int i = 0; i < result.PreconditionResults.Count && i < preconditions.Count; i++)
        {
            ReportContractDiagnostic(
                function, result.PreconditionResults[i], preconditions[i].Span, isPrecondition: true);
        }

        for (int i = 0; i < result.PostconditionResults.Count && i < function.Postconditions.Count; i++)
        {
            if (result.LoopPreservationResults.Count != 0 &&
                result.PostconditionResults[i].EffectiveOutcome is { Status: ProofStatus.Refuted } outcome)
            {
                _diagnostics.ReportVerification(function.Postconditions[i].Span, DiagnosticCode.LoopExitRefuted,
                    $"Loop exit violates the postcondition in function '{function.Name}'. {result.PostconditionResults[i].CounterexampleDescription}",
                    DiagnosticSeverity.Warning, outcome);
                continue;
            }
            ReportContractDiagnostic(
                function, result.PostconditionResults[i], function.Postconditions[i].Span, isPrecondition: false);
        }
    }

    /// <summary>
    /// Reports one diagnostic per contract from the choke-point outcome. Every
    /// non-proven status is surfaced — refuted as a warning, timeout / unknown /
    /// unsupported as info — so no verification cliff is silent (loop plan D1.2).
    /// Each diagnostic carries the outcome as its envelope verification payload.
    /// </summary>
    private void ReportContractDiagnostic(
        FunctionNode function,
        ContractVerificationResult contractResult,
        Parsing.TextSpan span,
        bool isPrecondition)
    {
        // Z3-unavailable runs are reported once per module via Calor0710
        if (contractResult.Status == ContractVerificationStatus.Skipped)
            return;

        var outcome = contractResult.EffectiveOutcome;
        var kind = isPrecondition ? "Precondition" : "Postcondition";

        switch (outcome.Status)
        {
            case ProofStatus.Refuted:
                _diagnostics.ReportVerification(
                    span,
                    isPrecondition
                        ? DiagnosticCode.PreconditionMayBeViolated
                        : DiagnosticCode.PostconditionMayBeViolated,
                    $"{kind} may be violated in function '{function.Name}'. {contractResult.CounterexampleDescription}",
                    DiagnosticSeverity.Warning,
                    outcome);
                break;

            case ProofStatus.Proven:
                if (outcome.IsVacuous)
                {
                    // Vacuous proof: the precondition set is unsatisfiable, so the
                    // postcondition holds only because no valid call exists. Loud by
                    // design (guarantees plan D-G1.3) — and never treated as elidable.
                    _diagnostics.ReportVerification(
                        span,
                        DiagnosticCode.VacuousPrecondition,
                        $"{kind} in function '{function.Name}' holds vacuously: the precondition set is unsatisfiable, so no valid call exists. Runtime check kept.",
                        DiagnosticSeverity.Warning,
                        outcome);
                }
                else if (!isPrecondition && (_options.Verbose || outcome.ElisionHeld))
                {
                    // The message must state what actually happens to the check —
                    // claiming "elided" when the guard stays (--keep-proven-guards)
                    // would misreport the emitted code.
                    var checkDisposition = outcome.ElisionHeld
                        ? "Runtime check kept."
                        : _options.ElideProvenGuards
                            ? "Runtime check elided."
                            : "Runtime check kept (--keep-proven-guards).";
                    _diagnostics.ReportVerification(
                        span,
                        DiagnosticCode.PostconditionProven,
                        outcome.ElisionHeld
                            ? $"Postcondition {outcome.DisplayStatus} in function '{function.Name}'. {checkDisposition}"
                            : $"Postcondition statically verified in function '{function.Name}'. {checkDisposition}",
                        DiagnosticSeverity.Info,
                        outcome);
                }
                break;

            case ProofStatus.Assumed:
                _diagnostics.ReportVerification(
                    span,
                    DiagnosticCode.ContractVerificationAssumed,
                    $"{kind} in function '{function.Name}' holds conditionally on assumptions: " +
                        string.Join("; ", outcome.Assumptions) +
                        ". Runtime check kept.",
                    DiagnosticSeverity.Info,
                    outcome);
                break;

            // NOTE (G2 review M1): this arm is currently unreachable on the compile
            // path — the no-solver flow produces legacy Skipped results, and the
            // Skipped early-return above fires first (module-level Calor0710 covers
            // it once per module). The arm is kept for when a per-contract
            // Unavailable producer appears (evidence-level SolverUnavailable).
            case ProofStatus.Unavailable:
                _diagnostics.ReportVerification(
                    span,
                    DiagnosticCode.ContractVerificationUnavailable,
                    $"{kind} verification unavailable in function '{function.Name}'" +
                        (outcome.Reason is { Length: > 0 } unavailWhy ? $" ({unavailWhy})" : "") +
                        ". Runtime check kept.",
                    DiagnosticSeverity.Info,
                    outcome);
                break;

            case ProofStatus.Timeout:
                _diagnostics.ReportVerification(
                    span,
                    DiagnosticCode.ContractVerificationTimeout,
                    $"{kind} verification timed out in function '{function.Name}'. Runtime check kept.",
                    DiagnosticSeverity.Info,
                    outcome);
                break;

            case ProofStatus.Unsupported:
                _diagnostics.ReportVerification(
                    span,
                    DiagnosticCode.ContractVerificationUnsupported,
                    $"{kind} could not be translated for verification in function '{function.Name}'" +
                        (outcome.Reason is { Length: > 0 } reason
                            // Several producers (Z3Verifier's solver-exception, name-collision and
                            // vacuity reasons) already end with this sentence; appending it blindly
                            // printed it twice. And a reason that does not end in punctuation ran
                            // straight into it — "...the program needs Runtime check kept."
                            ? $": {reason}{(reason.EndsWith('.') || reason.EndsWith('!') ? "" : ".")}"
                            : ".") +
                        (outcome.Reason?.EndsWith("Runtime check kept.", StringComparison.Ordinal) == true
                            ? ""
                            : " Runtime check kept."),
                    DiagnosticSeverity.Info,
                    outcome);
                break;

            default:
                _diagnostics.ReportVerification(
                    span,
                    DiagnosticCode.ContractVerificationInconclusive,
                    $"{kind} verification was inconclusive in function '{function.Name}'" +
                        (outcome.Reason is { Length: > 0 } why ? $" ({why})" : "") +
                        ". Runtime check kept.",
                    DiagnosticSeverity.Info,
                    outcome);
                break;
        }
    }

    private void ReportSummary(ModuleNode module, VerificationSummary summary)
    {
        if (summary.Total == 0)
            return;

        var message = $"Contract verification complete: " +
            $"{summary.Proven} proven, " +
            $"{summary.Unproven} unproven, " +
            $"{summary.Disproven} potentially violated, " +
            $"{summary.Unsupported} unsupported";

        if (summary.Disproven > 0)
        {
            _diagnostics.ReportInfo(module.Span, DiagnosticCode.VerificationSummary, message);
        }
        else if (_options.Verbose)
        {
            _diagnostics.ReportInfo(module.Span, DiagnosticCode.VerificationSummary, message);
        }
    }

    /// <summary>
    /// Yields modeled contract bearers and clause-only owners for written loop
    /// invariants. Clause-only adapters do not enable proofs of other contracts.
    /// </summary>
    internal static IEnumerable<FunctionNode> EnumerateContractBearers(ModuleNode module)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in EnumerateDeclaredContractBearers(module))
        {
            known.Add(function.Id);
            yield return function;
        }

        var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<AstNode>();
        pending.Push(module);
        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node))
                continue;
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
                pending.Push(child);
            var owner = GetLoopInvariantOwner(node);
            if (owner is not { } callable || known.Contains(callable.Id)
                || GetLoopInvariants(callable.Body).Count == 0)
                continue;
            known.Add(callable.Id);
            // These owners were not previously modeled. Report only their written
            // loop clauses, without enabling proofs of their other contracts.
            yield return new FunctionNode(node.Span, callable.Id, callable.Name, Visibility.Private,
                [], null, null, callable.Body, new AttributeCollection());
        }
    }

    internal static (string Id, string Name, IReadOnlyList<StatementNode> Body)? GetLoopInvariantOwner(AstNode node)
        => node switch
        {
            FunctionNode function => (function.Id, function.Name, function.Body),
            MethodNode method => (method.Id, method.Name, method.Body),
            ConstructorNode constructor => (constructor.Id, ".ctor", constructor.Body),
            OperatorOverloadNode op => (op.Id, op.OperatorToken, op.Body),
            PropertyAccessorNode accessor =>
                ($"accessor:{accessor.Span.Start}:{accessor.Kind}", accessor.Kind.ToString(), accessor.Body),
            LambdaExpressionNode { StatementBody: { } body } lambda => ($"lambda:{lambda.Span.Start}", "lambda", body),
            EventDefinitionNode { AddBody: not null } ev =>
                (ev.Id, ev.Name, ev.AddBody.Concat(ev.RemoveBody ?? []).ToArray()),
            EventDefinitionNode { RemoveBody: { } body } ev => (ev.Id, ev.Name, body),
            _ => null
        };

    private static IEnumerable<FunctionNode> EnumerateDeclaredContractBearers(ModuleNode module)
    {
        foreach (var f in module.Functions)
            yield return f;
        foreach (var extension in module.EnumExtensions)
            foreach (var function in extension.Methods)
                yield return function;

        foreach (var cls in module.Classes)
        {
            foreach (var fn in EnumerateClassMethodsAsFunctions(cls, module))
                yield return fn;
        }
    }

    internal static IReadOnlyList<InvariantNode> GetLoopInvariants(IReadOnlyList<StatementNode> body)
    {
        var clauses = new List<InvariantNode>();
        var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        void Visit(AstNode node)
        {
            if (!seen.Add(node) || node is LocalFunctionStatementNode or LambdaExpressionNode)
                return;
            if (node is LoopStatementNode loop)
                clauses.AddRange(loop.Invariants);
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
                Visit(child);
        }
        foreach (var statement in body)
            Visit(statement);
        return clauses.OrderBy(clause => clause.Span.Start).ToArray();
    }

    private static IEnumerable<FunctionNode> EnumerateClassMethodsAsFunctions(ClassDefinitionNode cls, ModuleNode module)
    {
        foreach (var m in cls.Methods)
        {
            if (!m.HasContracts && !m.Parameters.Any(parameter => parameter.InlineRefinement != null)
                && GetLoopInvariants(m.Body).Count == 0)
                continue;
            yield return AdaptMethodAsFunction(m, cls, module);
        }

        foreach (var nested in cls.NestedClasses)
        {
            foreach (var fn in EnumerateClassMethodsAsFunctions(nested, module))
                yield return fn;
        }
    }

    /// <summary>
    /// Wraps a MethodNode in a FunctionNode shape for the contract verifier.
    /// Preserves Id, Name, Parameters, Output, Preconditions, Postconditions, Body
    /// — the verifier touches only these. The method's receiver (`this`) is
    /// modelled implicitly: contracts cannot currently reference `self.X` on
    /// receiver state, only parameters and `result`. That matches what the
    /// existing free-function verifier already supports.
    /// </summary>
    private static FunctionNode AdaptMethodAsFunction(MethodNode m, ClassDefinitionNode owner, ModuleNode module)
    {
        // Use a synthetic name so cache keys distinguish methods on different classes.
        var qualifiedName = owner.Name + "." + m.Name;
        return new FunctionNode(
            m.Span,
            m.Id,
            qualifiedName,
            m.Visibility,
            Analysis.ReturnShape.GetCallableTypeParameters(m, module),
            m.Parameters,
            m.Output,
            m.Effects,
            m.Preconditions,
            m.Postconditions,
            m.Body,
            m.Attributes,
            examples: [],
            issues: [],
            uses: null,
            usedBy: null,
            assumptions: [],
            complexity: null,
            since: null,
            deprecated: null,
            breakingChanges: [],
            properties: [],
            lockNode: null,
            author: null,
            taskRef: null,
            isAsync: m.IsAsync,
            identifierSpan: m.IdentifierSpan);
    }

    private static ModuleVerificationResult CreateSkippedResult(ModuleNode module)
    {
        var results = new List<FunctionVerificationResult>();

        foreach (var function in EnumerateContractBearers(module))
        {
            var preconditions = ContractVerifier.EffectivePreconditions(function.Parameters, function.Preconditions);
            var loopInvariants = GetLoopInvariants(function.Body);
            if (preconditions.Count == 0 && function.Postconditions.Count == 0 && loopInvariants.Count == 0)
                continue;

            var skippedResult = new ContractVerificationResult(ContractVerificationStatus.Skipped);

            var preResults = preconditions
                .Select(_ => skippedResult)
                .ToList();

            var postResults = function.Postconditions
                .Select(_ => skippedResult)
                .ToList();

            results.Add(new FunctionVerificationResult(
                function.Id,
                function.Name,
                preResults,
                postResults)
            {
                LoopInvariantResults = loopInvariants.Select(_ => skippedResult).ToArray(),
                ArrayWriteSet = FunctionBodyEncoder.GetArrayWriteSet(function.Body)
            });
        }

        return new ModuleVerificationResult(results);
    }
}
