using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Binding.BoundTypes;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.TypeChecking;
using Calor.Compiler.Verification.Z3;

namespace Calor.Compiler.Verification.Obligations;

/// <summary>
/// Walks the AST and generates obligations for refinement types, proof obligations,
/// and index bounds checks on indexed types.
/// </summary>
public sealed class ObligationGenerator
{
    private readonly ObligationTracker _tracker;

    /// <summary>
    /// Refinement type definitions indexed by name, for looking up predicates.
    /// </summary>
    private readonly Dictionary<string, RefinementTypeNode> _refinementTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// Indexed type definitions indexed by name, for looking up size parameters.
    /// </summary>
    private readonly Dictionary<string, IndexedTypeNode> _indexedTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// Unannotated binds the type checker inferred as a named refinement (#1529).
    /// </summary>
    private IReadOnlyDictionary<AstNode, string> _inferredRefinements =
        new Dictionary<AstNode, string>(ReferenceEqualityComparer.Instance);

    public ObligationGenerator(ObligationTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    /// <summary>
    /// Generates obligations for an entire module.
    /// </summary>
    public void Generate(ModuleNode module)
    {
        var diagnostics = new DiagnosticBag();
        using var checker = new ContractInheritanceChecker(diagnostics, useZ3: false);
        var inheritance = checker.Check(module);
        var binder = new Binder(diagnostics) { ObligationCalls = new(ReferenceEqualityComparer.Instance) };
        binder.Bind(module, inheritance);
        Generate(module, binder, inheritance);
    }

    internal void Generate(ModuleNode module, Binder binder, ModuleInheritanceResult inheritance)
    {
        var calls = new CallObligations(module, binder, inheritance, _tracker);
        // Register refinement type definitions
        foreach (var rtype in module.RefinementTypes)
        {
            _refinementTypes[rtype.Name] = rtype;
        }
        _inferredRefinements = TypeChecker.InferUnannotatedRefinements(module);

        // Register indexed type definitions
        foreach (var itype in module.IndexedTypes)
        {
            _indexedTypes[itype.Name] = itype;
        }

        // Generate obligations for each function
        foreach (var func in module.Functions)
        {
            GenerateForFunction(func);
            calls.Generate(func.Id, func.Parameters, func.Body);
        }
        foreach (var enumExtension in module.EnumExtensions)
        {
            foreach (var method in enumExtension.Methods)
            {
                GenerateForFunction(method);
            }
        }

        // Generate for methods inside classes
        foreach (var cls in module.Classes)
        {
            foreach (var constructor in cls.Constructors)
            {
                GenerateForConstructor(constructor);
                calls.Generate(constructor.Id, constructor.Parameters, constructor.Body);
            }
            foreach (var method in cls.Methods)
            {
                GenerateForMethod(method, cls);
                calls.Generate(method.Id, method.Parameters, method.Body);
            }
            foreach (var operatorOverload in cls.OperatorOverloads)
            {
                GenerateForOperator(operatorOverload);
                calls.Generate(operatorOverload.Id, operatorOverload.Parameters, operatorOverload.Body);
            }
        }
    }

    private void GenerateForFunction(FunctionNode func)
    {
        // 1. Refined parameter entry obligations
        foreach (var param in func.Parameters)
        {
            GenerateParameterObligation(param, func.Id, func.Visibility);
        }
        GenerateReturnObligation(func.Output, func.Id);

        // 2. Proof obligations from the complete nested body
        GenerateProofObligations(func.Body, func.Id);
        GenerateSubtypeObligations(func.Body, func.Parameters, func.Id);

        // 3. Index bounds obligations from body
        GenerateIndexBoundsForBody(func.Body, func.Parameters, func.Id, func.Visibility);
    }

    private sealed class CallObligations
    {
        private sealed record Target(IReadOnlyList<ParameterNode> Parameters,
            IReadOnlyList<RequiresNode> Requires, bool Refined, bool Exact);

        private readonly Binder _binder;
        private readonly ObligationTracker _tracker;
        private readonly Dictionary<SymbolId, Target> _targets = [];
        private readonly HashSet<string> _refinedNames = new(StringComparer.Ordinal);

        public CallObligations(ModuleNode module, Binder binder, ModuleInheritanceResult inheritance,
            ObligationTracker tracker)
        {
            _binder = binder;
            _tracker = tracker;
            var inherited = inheritance.Classes.SelectMany(c => c.Methods).Select(m => m.MethodId).ToHashSet();
            foreach (var group in module.Functions.GroupBy(f => f.Name))
                foreach (var f in group)
                    Register(f, f.Name, f.Parameters, f.Preconditions, group.Count() == 1 && f.TypeParameters.Count == 0);
            foreach (var cls in module.Classes)
            {
                var closed = !cls.IsPartial && cls.TypeParameters.Count == 0;
                foreach (var group in cls.Methods.GroupBy(m => m.Name))
                    foreach (var m in group)
                        Register(m, m.Name, m.Parameters, m.Preconditions,
                            closed && group.Count() == 1 && m.TypeParameters.Count == 0
                            && !m.IsVirtual && !m.IsAbstract && !m.IsOverride && !m.IsExtern && !m.IsPartial
                            && !inherited.Contains(m.Id) && (m.IsStatic || cls.ImplementedInterfaces.Count == 0));
                var constructors = cls.Constructors.Where(c => !c.IsStatic).ToArray();
                foreach (var c in constructors)
                    Register(c, "new " + cls.Name, c.Parameters, c.Preconditions, closed && constructors.Length == 1);
            }
            foreach (var signature in module.Interfaces.SelectMany(i => i.Methods))
                if (signature.Parameters.Any(p => p.InlineRefinement != null))
                    _refinedNames.Add(signature.Name);

            void Register(AstNode declaration, string name, IReadOnlyList<ParameterNode> parameters,
                IReadOnlyList<RequiresNode> requires, bool exact)
            {
                var refined = parameters.Any(p => p.InlineRefinement != null)
                    || declaration is MethodNode method
                    && inheritance.RuntimeContracts.GetValueOrDefault(method)?.RefinementGuards.Count > 0;
                if (refined)
                    _refinedNames.Add(name);
                if (binder.FunctionSymbols.TryGetValue(declaration, out var symbol))
                    _targets.Add(symbol.Id, new(parameters, requires, refined, exact));
            }
        }

        private static bool ExactArgumentType(BoundType actual, string type)
        {
            // Translator aliases such as Int64 can also name source declarations.
            // Only accept the scalar itself or its exact emitted keyword.
            if (ContractTranslator.CanonicalScalarType(type) is not { } scalar)
                return false;
            var keyword = Migration.TypeMapper.CalorToCSharp(scalar);
            if (type != scalar && type != keyword)
                return false;
            return actual switch
            {
                PrimitiveBoundType { Name: "BOOL" } => scalar == "bool",
                PrimitiveBoundType { Name: "INT" } p =>
                    ContractTranslator.TryGetIntegerType(scalar, out var width, out var signed)
                    && (p.Bits ?? 32) == width && (p.Signed ?? true) == signed,
                NominalBoundType { Declaration: null, RoslynSymbol: { } symbol } =>
                    symbol.SpecialType != Microsoft.CodeAnalysis.SpecialType.None && symbol.ToDisplayString() == keyword,
                NominalBoundType { Declaration: null, RoslynSymbol: null } n =>
                    n.QualifiedName == scalar || n.QualifiedName == keyword
                    || n.QualifiedName == TypeIdentity.Canonicalize(scalar),
                _ => false
            };
        }

        private static IEnumerable<(AstNode Node, bool Conditional)> Calls(AstNode node, bool conditional = false)
        {
            if (node is LambdaExpressionNode or LocalFunctionStatementNode)
                yield break;
            if (node is CallExpressionNode or CallStatementNode or ExpressionCallNode or NewExpressionNode)
                yield return (node, conditional);
            foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node))
            {
                // A statement-level path does not establish execution of a short-circuit operand.
                var skipped = node is ConditionalExpressionNode choice && child != choice.Condition
                    || node is BinaryOperationNode { Operator: BinaryOperator.And or BinaryOperator.Or } binary
                        && child == binary.Right
                    || node is NullConditionalNode or ExpressionCallNode { TargetExpression: NullConditionalNode };
                foreach (var call in Calls(child, conditional || skipped))
                    yield return call;
            }
        }

        public void Generate(string owner, IReadOnlyList<ParameterNode> parameters, IReadOnlyList<StatementNode> body)
        {
            if (_refinedNames.Count == 0) return;
            var shadowed = parameters.Select(p => p.Name)
                .Concat(body.SelectMany(DescendantsAndSelf).OfType<BindStatementNode>().Select(b => b.Name))
                .Concat(body.SelectMany(DescendantsAndSelf).OfType<LocalFunctionStatementNode>().Select(l => l.Function.Name))
                .ToHashSet(StringComparer.Ordinal);
            var opaque = body.Any(FactCollector.IsOpaque);
            foreach (var (node, conditional) in body.SelectMany(statement => Calls(statement)))
            {
                var (name, args, labels) = node switch
                {
                    CallExpressionNode c => (c.Target, c.Arguments, c.ArgumentNames),
                    CallStatementNode c => (c.Target, c.Arguments, c.ArgumentNames),
                    ExpressionCallNode { TargetExpression: FieldAccessNode member } c =>
                        (member.FieldName, c.Arguments, c.ArgumentNames),
                    ExpressionCallNode { TargetExpression: NullConditionalNode member } c =>
                        (member.MemberName, c.Arguments, c.ArgumentNames),
                    ExpressionCallNode { TargetExpression: ReferenceNode r } c => (r.Name, c.Arguments, c.ArgumentNames),
                    NewExpressionNode n => ("new " + n.TypeName, n.Arguments, n.ArgumentNames),
                    _ => (null, null, null)
                };
                if (name == null || args == null) continue;
                BoundNode? bound = node is ExpressionNode expr && _binder.BoundVerificationCalls.TryGetValue(expr, out var call)
                    ? call : _binder.ObligationCalls?.GetValueOrDefault(node);
                var (symbol, actuals, matches) = bound switch
                {
                    BoundCallExpression { ResolvedSymbols: [var s], IsInaccessibleCall: false,
                        HasOpaqueOverloads: false, HasUnresolvedArguments: false, IsSourceExtensionCall: false,
                        CallableStorageIdentity: null } b
                        when b.TypeArguments?.Count is not > 0 && b.ArgumentModifiers?.Any(m => m != null) != true
                        => (s, b.Arguments, b.SelectedOverloadMatches),
                    BoundCallStatement { ResolvedSymbols: [var s], IsInaccessibleCall: false,
                        HasOpaqueOverloads: false, HasUnresolvedArguments: false, CallableStorageIdentity: null } b
                        when b.TypeArguments?.Count is not > 0 && b.ArgumentModifiers?.Any(m => m != null) != true
                        => (s, b.Arguments, b.SelectedOverloadMatches),
                    BoundNewExpression { ResolvedConstructor: { } s, ResolvedConstructors.Count: 1, TypeArguments.Count: 0 } b
                        => (s, b.Arguments, Array.Empty<ResolvedOverloadMatch>()),
                    _ => (null, null, null)
                };
                var target = symbol == null ? null : _targets.GetValueOrDefault(symbol.Id);
                // A name can trigger a refusal, never a proof.
                var simple = name[(name.LastIndexOf('.') + 1)..];
                if (node is NewExpressionNode && simple != name) simple = "new " + simple;
                if (!(target?.Refined ?? _refinedNames.Contains(simple))) continue;

                Obligation Add(string description, ExpressionNode condition)
                {
                    var obligation = _tracker.Add(ObligationKind.Subtype, owner, $"Call to '{name}' must satisfy {description}",
                        condition, node.Span);
                    obligation.CalleeName = name;
                    if (target != null) obligation.BoundCallSite = node;
                    return obligation;
                }

                if (target is { Exact: true } && !opaque && !conditional
                    && bound is not BoundCallExpression { EvaluatedReceiver: not (null or BoundThisExpression
                        or BoundTypeReferenceExpression or BoundVariableExpression) }
                    && (node is ExpressionCallNode { TargetExpression: FieldAccessNode } || !shadowed.Contains(name))
                    && actuals != null && matches is { Count: <= 1 }
                    && (matches.Count == 0 || matches[0].Function.Id == symbol!.Id)
                    && BindArguments(target, parameters, args, labels, actuals, matches.FirstOrDefault()) is { } arguments)
                {
                    var pre = ContractVerifier.EffectivePreconditions(target.Parameters, target.Requires);
                    var conditions = pre.Select(p => FactCollector.SubstituteCallParameters(p.Condition, arguments)).ToArray();
                    if (pre.Count > 0 && conditions.All(c => c != null))
                    {
                        for (var i = 0; i < pre.Count; i++)
                            Add($"its precondition at line {pre[i].Span.Line}", conditions[i]!);
                        continue;
                    }
                }
                Add("its parameter refinements", new BoolLiteralNode(node.Span, false))
                    .ApplyOutcome(ProofOutcome.Assign(ProofEvidence.Unsupported(
                        "Call binding or argument evaluation is not modeled exactly. Callee runtime guards kept.")));
            }
        }

        private static Dictionary<string, ExpressionNode>? BindArguments(Target target,
            IReadOnlyList<ParameterNode> caller, IReadOnlyList<ExpressionNode> args, IReadOnlyList<string?>? labels,
            IReadOnlyList<BoundExpression> actuals, ResolvedOverloadMatch? match)
        {
            if (actuals.Count != args.Count || args.Count != target.Parameters.Count
                || target.Parameters.Any(p => p.Modifier != ParameterModifier.None)
                || match != null && match.Arguments.Count != args.Count)
                return null;
            var arguments = new Dictionary<string, ExpressionNode>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var label = labels?.ElementAtOrDefault(i) ?? target.Parameters[i].Name;
                var parameter = target.Parameters.FirstOrDefault(p => p.Name == label);
                if (parameter == null || !FactCollector.IsPlainCallArgument(args[i])
                    || ContractTranslator.ContainsRefusedLiteral(args[i])
                    || !ExactArgumentType(actuals[i].Type, parameter.TypeName) || !ParameterReads(actuals[i], caller)
                    || !arguments.TryAdd(label, args[i]))
                    return null;
                if (match?.Arguments[i] is { } mapping && (mapping.IsExpandedParams || mapping.ArgumentIndex != i
                    || target.Parameters.ElementAtOrDefault(mapping.ParameterIndex) != parameter))
                    return null;
            }
            return arguments;
        }

        private static bool ParameterReads(BoundExpression argument, IReadOnlyList<ParameterNode> parameters)
            => argument switch
            {
                BoundVariableExpression { ResolvedSymbols: [ { IsParameter: true } variable ] } =>
                    parameters.Any(p => p.Name == variable.Name && p.IdentifierSpan == variable.DeclarationSpan
                        && p.Modifier == ParameterModifier.None && ExactArgumentType(argument.Type, p.TypeName)),
                BoundIntLiteral or BoundBoolLiteral => true,
                BoundConditionalExpression c =>
                    c.WhenTrue.Type.Equals(c.WhenFalse.Type)
                    && argument.Children.All(child => ParameterReads(child, parameters)),
                BoundBinaryExpression b => ExactPromotion(b)
                    && argument.Children.All(child => ParameterReads(child, parameters)),
                BoundUnaryExpression u => (u.Operator == UnaryOperator.Not
                        || ExactArgumentType(u.Type, "int") || ExactArgumentType(u.Type, "long"))
                    && ParameterReads(u.Operand, parameters),
                _ => false
            };

        // The binder uses numeric rank, which can keep a narrow operand's type
        // or pick the first of int and uint. Neither is a C# promotion rule.
        private static bool ExactPromotion(BoundBinaryExpression binary)
        {
            if (ExactArgumentType(binary.Type, "bool") || ExactArgumentType(binary.Type, "long")
                || ExactArgumentType(binary.Type, "ulong"))
                return true;
            var unsigned = ExactArgumentType(binary.Type, "uint");
            if (!unsigned && !ExactArgumentType(binary.Type, "int"))
                return false;
            if (binary.Operator is BinaryOperator.LeftShift or BinaryOperator.RightShift)
                return true;
            if (!unsigned)
                return !binary.Children.Any(child => ExactArgumentType(child.Type, "uint"));
            return binary.Children.All(child => ExactArgumentType(child.Type, "uint")
                || ExactArgumentType(child.Type, "byte") || ExactArgumentType(child.Type, "ushort")
                || child is BoundIntLiteral { Value: >= 0 } && ExactArgumentType(child.Type, "int"));
        }
    }

    private void GenerateForMethod(MethodNode method, ClassDefinitionNode cls)
    {
        foreach (var param in method.Parameters)
        {
            GenerateParameterObligation(param, method.Id, method.Visibility);
        }
        GenerateReturnObligation(method.Output, method.Id);

        GenerateProofObligations(method.Body, method.Id);
        GenerateSubtypeObligations(method.Body, method.Parameters, method.Id);

        GenerateIndexBoundsForBody(method.Body, method.Parameters, method.Id, method.Visibility);
    }

    private void GenerateForOperator(OperatorOverloadNode operatorOverload)
    {
        foreach (var param in operatorOverload.Parameters)
        {
            GenerateParameterObligation(
                param,
                operatorOverload.Id,
                operatorOverload.Visibility);
        }
        GenerateReturnObligation(
            operatorOverload.Output,
            operatorOverload.Id);
        GenerateProofObligations(
            operatorOverload.Body,
            operatorOverload.Id);
        GenerateSubtypeObligations(
            operatorOverload.Body,
            operatorOverload.Parameters,
            operatorOverload.Id);
        GenerateIndexBoundsForBody(
            operatorOverload.Body,
            operatorOverload.Parameters,
            operatorOverload.Id,
            operatorOverload.Visibility);
    }

    private void GenerateForConstructor(ConstructorNode constructor)
    {
        foreach (var parameter in constructor.Parameters)
        {
            GenerateParameterObligation(
                parameter,
                constructor.Id,
                constructor.Visibility);
        }

        GenerateProofObligations(constructor.Body, constructor.Id);
        GenerateSubtypeObligations(
            constructor.Body,
            constructor.Parameters,
            constructor.Id);
        GenerateIndexBoundsForBody(
            constructor.Body,
            constructor.Parameters,
            constructor.Id,
            constructor.Visibility);
    }

    private void GenerateReturnObligation(OutputNode? output, string functionId)
    {
        if (output is null
            || !_refinementTypes.TryGetValue(output.TypeName, out var refinementType))
        {
            return;
        }

        var obligation = _tracker.Add(
            ObligationKind.RefinementReturn,
            functionId,
            $"Return value must satisfy refinement type '{refinementType.Name}'",
            GetEffectiveRefinementPredicate(refinementType),
            output.Span);
        obligation.ParameterName = "result";
    }

    private void GenerateProofObligations(
        IReadOnlyList<StatementNode> body,
        string functionId)
    {
        foreach (var proof in body
                     .SelectMany(DescendantsAndSelf)
                     .OfType<ProofObligationNode>())
        {
            var obligation = _tracker.Add(
                ObligationKind.ProofObligation,
                functionId,
                proof.Description ?? $"Proof obligation {proof.Id}",
                proof.Condition,
                proof.Span);
            obligation.SourceProofId = proof.Id;
        }
    }

    private static IEnumerable<AstNode> DescendantsAndSelf(AstNode node)
    {
        yield return node;
        foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(node))
        {
            foreach (var descendant in DescendantsAndSelf(child))
                yield return descendant;
        }

    }

    private void GenerateSubtypeObligations(
        IReadOnlyList<StatementNode> body,
        IReadOnlyList<ParameterNode> parameters,
        string functionId)
    {
        var nodes = body.SelectMany(DescendantsAndSelf).ToArray();
        var refinementByVariable = new Dictionary<string, RefinementTypeNode>(
            StringComparer.Ordinal);
        var inlineRefinementByVariable = new Dictionary<string, ExpressionNode>(
            StringComparer.Ordinal);
        var ambiguousVariables = new HashSet<string>(StringComparer.Ordinal);
        var bindRefinements = ResolveBindRefinements(nodes, parameters);
        var declaredTypes = DeclaredTypes(nodes, parameters, bindRefinements);
        foreach (var group in nodes
                     .OfType<BindStatementNode>()
                     .Where(bindRefinements.ContainsKey)
                     .GroupBy(bind => bind.Name, StringComparer.Ordinal))
        {
            if (group.Select(bind => bindRefinements[bind].Name)
                .Distinct(StringComparer.Ordinal)
                .Skip(1)
                .Any())
            {
                ambiguousVariables.Add(group.Key);
            }
        }

        foreach (var parameter in parameters)
        {
            if (_refinementTypes.TryGetValue(parameter.TypeName, out var refinementType))
                refinementByVariable[parameter.Name] = refinementType;
            if (parameter.InlineRefinement?.Predicate is { } inlinePredicate)
                inlineRefinementByVariable[parameter.Name] = inlinePredicate;
        }

        // A lambda parameter shadows any outer variable of the same name, and this walk is flat
        // (by name, not scope). Writes to such a name get no obligation, so the emitter keeps
        // every runtime guard for them (#1529 review round 2).
        foreach (var lambdaParameterName in nodes
                     .OfType<LambdaExpressionNode>()
                     .SelectMany(lambda => lambda.Parameters)
                     .Select(parameter => parameter.Name))
        {
            ambiguousVariables.Add(lambdaParameterName);
        }

        foreach (var bind in nodes.OfType<BindStatementNode>())
        {
            if (!bindRefinements.TryGetValue(bind, out var refinementType))
            {
                if (!bind.IsMutable && refinementByVariable.ContainsKey(bind.Name))
                    ambiguousVariables.Add(bind.Name);
                continue;
            }

            var hasEstablishedRefinement =
                refinementByVariable.ContainsKey(bind.Name)
                || inlineRefinementByVariable.ContainsKey(bind.Name);
            if (hasEstablishedRefinement && !bind.IsMutable)
                ambiguousVariables.Add(bind.Name);
            if (!bind.IsMutable || !hasEstablishedRefinement)
                refinementByVariable[bind.Name] = refinementType;

            var predicate = GetEffectiveRefinementPredicate(refinementType);
            var condition = FactCollector.SubstituteSelfRefStatic(
                predicate,
                bind.Initializer
                    ?? new ReferenceNode(bind.Span, bind.Name, isVerbatim: true));
            var obligation = _tracker.Add(
                ObligationKind.Subtype,
                functionId,
                $"Value assigned to '{bind.Name}' must satisfy refinement type '{refinementType.Name}'",
                condition,
                bind.Span);
            obligation.ParameterName = bind.Name;
            obligation.CheckedRefinement = $"refinement type '{refinementType.Name}'";
            if (bind.Initializer != null)
                obligation.Write = (predicate, bind.Initializer, declaredTypes.GetValueOrDefault(bind.Name));
        }

        var byReferenceNames = parameters
            .Where(parameter => (parameter.Modifier
                & (ParameterModifier.Ref | ParameterModifier.Out | ParameterModifier.In)) != 0)
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (assignment, location, value) in nodes
                     .OfType<AssignmentStatementNode>()
                     .SelectMany(assignment => PairAssignedValues(assignment.Target, assignment.Value)
                         .Select(pair => (assignment, pair.Location, pair.Value))))
        {
            if (location is not ReferenceNode target
                || ambiguousVariables.Contains(target.Name))
            {
                continue;
            }

            // The runtime check reads the state after every store of the tuple, while a condition
            // here is judged in the state before it. The two can differ when the predicate names a
            // variable the same tuple writes, or when the target or a name in the predicate is a
            // by-reference parameter, whose storage another store may share. A target written twice
            // is checked once, on its last value. Such a check is left unmodeled, so its guard is
            // always kept (#2262).
            ExpressionNode ModeledPredicate(ExpressionNode predicate)
            {
                if (assignment.Target is not TupleLiteralNode)
                    return predicate;
                var read = FactCollector.ReferencedNames(predicate);
                var written = TupleLiteralNode.AssignedLocations(assignment.Target)
                    .OfType<ReferenceNode>()
                    .Select(reference => reference.Name)
                    .ToArray();
                return read.Overlaps(written)
                    || written.Count(name => name == target.Name) > 1
                    || byReferenceNames.Contains(target.Name)
                    || read.Overlaps(byReferenceNames)
                        ? new FieldAccessNode(assignment.Span, assignment.Value, "Item1")
                        : predicate;
            }

            if (refinementByVariable.TryGetValue(target.Name, out var refinementType))
            {
                AddAssignmentSubtypeObligation(
                    functionId,
                    target.Name,
                    declaredTypes.GetValueOrDefault(target.Name),
                    ModeledPredicate(GetEffectiveRefinementPredicate(refinementType)),
                    $"refinement type '{refinementType.Name}'",
                    value,
                    assignment.Span);
            }
            if (inlineRefinementByVariable.TryGetValue(
                    target.Name,
                    out var inlinePredicate))
            {
                AddAssignmentSubtypeObligation(
                    functionId,
                    target.Name,
                    declaredTypes.GetValueOrDefault(target.Name),
                    ModeledPredicate(inlinePredicate),
                    "inline refinement",
                    value,
                    assignment.Span);
            }
        }

        foreach (var assignment in nodes.OfType<CompoundAssignmentStatementNode>())
        {
            var assignedValue = BuildCompoundAssignmentValue(assignment);
            if (assignment.Target is not ReferenceNode target
                || ambiguousVariables.Contains(target.Name))
            {
                continue;
            }

            if (refinementByVariable.TryGetValue(target.Name, out var refinementType))
            {
                AddAssignmentSubtypeObligation(
                    functionId,
                    target.Name,
                    declaredTypes.GetValueOrDefault(target.Name),
                    refinementType,
                    assignedValue,
                    assignment.Span);
            }
            if (inlineRefinementByVariable.TryGetValue(
                    target.Name,
                    out var inlinePredicate))
            {
                AddAssignmentSubtypeObligation(
                    functionId,
                    target.Name,
                    declaredTypes.GetValueOrDefault(target.Name),
                    inlinePredicate,
                    "inline refinement",
                    assignedValue,
                    assignment.Span);
            }
        }

        foreach (var unary in nodes.OfType<UnaryOperationNode>())
        {
            if (unary.Operator is not (UnaryOperator.PreIncrement
                    or UnaryOperator.PreDecrement
                    or UnaryOperator.PostIncrement
                    or UnaryOperator.PostDecrement)
                || unary.Operand is not ReferenceNode target
                || ambiguousVariables.Contains(target.Name))
            {
                continue;
            }

            var assignedValue = new BinaryOperationNode(
                unary.Span,
                unary.Operator is UnaryOperator.PreIncrement or UnaryOperator.PostIncrement
                    ? BinaryOperator.Add
                    : BinaryOperator.Subtract,
                target,
                new IntLiteralNode(unary.Span, 1));
            if (refinementByVariable.TryGetValue(target.Name, out var refinementType))
            {
                AddAssignmentSubtypeObligation(
                    functionId,
                    target.Name,
                    declaredTypes.GetValueOrDefault(target.Name),
                    refinementType,
                    assignedValue,
                    unary.Span);
            }
            if (inlineRefinementByVariable.TryGetValue(
                target.Name,
                out var inlinePredicate))
            {
                AddAssignmentSubtypeObligation(
                    functionId,
                    target.Name,
                    declaredTypes.GetValueOrDefault(target.Name),
                    inlinePredicate,
                    "inline refinement",
                    assignedValue,
                    unary.Span);
            }
        }
    }

    /// <summary>
    /// Pairs each location an assignment writes with the value it receives (#2262). A tuple
    /// target takes its values from a tuple literal element by element. All values are read
    /// before any store, so each keeps its meaning in the state before the assignment, unless
    /// one of them changes state; then, and for any other right-hand side, the value is an
    /// unmodeled <c>ItemN</c> read, which leaves the obligation unproved and the guard in place.
    /// </summary>
    private static IEnumerable<(ExpressionNode Location, ExpressionNode Value)> PairAssignedValues(
        ExpressionNode target,
        ExpressionNode value)
    {
        if (target is not TupleLiteralNode targets)
            return [(target, value)];

        var values = value is TupleLiteralNode literal
            && literal.Elements.Count == targets.Elements.Count
            && FactCollector.IsPlainTupleValue(literal)
                ? literal.Elements
                : null;
        return targets.Elements.SelectMany((element, index) => PairAssignedValues(
            element,
            values?[index] ?? new FieldAccessNode(value.Span, value, $"Item{index + 1}")));
    }

    /// <summary>
    /// The named refinement each bind's variable has: its annotation, or, for an unannotated bind
    /// (#1529), its initializer's refinement. This mirrors the emitter: the type checker's
    /// inference first, then a direct read or inc/dec of a variable with a named refinement
    /// (for class members, which the checker does not visit). Inline-only refinements are not
    /// inherited, since the checker types such a parameter as its base type.
    /// </summary>
    private Dictionary<BindStatementNode, RefinementTypeNode> ResolveBindRefinements(
        IEnumerable<AstNode> nodes,
        IReadOnlyList<ParameterNode> parameters)
    {
        var result = new Dictionary<BindStatementNode, RefinementTypeNode>(
            ReferenceEqualityComparer.Instance);
        var namedByVariable = new Dictionary<string, RefinementTypeNode>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            if (_refinementTypes.TryGetValue(parameter.TypeName, out var parameterRefinement))
                namedByVariable[parameter.Name] = parameterRefinement;
        }

        foreach (var bind in nodes.OfType<BindStatementNode>())
        {
            RefinementTypeNode? refinement = null;
            if (bind.TypeName != null)
            {
                _refinementTypes.TryGetValue(bind.TypeName, out refinement);
            }
            else if (bind.Initializer != null)
            {
                if (_inferredRefinements.TryGetValue(bind, out var inferredName))
                {
                    _refinementTypes.TryGetValue(inferredName, out refinement);
                }
                else
                {
                    var source = bind.Initializer switch
                    {
                        ReferenceNode reference => reference,
                        UnaryOperationNode
                        {
                            Operator: UnaryOperator.PreIncrement or UnaryOperator.PreDecrement
                                or UnaryOperator.PostIncrement or UnaryOperator.PostDecrement,
                            Operand: ReferenceNode operand
                        } => operand,
                        _ => null
                    };
                    if (source != null)
                        namedByVariable.TryGetValue(source.Name, out refinement);
                }
            }

            if (bind.IsMutable && namedByVariable.TryGetValue(bind.Name, out var established))
            {
                // A mutable rebind reassigns the variable; like the emitter, keep the
                // established refinement for every later read and write.
                if (refinement != null)
                    result[bind] = refinement;
                namedByVariable[bind.Name] = established;
            }
            else if (refinement != null)
            {
                result[bind] = refinement;
                namedByVariable[bind.Name] = refinement;
            }
            else if (bind.TypeName != null || !bind.IsMutable)
            {
                namedByVariable.Remove(bind.Name);
            }
        }

        return result;
    }

    /// <summary>
    /// The declared type of each variable, with refinement types resolved to their base. A name
    /// declared with two types, or first bound without one, maps to null: this walk is by name,
    /// so it cannot tell which declaration a write reaches.
    /// </summary>
    private Dictionary<string, string?> DeclaredTypes(
        IEnumerable<AstNode> nodes,
        IReadOnlyList<ParameterNode> parameters,
        IReadOnlyDictionary<BindStatementNode, RefinementTypeNode> bindRefinements)
    {
        var types = new Dictionary<string, string?>(StringComparer.Ordinal);
        void Declare(string name, string? type)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (type != null && visited.Add(type) && _refinementTypes.TryGetValue(type, out var refinement))
                type = refinement.BaseTypeName;
            type = type == null ? null : ContractTranslator.CanonicalScalarType(type) ?? type;
            types[name] = types.TryGetValue(name, out var known) && known != type ? null : type;
        }

        foreach (var parameter in parameters)
            Declare(parameter.Name, parameter.TypeName);
        foreach (var bind in nodes.OfType<BindStatementNode>())
        {
            var type = bind.TypeName ?? bindRefinements.GetValueOrDefault(bind)?.Name;
            // An unannotated mutable rebind of a known name keeps that name's type.
            if (type != null || !bind.IsMutable || !types.ContainsKey(bind.Name))
                Declare(bind.Name, type);
        }
        return types;
    }

    private void AddAssignmentSubtypeObligation(
        string functionId,
        string variableName,
        string? variableType,
        RefinementTypeNode refinementType,
        ExpressionNode assignedValue,
        TextSpan span)
        => AddAssignmentSubtypeObligation(
            functionId,
            variableName,
            variableType,
            GetEffectiveRefinementPredicate(refinementType),
            $"refinement type '{refinementType.Name}'",
            assignedValue,
            span);

    private void AddAssignmentSubtypeObligation(
        string functionId,
        string variableName,
        string? variableType,
        ExpressionNode predicate,
        string refinementDescription,
        ExpressionNode assignedValue,
        TextSpan span)
    {
        var condition = FactCollector.SubstituteSelfRefStatic(
            predicate,
            assignedValue);
        var obligation = _tracker.Add(
            ObligationKind.Subtype,
            functionId,
            $"Assignment to '{variableName}' must preserve {refinementDescription}",
            condition,
            span);
        obligation.ParameterName = variableName;
        obligation.CheckedRefinement = refinementDescription;
        obligation.Write = (predicate, assignedValue, variableType);
    }

    private static ExpressionNode BuildCompoundAssignmentValue(
        CompoundAssignmentStatementNode assignment)
    {
        if (assignment.Operator == CompoundAssignmentOperator.NullCoalesce)
        {
            return new NullCoalesceNode(
                assignment.Span,
                assignment.Target,
                assignment.Value);
        }

        var binaryOperator = assignment.Operator switch
        {
            CompoundAssignmentOperator.Add => BinaryOperator.Add,
            CompoundAssignmentOperator.Subtract => BinaryOperator.Subtract,
            CompoundAssignmentOperator.Multiply => BinaryOperator.Multiply,
            CompoundAssignmentOperator.Divide => BinaryOperator.Divide,
            CompoundAssignmentOperator.Modulo => BinaryOperator.Modulo,
            CompoundAssignmentOperator.BitwiseAnd => BinaryOperator.BitwiseAnd,
            CompoundAssignmentOperator.BitwiseOr => BinaryOperator.BitwiseOr,
            CompoundAssignmentOperator.BitwiseXor => BinaryOperator.BitwiseXor,
            CompoundAssignmentOperator.LeftShift => BinaryOperator.LeftShift,
            CompoundAssignmentOperator.RightShift => BinaryOperator.RightShift,
            _ => throw new ArgumentOutOfRangeException(nameof(assignment))
        };
        return new BinaryOperationNode(
            assignment.Span,
            binaryOperator,
            assignment.Target,
            assignment.Value);
    }

    private void GenerateParameterObligation(ParameterNode param, string functionId, Visibility visibility)
    {
        if (param.InlineRefinement != null)
        {
            var isOut = param.Modifier == ParameterModifier.Out;
            var obl = _tracker.Add(
                isOut ? ObligationKind.Subtype : ObligationKind.RefinementEntry,
                functionId,
                isOut
                    ? $"Out parameter '{param.Name}' must satisfy inline refinement on assignment"
                    : $"Parameter '{param.Name}' must satisfy inline refinement",
                isOut
                    ? FactCollector.SubstituteSelfRefStatic(
                        param.InlineRefinement.Predicate,
                        param.Name)
                    : param.InlineRefinement.Predicate,
                param.Span);
            obl.ParameterName = param.Name;
            if (isOut)
                obl.CheckedRefinement = "inline refinement";

            // A declaration is a boundary assumption, not a proof about callers.
            // Actual argument obligations are generated at the call site.
            if (!isOut || visibility == Visibility.Public)
            {
                obl.Status = ObligationStatus.Boundary;
                obl.SuggestedFix = $"Add runtime guard: if (!({param.Name} satisfies predicate)) throw";
            }
        }

        // Check if parameter type name matches a known refinement type
        if (_refinementTypes.TryGetValue(param.TypeName, out var rtype))
        {
            var isOut = param.Modifier == ParameterModifier.Out;
            var obl = _tracker.Add(
                isOut ? ObligationKind.Subtype : ObligationKind.RefinementEntry,
                functionId,
                isOut
                    ? $"Out parameter '{param.Name}' must satisfy refinement type '{rtype.Name}' on assignment"
                    : $"Parameter '{param.Name}' must satisfy refinement type '{rtype.Name}'",
                isOut
                    ? FactCollector.SubstituteSelfRefStatic(
                        GetEffectiveRefinementPredicate(rtype),
                        param.Name)
                    : GetEffectiveRefinementPredicate(rtype),
                param.Span);
            obl.ParameterName = param.Name;
            if (isOut)
                obl.CheckedRefinement = $"refinement type '{rtype.Name}'";

            if (visibility == Visibility.Public)
            {
                obl.Status = ObligationStatus.Boundary;
                obl.SuggestedFix = $"Add runtime guard for '{rtype.Name}' constraint on '{param.Name}'";
            }
        }
    }

    private ExpressionNode GetEffectiveRefinementPredicate(
        RefinementTypeNode refinementType)
        => EffectiveRefinementPredicate(refinementType, _refinementTypes);

    /// <summary>
    /// A refinement type's predicate conjoined with those of the refinement types it is
    /// based on (the predicate the runtime guard checks).
    /// </summary>
    internal static ExpressionNode EffectiveRefinementPredicate(
        RefinementTypeNode refinementType,
        IReadOnlyDictionary<string, RefinementTypeNode> refinementTypes)
    {
        var predicates = new Stack<ExpressionNode>();
        var current = refinementType;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(current.Name))
        {
            predicates.Push(current.Predicate);
            if (!refinementTypes.TryGetValue(
                    current.BaseTypeName,
                    out current))
            {
                break;
            }
        }

        var effective = predicates.Pop();
        while (predicates.Count > 0)
        {
            effective = new BinaryOperationNode(
                refinementType.Span,
                BinaryOperator.And,
                effective,
                predicates.Pop());
        }
        return effective;
    }

    /// <summary>
    /// Scans statements for ArrayAccessNode on indexed-typed parameters and
    /// generates IndexBounds obligations with condition: (&amp;&amp; (&gt;= index INT:0) (&lt; index sizeParam)).
    /// </summary>
    private void GenerateIndexBoundsForBody(
        IReadOnlyList<StatementNode> body,
        IReadOnlyList<ParameterNode> parameters,
        string functionId,
        Visibility visibility)
    {
        // Build lookup: parameter name -> indexed type (if the parameter's type matches)
        var indexedParams = new Dictionary<string, (ParameterNode Param, IndexedTypeNode IType)>(StringComparer.Ordinal);
        foreach (var param in parameters)
        {
            // Match parameter type name against indexed type names
            // Support both exact name match (e.g., "SizedList") and generic syntax (e.g., "SizedList<i32>")
            var baseTypeName = param.TypeName;
            var genericIdx = baseTypeName.IndexOf('<');
            if (genericIdx > 0)
                baseTypeName = baseTypeName.Substring(0, genericIdx);

            if (_indexedTypes.TryGetValue(baseTypeName, out var itype))
            {
                indexedParams[param.Name] = (param, itype);
            }
        }

        // Propagate logical bounds through local aliases. Runtime emission uses
        // the same alias relationship so reads and writes preserve the modeled
        // indexed-type boundary instead of falling back to physical capacity.
        var ambiguousAliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bind in body
                     .SelectMany(DescendantsAndSelf)
                     .OfType<BindStatementNode>())
        {
            if (bind.Initializer is ReferenceNode source
                && indexedParams.TryGetValue(source.Name, out var indexedSource))
            {
                if (indexedParams.ContainsKey(bind.Name))
                {
                    ambiguousAliases.Add(bind.Name);
                }
                else
                {
                    indexedParams[bind.Name] = indexedSource;
                }
            }
        }
        foreach (var alias in ambiguousAliases)
            indexedParams.Remove(alias);
        foreach (var lambdaParameterName in body
                     .SelectMany(DescendantsAndSelf)
                     .OfType<LambdaExpressionNode>()
                     .SelectMany(lambda => lambda.Parameters)
                     .Select(parameter => parameter.Name)
                     .Distinct(StringComparer.Ordinal))
        {
            // A lambda parameter shadows any outer indexed variable with the
            // same name. The flat obligation walk cannot safely reuse the
            // outer logical size, so fall back to runtime collection bounds.
            indexedParams.Remove(lambdaParameterName);
        }

        foreach (var access in body
                     .SelectMany(DescendantsAndSelf)
                     .OfType<ArrayAccessNode>())
        {
            GenerateIndexBounds(access, indexedParams, functionId, visibility);
        }

        foreach (var write in body
                     .SelectMany(DescendantsAndSelf)
                     .OfType<CollectionSetIndexNode>())
        {
            GenerateIndexBounds(
                new ArrayAccessNode(
                    write.Span,
                    new ReferenceNode(write.Span, write.CollectionName, isVerbatim: true),
                    write.Index),
                indexedParams,
                functionId,
                visibility);
        }
    }

    private void GenerateIndexBounds(
        ArrayAccessNode access,
        Dictionary<string, (ParameterNode Param, IndexedTypeNode IType)> indexedParams,
        string functionId,
        Visibility visibility)
    {
        // Check if the array expression references an indexed-typed parameter
        var arrayName = GetReferenceName(access.Array);
        if (arrayName != null && indexedParams.TryGetValue(arrayName, out var info))
        {
            var dummySpan = new TextSpan(0, 0, 1, 1);

            // Build obligation condition: (&& (>= index INT:0) (< index sizeParam))
            var indexExpr = access.Index;
            var zeroLit = new IntLiteralNode(dummySpan, 0);
            var sizeRef = new ReferenceNode(dummySpan, info.IType.SizeParam, isVerbatim: true);

            var geZero = new BinaryOperationNode(dummySpan, BinaryOperator.GreaterOrEqual, indexExpr, zeroLit);
            var ltSize = new BinaryOperationNode(dummySpan, BinaryOperator.LessThan, indexExpr, sizeRef);
            var boundsCheck = new BinaryOperationNode(dummySpan, BinaryOperator.And, geZero, ltSize);

            var obl = _tracker.Add(
                ObligationKind.IndexBounds,
                functionId,
                $"Index access on '{arrayName}' must be within bounds [0, {info.IType.SizeParam})",
                boundsCheck,
                access.Span);
            obl.ParameterName = arrayName;

            if (visibility == Visibility.Public)
            {
                obl.Status = ObligationStatus.Boundary;
                obl.SuggestedFix = $"Add runtime bounds check before accessing '{arrayName}'";
            }
        }
        else
        {
            var dummySpan = new TextSpan(0, 0, 1, 1);
            var zeroLit = new IntLiteralNode(dummySpan, 0);
            var geZero = new BinaryOperationNode(
                dummySpan,
                BinaryOperator.GreaterOrEqual,
                access.Index,
                zeroLit);
            var ltLength = new BinaryOperationNode(
                dummySpan,
                BinaryOperator.LessThan,
                access.Index,
                new ArrayLengthNode(dummySpan, access.Array));
            var boundsCheck = new BinaryOperationNode(
                dummySpan,
                BinaryOperator.And,
                geZero,
                ltLength);
            _tracker.Add(
                ObligationKind.IndexBounds,
                functionId,
                "Index access must be within the runtime collection bounds",
                boundsCheck,
                access.Span);
        }
    }

    private static string? GetReferenceName(ExpressionNode expr)
    {
        if (expr is ReferenceNode refNode)
            return refNode.Name;
        return null;
    }
}
