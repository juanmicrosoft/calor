using System.Text;
using System.Collections.Immutable;
using Calor.Compiler.Analysis.Dataflow;
using Calor.Compiler.Ast;
using Calor.Compiler.Migration;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Import ContractMode from Program.cs
using ContractMode = Calor.Compiler.ContractMode;
using Binder = Calor.Compiler.Binding.Binder;

namespace Calor.Compiler.CodeGen;

/// <summary>
/// Contract enforcement mode for code generation.
/// </summary>
public enum EmitContractMode
{
    /// <summary>
    /// No contract checks emitted.
    /// </summary>
    Off,

    /// <summary>
    /// Full contract checks with detailed messages.
    /// </summary>
    Debug,

    /// <summary>
    /// Lean contract checks with minimal messages.
    /// </summary>
    Release
}

public sealed record CrossModuleFunctionTarget(
    string ModuleName,
    string NamespaceIdentity,
    string ModuleClassName)
{
    internal string QualifiedClassName => string.IsNullOrEmpty(NamespaceIdentity)
        ? ModuleClassName : $"{NamespaceIdentity}.{ModuleClassName}";
    internal static CrossModuleFunctionTarget? Create(
        ModuleNode module,
        FunctionNode function)
    {
        var namespaceIdentity = function.NamespaceIdentity;
        if (namespaceIdentity == null)
        {
            var hasExplicitTopology =
                module.NamespaceScopes.Count > 0
                || module.Usings.Any(item => item.NamespaceScopeId != null)
                || module.Interfaces.Cast<AstNode>()
                    .Concat(module.Enums)
                    .Concat(module.EnumExtensions)
                    .Concat(module.Delegates)
                    .Concat(module.Classes)
                    .Concat(module.Functions)
                    .Concat(module.InteropBlocks)
                    .Concat(module.TypePreprocessorBlocks)
                    .Any(item =>
                        item.NamespaceScopeId != null
                        && !(item.NamespaceScopeId == ""
                             && !string.IsNullOrEmpty(
                                 item.NamespaceIdentity)));
            if (hasExplicitTopology)
                return null;

            namespaceIdentity =
                string.IsNullOrEmpty(module.Name) || module.Name == "_global"
                    ? ""
                    : module.Name;
        }

        var moduleClassName = string.IsNullOrEmpty(namespaceIdentity)
            ? "GlobalModule"
            : namespaceIdentity.Split('.').Last() + "Module";
        return new CrossModuleFunctionTarget(
            module.Name,
            namespaceIdentity,
            moduleClassName);
    }
}

/// <summary>
/// Emits C# source code from an Calor AST.
/// </summary>
public sealed class CSharpEmitter : IAstVisitor<string>, IAstResultObserver<string>
{
    private readonly record struct UsingDirectiveKey(
        string Namespace,
        string? Alias,
        bool IsStatic,
        bool IsGlobal,
        string? NamespaceScopeId);

    private sealed class EmissionContext
    {
        public EmissionContext(int indentLevel = 0)
        {
            IndentLevel = indentLevel;
        }

        public StringBuilder Writer { get; } = new();
        public int IndentLevel { get; set; }
    }

    private EmissionContext _emissionContext = new();
    private HashSet<string> _reservedGeneratedIdentifiers = new(StringComparer.Ordinal);
    // Next suffix to try per base name in _reservedGeneratedIdentifiers; see ReserveGeneratedIdentifier.
    private Dictionary<string, int> _generatedIdentifierCursors = new(StringComparer.Ordinal);
    private string? _currentClassName;
    private ClassDefinitionNode? _currentClassDeclaration;
    private string? _currentClassIdentity;
    private HashSet<string> _currentModuleFunctionNames = new(StringComparer.Ordinal);
    private HashSet<string> _allModuleFunctionNames = new(StringComparer.Ordinal);
    private HashSet<string> _allModuleQualifiedFunctionNames = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, CrossModuleFunctionTarget> _intraModuleFunctionModules =
        new Dictionary<string, CrossModuleFunctionTarget>(StringComparer.Ordinal);
    private HashSet<FunctionNode> _moduleFunctionsRequiringWiderVisibility = [];
    private HashSet<string> _currentClassMemberNames = new(StringComparer.Ordinal);

    /// <summary>v0.17 R4(b) / #1137 — the classes declared in the module being
    /// emitted, so a derived class's inherited members can be enumerated when
    /// its whole base chain is local. Empty means every base is opaque, which is
    /// #823's original assumption.</summary>
    private IReadOnlyList<ClassDefinitionNode> _moduleClasses = Array.Empty<ClassDefinitionNode>();
    private ModuleNode? _asyncTypeModule;
    private IReadOnlyDictionary<TextSpan, string>? _boundCrossModuleCallTargets;
    private IReadOnlyDictionary<TextSpan, Binding.FunctionSymbol>? _boundSourceExtensionCallTargets;
    private Stack<(string? ClassName, string? ClassIdentity, HashSet<string> Members, bool Suppress)> _classMemberScopes = new();
    private bool _suppressCrossModuleQualification;
    private readonly HashSet<int> _preambleDirectiveStarts = new();
    private readonly HashSet<int> _compilationUnitDirectiveStarts = new();
    private readonly HashSet<UsingDirectiveNode> _compilationUnitUsings =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> _compilationUnitInteropStarts = new();

    /// <summary>
    /// Bare or explicit function target → emitted namespace/static-class
    /// container, for qualifying cross-module calls at emission (G3/#809).
    /// Without qualification a
    /// bare-name call into another module emits as-is and fails csc with
    /// CS0103 (each module emits into its own namespace/static class). Only
    /// unambiguous names appear here; ambiguous bare names stay bare (and are
    /// likewise skipped by cross-module effect resolution). Null for
    /// single-module compiles.
    /// </summary>
    public IReadOnlyDictionary<string, CrossModuleFunctionTarget>? CrossModuleFunctionModules
    {
        get;
        set;
    }
    private string? _currentFunctionId;

    private static readonly string[] DeclaringNameProperties =
        ["VariableName", "BindingName", "IndexVariableName", "KeyName", "ValueName", "PointerName"];

    /// <summary>0.25 F3 (#847): names a node and its descendants declare (an
    /// over-approximation only leaves more names bare for C#).</summary>
    private static IEnumerable<string> DeclaredNames(AstNode node)
    {
        var own = node switch
        {
            BindStatementNode bind => bind.Name,
            ParameterNode parameter => parameter.Name,
            LambdaParameterNode parameter => parameter.Name,
            VariablePatternNode pattern => pattern.Name,
            VarPatternNode pattern => pattern.Name,
            _ => null,
        };
        if (own != null)
            yield return own;
        foreach (var property in DeclaringNameProperties)
        {
            if (node.GetType().GetProperty(property)?.GetValue(node) is string name)
                yield return name;
        }
        foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
        {
            foreach (var name in DeclaredNames(child))
                yield return name;
        }
    }

    // 0.25 F3 (#847): see EmitCallableBody.
    private HashSet<string> _bareCallNames = new(StringComparer.Ordinal);
    private HashSet<string> _enclosingCallableNames = new(StringComparer.Ordinal);
    private IEnumerable<string>? _localFunctionEnclosingNames;
    private string? _currentFilePath;
    private string _currentNamespace = "";
    private string? _currentInlineReturnRefinement;
    private string? _currentYieldRefinement;
    private int _inlineReturnGuardCounter;
    private ReturnLoweringContext? _currentReturnLowering;
    private string? _currentReturnValueType;
    private IReadOnlyDictionary<IfStatementNode, ReturnStatementNode> _canonicalLiteralReturns =
        new Dictionary<IfStatementNode, ReturnStatementNode>();
    private Dictionary<string, string> _parameterTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _capturedParameterNames = new(StringComparer.Ordinal);
    private int _contractExpressionDepth;
    private int _statementDepth;
    private int _lambdaDepth;
    private string? _postconditionResultIdentifier;
    private int _postconditionResultShadowDepth;
    private int _returnLoweringCounter;
    private readonly EmitContractMode _contractMode;
    private readonly ModuleVerificationResult? _verificationResults;
    private readonly ModuleInheritanceResult? _inheritanceResult;
    private readonly Verification.Obligations.ObligationTracker? _obligationTracker;
    private readonly Verification.Obligations.ObligationPolicy _obligationPolicy;
    private readonly Diagnostics.DiagnosticBag? _diagnostics;
    private readonly Diagnostics.DiagnosticBag _standaloneDiagnostics = new();
    private string _overflowContext = "checked";

    private ContractMode ProjectionContractMode => _contractMode switch
    {
        EmitContractMode.Off => ContractMode.Off,
        EmitContractMode.Release => ContractMode.Release,
        _ => ContractMode.Debug
    };

    public Diagnostics.DiagnosticBag EmissionDiagnostics
        => _diagnostics ?? _standaloneDiagnostics;

    // Track current indices for contract emission
    private int _currentPostconditionIndex;

    // Track declared variables in current function scope for reassignment detection
    // Scope-aware declared-variable tracking (#732): a stack of block scopes, reset to
    // a single base scope at each function/method/accessor/ctor. A mutable §B rebind
    // emits a reassignment (`x = …`) only when the name is visible in a live (enclosing)
    // scope; a rebind whose earlier declaration lives in a now-closed sibling block
    // re-declares (`var x = …`) instead — matching C#, which forbids reassigning an
    // out-of-scope local (CS0103). Push on entering a control-flow block, pop on leaving.
    // Starts with a base scope so isolated statement/expression emission (tests, or any
    // path not entered through a function/method ResetDeclScopes) always has a live scope.
    private List<HashSet<string>> _declScopes = new() { new(StringComparer.Ordinal) };
    /// <param name="RefinementName">
    /// The §RTYPE name when the variable's type is a named refinement (null for an inline-only
    /// refinement). An unannotated bind from such a variable inherits it (#1529).
    /// </param>
    /// <param name="HasInlineRefinement">
    /// True when the predicate includes a parameter's inline refinement.
    /// </param>
    private sealed record RefinementConstraint(
        ExpressionNode Predicate,
        string Description,
        string TypeName,
        string? RefinementName = null,
        bool HasInlineRefinement = false)
    {
        /// <summary>
        /// The <see cref="Verification.Obligations.Obligation.CheckedRefinement"/> values whose
        /// Discharged obligations together prove this whole predicate.
        /// </summary>
        public IReadOnlyList<string> ObligationKeys =>
            (RefinementName, HasInlineRefinement) switch
            {
                (null, _) => ["inline refinement"],
                ({ } name, false) => [$"refinement type '{name}'"],
                ({ } name, true) => [$"refinement type '{name}'", "inline refinement"],
            };
    }

    /// <summary>
    /// Unannotated binds whose type the type checker inferred as a named refinement (#1529).
    /// </summary>
    private IReadOnlyDictionary<AstNode, string> _inferredRefinements =
        new Dictionary<AstNode, string>(ReferenceEqualityComparer.Instance);
    private sealed record CallableReturnShape(
        string DeclarationType,
        string? ValueType)
    {
        public bool HasValue => ValueType != null;
    }
    private sealed record PostconditionEmission(
        EnsuresNode Contract,
        string? InheritedFrom = null);
    private sealed record ReturnLoweringContext(
        string ExitLabel,
        string? ResultIdentifier);
    private List<Dictionary<string, RefinementConstraint?>> _refinementDeclScopes =
        new() { new(StringComparer.Ordinal) };
    private List<Dictionary<string, string?>> _indexedBoundScopes =
        new() { new(StringComparer.Ordinal) };
    private HashSet<string> _outParameterNames = new(StringComparer.Ordinal);
    private int _indexGuardCounter;
    private int _mutationGuardCounter;

    private void ResetDeclScopes(
        IReadOnlyList<ParameterNode>? parameters = null,
        AstNode? callable = null)
    {
        _parameterTypes.Clear();
        _capturedParameterNames.Clear();
        if (callable != null && parameters != null)
            _capturedParameterNames.UnionWith(FindCapturedNames(
                Analysis.RecursiveAstWalker.GetAllChildren(callable),
                parameters.Select(parameter => parameter.Name)));
        _declScopes.Clear();
        _declScopes.Add(new HashSet<string>(StringComparer.Ordinal));
        _refinementDeclScopes.Clear();
        _refinementDeclScopes.Add(
            new Dictionary<string, RefinementConstraint?>(StringComparer.Ordinal));
        _indexedBoundScopes.Clear();
        _indexedBoundScopes.Add(new Dictionary<string, string?>(StringComparer.Ordinal));
        _outParameterNames.Clear();
        _indexGuardCounter = 0;
        _mutationGuardCounter = 0;
        if (parameters != null)
        {
            // Parameters live in the base scope so a mutable §B{~param} rebind is a
            // reassignment (`param = …`, valid), not a re-declaration that shadows the
            // parameter (CS0136) — matching BindValidationPass, which seeds parameters
            // into its base scope too (#732).
            foreach (var p in parameters)
            {
                _parameterTypes[p.Name] = MapTypeName(p.TypeName);
                var name = SanitizeIdentifier(p.Name);
                _declScopes[0].Add(name);
                if (p.Modifier.HasFlag(ParameterModifier.Out))
                {
                    _outParameterNames.Add(name);
                }
                var hasNamedRefinement =
                    _refinementTypes.TryGetValue(p.TypeName, out var refinementType);
                if (p.InlineRefinement?.Predicate is { } inlinePredicate
                    && hasNamedRefinement)
                {
                    _refinementDeclScopes[0][name] = new RefinementConstraint(
                        new BinaryOperationNode(
                            p.Span,
                            BinaryOperator.And,
                            GetEffectiveRefinementPredicate(refinementType!),
                            inlinePredicate),
                        $"refinement type '{refinementType!.Name}' and inline refinement for parameter '{p.Name}'",
                        ResolveRefinementBaseType(refinementType),
                        refinementType.Name,
                        HasInlineRefinement: true);
                }
                else if (p.InlineRefinement?.Predicate is { } inlineOnlyPredicate)
                {
                    _refinementDeclScopes[0][name] = new RefinementConstraint(
                        inlineOnlyPredicate,
                        $"inline refinement for parameter '{p.Name}'",
                        p.TypeName,
                        HasInlineRefinement: true);
                }
                else if (hasNamedRefinement)
                {
                    _refinementDeclScopes[0][name] = NamedRefinementConstraint(refinementType!);
                }

                var indexedTypeName = p.TypeName;
                var genericIndex = indexedTypeName.IndexOf('<');
                if (genericIndex > 0)
                    indexedTypeName = indexedTypeName[..genericIndex];
                if (_indexedTypes.TryGetValue(indexedTypeName, out var indexedType))
                {
                    var hasRuntimeWitness = parameters.Any(candidate =>
                        string.Equals(
                            SanitizeIdentifier(candidate.Name),
                            SanitizeIdentifier(indexedType.SizeParam),
                            StringComparison.Ordinal));
                    _indexedBoundScopes[0][name] = hasRuntimeWitness
                        ? indexedType.SizeParam
                        : $"missing:{indexedType.SizeParam}";
                }
            }
        }
    }

    private void PushDeclScope()
    {
        _declScopes.Add(new HashSet<string>(StringComparer.Ordinal));
        _refinementDeclScopes.Add(
            new Dictionary<string, RefinementConstraint?>(StringComparer.Ordinal));
        _indexedBoundScopes.Add(new Dictionary<string, string?>(StringComparer.Ordinal));
    }

    private static HashSet<string> FindCapturedNames(IEnumerable<AstNode> roots, IEnumerable<string> candidates)
    {
        var names = candidates.ToHashSet(StringComparer.Ordinal);
        var captured = new HashSet<string>(StringComparer.Ordinal);
        void Collect(AstNode node, IReadOnlySet<string> shadowed, bool insideLambda)
        {
            if (node is LambdaExpressionNode lambda)
            {
                shadowed = shadowed.Concat(lambda.Parameters.Select(parameter => parameter.Name))
                    .ToHashSet(StringComparer.Ordinal);
                insideLambda = true;
            }
            if (insideLambda)
            {
                var reference = node switch
                {
                    ReferenceNode value => value.Name,
                    BindStatementNode { IsMutable: true } binding => binding.Name,
                    CallExpressionNode call => call.Target,
                    CallStatementNode call => call.Target,
                    _ => null
                };
                var receiver = reference?.Split('.')[0];
                if (receiver != null && names.Contains(receiver) && !shadowed.Contains(receiver))
                    captured.Add(receiver);
                if (node is RawCSharpNode or RawCSharpExpressionNode)
                    captured.UnionWith(names.Where(name => !shadowed.Contains(name)));
            }
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
                Collect(child, shadowed, insideLambda);
        }
        foreach (var root in roots)
            Collect(root, new HashSet<string>(StringComparer.Ordinal), false);
        return captured;
    }

    private void PopDeclScope()
    {
        // Popping should never reach the base scope — that means an unbalanced
        // Push/Pop site. Assert in Debug/tests; guard in Release so a stray imbalance
        // can't crash real codegen.
        System.Diagnostics.Debug.Assert(_declScopes.Count > 1, "unbalanced PushDeclScope/PopDeclScope");
        if (_declScopes.Count > 1)
        {
            _declScopes.RemoveAt(_declScopes.Count - 1);
            _refinementDeclScopes.RemoveAt(_refinementDeclScopes.Count - 1);
            _indexedBoundScopes.RemoveAt(_indexedBoundScopes.Count - 1);
        }
    }

    private bool IsVarDeclaredInScope(string name)
    {
        var sanitizedName = SanitizeIdentifier(name);
        for (var i = _declScopes.Count - 1; i >= 0; i--)
        {
            if (_declScopes[i].Contains(name) ||
                _declScopes[i].Contains(sanitizedName))
            {
                return true;
            }
        }

        return false;
    }

    private void DeclareVarInScope(string name)
    {
        System.Diagnostics.Debug.Assert(_declScopes.Count > 0, "DeclareVarInScope with no active scope");
        if (_declScopes.Count == 0)
        {
            ResetDeclScopes();
        }

        _declScopes[^1].Add(name);
        InvalidateDeclaredType(name);
    }

    private void InvalidateDeclaredType(string name)
    {
        var normalized = SanitizeIdentifier(name);
        foreach (var key in _parameterTypes.Keys.Where(key =>
            SanitizeIdentifier(key).Equals(normalized, StringComparison.Ordinal)).ToArray())
            _parameterTypes.Remove(key);
    }

    private void InvalidateScopeDeclarations(AstNode scope)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Collect(AstNode node)
        {
            if (!ReferenceEquals(node, scope)
                && node is LambdaExpressionNode or ForallExpressionNode or ExistsExpressionNode)
                return;
            if (node is not (ReferenceNode or ParameterNode or LambdaParameterNode
                or TypeParameterNode or QuantifierVariableNode or LabelStatementNode))
                AddReservedIdentifiers(names, node);
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
                Collect(child);
        }
        Collect(scope);
        foreach (var name in names)
            InvalidateDeclaredType(name);
    }

    private RefinementConstraint NamedRefinementConstraint(RefinementTypeNode refinementType)
        => new(
            GetEffectiveRefinementPredicate(refinementType),
            $"refinement type '{refinementType.Name}'",
            ResolveRefinementBaseType(refinementType),
            refinementType.Name);

    /// <summary>
    /// The named refinement a bind's variable has: its annotation, or, for an unannotated bind
    /// (#1529), the refinement of its initializer. An inferred local carries the refinement, so
    /// it is declared exactly as <c>§B{x:Nat}</c> would be and every later write is guarded.
    /// The type checker's inference is authoritative; a direct read or inc/dec of a variable
    /// with a named refinement is also recognized where the checker does not run (class
    /// members). Inline-only refinements are not inherited: the checker types such a parameter
    /// as its base type.
    /// </summary>
    private RefinementTypeNode? GetBindRefinementType(BindStatementNode node)
    {
        if (node.TypeName != null)
            return _refinementTypes.TryGetValue(node.TypeName, out var annotated) ? annotated : null;
        if (node.Initializer is null)
            return null;
        if (_inferredRefinements.TryGetValue(node, out var inferredName)
            && _refinementTypes.TryGetValue(inferredName, out var inferred))
        {
            return inferred;
        }

        var source = node.Initializer switch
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
        return source != null
            && TryGetRefinementConstraint(source.Name, out var constraint)
            && constraint.RefinementName is { } sourceName
            && _refinementTypes.TryGetValue(sourceName, out var sourceRefinement)
                ? sourceRefinement
                : null;
    }

    private void DeclareRefinementInScope(string name, RefinementConstraint? constraint)
    {
        System.Diagnostics.Debug.Assert(
            _refinementDeclScopes.Count > 0,
            "DeclareRefinementInScope with no active scope");
        _refinementDeclScopes[^1][SanitizeIdentifier(name)] = constraint;
    }

    private void SetRefinementForExistingVariable(
        string name,
        RefinementConstraint? constraint)
    {
        var sanitizedName = SanitizeIdentifier(name);
        for (var i = _refinementDeclScopes.Count - 1; i >= 0; i--)
        {
            if (_declScopes[i].Contains(sanitizedName))
            {
                _refinementDeclScopes[i][sanitizedName] = constraint;
                return;
            }
        }

        DeclareRefinementInScope(sanitizedName, constraint);
    }

    private bool TryGetRefinementConstraint(
        string name,
        out RefinementConstraint constraint)
    {
        var sanitizedName = SanitizeIdentifier(name);
        for (var i = _refinementDeclScopes.Count - 1; i >= 0; i--)
        {
            if (_refinementDeclScopes[i].TryGetValue(sanitizedName, out var candidate))
            {
                constraint = candidate!;
                return candidate is not null;
            }
        }

        constraint = null!;
        return false;
    }

    private void DeclareIndexedBoundInScope(string name, string? sizeParameter)
        => _indexedBoundScopes[^1][SanitizeIdentifier(name)] = sizeParameter;

    private void SetIndexedBoundForExistingVariable(
        string name,
        string? sizeParameter)
    {
        var sanitizedName = SanitizeIdentifier(name);
        for (var i = _indexedBoundScopes.Count - 1; i >= 0; i--)
        {
            if (_declScopes[i].Contains(sanitizedName))
            {
                _indexedBoundScopes[i][sanitizedName] = sizeParameter;
                return;
            }
        }

        DeclareIndexedBoundInScope(sanitizedName, sizeParameter);
    }

    private bool TryGetIndexedBound(string name, out string sizeParameter)
    {
        var sanitizedName = SanitizeIdentifier(name);
        for (var i = _indexedBoundScopes.Count - 1; i >= 0; i--)
        {
            if (_indexedBoundScopes[i].TryGetValue(sanitizedName, out var candidate))
            {
                sizeParameter = candidate!;
                return candidate is not null;
            }
        }

        sizeParameter = "";
        return false;
    }

    private string? GetIndexedBoundForBinding(BindStatementNode node)
    {
        if (node.TypeName != null)
        {
            var typeName = node.TypeName;
            var genericIndex = typeName.IndexOf('<');
            if (genericIndex > 0)
                typeName = typeName[..genericIndex];
            if (_indexedTypes.TryGetValue(typeName, out var indexedType))
            {
                return IsVarDeclaredInScope(indexedType.SizeParam)
                    ? indexedType.SizeParam
                    : $"missing:{indexedType.SizeParam}";
            }
        }

        return node.Initializer is ReferenceNode reference
            && TryGetIndexedBound(reference.Name, out var aliasedBound)
            ? aliasedBound
            : null;
    }

    private static bool IsMissingIndexedWitness(
        string bound,
        out string witnessName)
    {
        const string prefix = "missing:";
        if (bound.StartsWith(prefix, StringComparison.Ordinal))
        {
            witnessName = bound[prefix.Length..];
            return true;
        }

        witnessName = "";
        return false;
    }


    // AST/type-driven namespace dependency registry. Dependencies are registered
    // by node visitors and the centralized type mapper, never inferred from text.
    private HashSet<string> _requiredNamespaces = new(StringComparer.Ordinal);

    // Indexed type name → base type for erasure (populated during Visit(ModuleNode))
    private Dictionary<string, string> _indexedTypeErasure = new(StringComparer.Ordinal);
    private Dictionary<string, IndexedTypeNode> _indexedTypes = new(StringComparer.Ordinal);
    private Dictionary<string, RefinementTypeNode> _refinementTypes =
        new(StringComparer.Ordinal);

    public CSharpEmitter() : this(EmitContractMode.Debug)
    {
    }

    public CSharpEmitter(ContractMode contractMode) : this(contractMode, null, null)
    {
    }

    public CSharpEmitter(ContractMode contractMode, ModuleVerificationResult? verificationResults)
        : this(contractMode, verificationResults, null)
    {
    }

    /// <summary>
    /// Delete runtime guards on clean Proven/Discharged verdicts. Default true since
    /// v0.15 (roadmap §4.5; the differential gate is at 0 mismatches). Set false to
    /// keep every guard and treat verdicts as diagnostic only.
    /// </summary>
    public bool ElideProvenGuards { get; set; } = true;

    private bool ShouldEmitObligationGuard(
        Verification.Obligations.ObligationKind kind,
        Parsing.TextSpan? span = null,
        string? parameterName = null,
        IEnumerable<RefinementConstraint>? enforcedConstraints = null)
    {
        if (_contractMode == EmitContractMode.Off)
            return true;
        if (_obligationTracker is null || _currentFunctionId is null)
            return true;

        var matching = _obligationTracker.Obligations.Where(obligation =>
                obligation.FunctionId == _currentFunctionId
                && obligation.Kind == kind
                && (parameterName is null
                    || string.Equals(
                        obligation.ParameterName,
                        parameterName,
                        StringComparison.Ordinal))
                && (span is null || obligation.Span.Start == span.Value.Start))
            .ToArray();
        if (enforcedConstraints != null)
        {
            // Scalar return proofs use successful inline rechecks to define normal exits.
            // A separate subtype discharge must not remove that path condition.
            if (enforcedConstraints.Any(constraint => constraint.HasInlineRefinement)
                && _verificationResults?.GetFunctionResult(_currentFunctionId)?.PostconditionResults
                    .Any(post => post.EffectiveOutcome.ModelDependencies
                        .Any(model => model.Form == ProofModelRegistry.ScalarSsa)) == true)
                return true;

            // A write guard may be elided only by obligations for exactly the refinements it
            // enforces, and only if every one of them is covered. The generator tracks
            // variables by name and the emitter by scope, so they can disagree on which
            // refinement a write must preserve; a mismatch keeps the guard (#1529 review).
            var keys = enforcedConstraints
                .SelectMany(constraint => constraint.ObligationKeys)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            matching = matching
                .Where(obligation => obligation.CheckedRefinement != null
                    && keys.Contains(obligation.CheckedRefinement, StringComparer.Ordinal))
                .ToArray();
            if (keys.Any(key => !matching.Any(obligation =>
                    string.Equals(obligation.CheckedRefinement, key, StringComparison.Ordinal))))
            {
                return true;
            }
        }
        if (matching.Length == 0)
            return true;

        return matching.Any(obligation =>
        {
            var action = _obligationPolicy.GetAction(obligation);
            return Verification.Obligations.ObligationPolicy.RequiresGuard(action)
                || obligation.Status
                    != Verification.Obligations.ObligationStatus.Discharged
                || obligation.Outcome is { CanElideGuard: false }
                || !ElideProvenGuards;
        });
    }

    public CSharpEmitter(ContractMode contractMode, ModuleVerificationResult? verificationResults, ModuleInheritanceResult? inheritanceResult,
        Verification.Obligations.ObligationTracker? obligationTracker = null,
        Diagnostics.DiagnosticBag? diagnostics = null,
        Verification.Obligations.ObligationPolicy? obligationPolicy = null)
    {
        _contractMode = contractMode switch
        {
            ContractMode.Off => EmitContractMode.Off,
            ContractMode.Release => EmitContractMode.Release,
            _ => EmitContractMode.Debug
        };
        _verificationResults = verificationResults;
        _inheritanceResult = inheritanceResult;
        _obligationTracker = obligationTracker;
        _diagnostics = diagnostics;
        _obligationPolicy = obligationPolicy ?? Verification.Obligations.ObligationPolicy.Default;
    }

    public CSharpEmitter(EmitContractMode contractMode)
    {
        _contractMode = contractMode;
        _obligationPolicy = Verification.Obligations.ObligationPolicy.Default;
    }

    /// <summary>
    /// When set, the emitter writes <c>#line</c> directives before each
    /// statement-level construct so Roslyn diagnostics, debugger sessions and
    /// stack traces map back to the original <c>.calr</c> source instead of the
    /// generated <c>.g.cs</c> file. Generated-only regions (headers, contract
    /// checks, closing braces) are reset with <c>#line default</c> so they
    /// attribute honestly to the generated file. Null (the default) disables
    /// source mapping entirely.
    /// </summary>
    public string? LineDirectiveFilePath { get; set; }

    /// <summary>
    /// The project's nullable context (#1782). A whole-file preserved original is emitted
    /// with a leading <c>#nullable restore</c> when this is enable, warnings or annotations,
    /// so the original compiles in the project's context rather than the disabled context
    /// Roslyn gives a <c>*.g.cs</c> file. Disable (the default) emits the original unchanged.
    /// </summary>
    public Microsoft.CodeAnalysis.NullableContextOptions ProjectNullableContext { get; init; }
    public LanguageVersion TargetLanguageVersion { get; init; }

    private bool SupportsUnions => TargetLanguageVersion != LanguageVersion.Default
        && TargetLanguageVersion.MapSpecifiedToEffectiveVersion() >= LanguageVersion.CSharp15;

    /// <summary>The <c>.calr</c> path, used to keep a generated-named original generated.</summary>
    public string? PreservedSourcePath { get; init; }

    internal Func<AstNode, string, string>? AnnotateSource { get; init; }
    internal Func<AstNode, string>? CallableOrigin { get; init; }
    internal Func<ClassDefinitionNode, string>? TypeOrigin { get; init; }

    string IAstResultObserver<string>.Observe(AstNode node, string result) =>
        node is ExpressionNode or StatementNode && result.Length > 0 && AnnotateSource is { } annotate
            ? annotate(node, result)
            : result;

    // Escaped form of LineDirectiveFilePath, computed once per Emit call.
    private string? _lineDirectiveFile;

    public string Emit(ModuleNode module, string? filePath = null)
    {
        ResetModuleState(module, filePath);
        return Visit(module);
    }

    private void ResetModuleState(ModuleNode module, string? filePath)
    {
        _emissionContext = new EmissionContext();
        _canonicalLiteralReturns = IfStatementNode.GetCanonicalLiteralReturns(module);
        _reservedGeneratedIdentifiers = CollectReservedModuleIdentifiers(module);
        _generatedIdentifierCursors = new Dictionary<string, int>(StringComparer.Ordinal);
        _currentClassName = null;
        _currentClassIdentity = null;
        _currentModuleFunctionNames = new HashSet<string>(StringComparer.Ordinal);
        _intraModuleFunctionModules =
            CompilationDriver.BuildIntraModuleFunctionMap(module);
        _allModuleFunctionNames = module.Functions
            .Select(function => GetModuleFunctionLookupName(function.Name))
            .ToHashSet(StringComparer.Ordinal);
        _allModuleQualifiedFunctionNames =
            CollectQualifiedModuleFunctionNames(module);
        _moduleFunctionsRequiringWiderVisibility =
            CollectFunctionsRequiringWiderVisibility(
                module,
                _intraModuleFunctionModules);
        _currentClassMemberNames = new HashSet<string>(StringComparer.Ordinal);
        _moduleClasses = module.Classes;
        _asyncTypeModule = module;
        _boundCrossModuleCallTargets = null;
        _boundSourceExtensionCallTargets = null;
        _classMemberScopes =
            new Stack<(string? ClassName, string? ClassIdentity, HashSet<string> Members, bool Suppress)>();
        _suppressCrossModuleQualification = false;
        _preambleDirectiveStarts.Clear();
        _compilationUnitDirectiveStarts.Clear();
        _compilationUnitUsings.Clear();
        _compilationUnitInteropStarts.Clear();
        _currentFunctionId = null;
        _currentFilePath = filePath;
        _currentNamespace = "";
        _currentInlineReturnRefinement = null;
        _currentYieldRefinement = null;
        _inlineReturnGuardCounter = 0;
        _currentReturnLowering = null;
        _postconditionResultIdentifier = null;
        _postconditionResultShadowDepth = 0;
        _returnLoweringCounter = 0;
        _currentPostconditionIndex = 0;
        _declScopes = new List<HashSet<string>> { new(StringComparer.Ordinal) };
        _refinementDeclScopes =
            new List<Dictionary<string, RefinementConstraint?>>
            {
                new(StringComparer.Ordinal)
            };
        _indexedBoundScopes =
            new List<Dictionary<string, string?>>
            {
                new(StringComparer.Ordinal)
            };
        _outParameterNames = new HashSet<string>(StringComparer.Ordinal);
        _indexGuardCounter = 0;
        _mutationGuardCounter = 0;
        _requiredNamespaces = new HashSet<string>(StringComparer.Ordinal)
        {
            "System"
        };
        _indexedTypeErasure = new Dictionary<string, string>(StringComparer.Ordinal);
        _indexedTypes = new Dictionary<string, IndexedTypeNode>(StringComparer.Ordinal);
        _refinementTypes =
            new Dictionary<string, RefinementTypeNode>(StringComparer.Ordinal);
        _inferredRefinements =
            new Dictionary<AstNode, string>(ReferenceEqualityComparer.Instance);
        _lineDirectiveFile = string.IsNullOrEmpty(LineDirectiveFilePath)
            ? null
            : EscapeString(LineDirectiveFilePath);
    }

    private static HashSet<string> CollectQualifiedModuleFunctionNames(
        ModuleNode module)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in module.Functions)
        {
            var functionName = GetModuleFunctionLookupName(function.Name);
            if (!string.IsNullOrEmpty(module.Name))
                names.Add($"{module.Name}.{functionName}");

            var target = CrossModuleFunctionTarget.Create(module, function);
            if (target != null && !string.IsNullOrEmpty(target.NamespaceIdentity))
                names.Add($"{target.NamespaceIdentity}.{functionName}");
        }

        return names;
    }

    private static HashSet<FunctionNode> CollectFunctionsRequiringWiderVisibility(
        ModuleNode module,
        IReadOnlyDictionary<string, CrossModuleFunctionTarget> intraModuleTargets)
    {
        var result = new HashSet<FunctionNode>();
        foreach (var declaration in EnumerateModuleDeclarations(module))
        {
            var callerNamespace = declaration is FunctionNode caller
                ? CrossModuleFunctionTarget.Create(module, caller)?.NamespaceIdentity ?? ""
                : declaration.NamespaceIdentity ?? "";
            foreach (var descendant in DescendantsAndSelf(declaration))
            {
                var callTarget = descendant switch
                {
                    CallStatementNode call => call.Target,
                    CallExpressionNode call => call.Target,
                    _ => null
                };
                if (string.IsNullOrEmpty(callTarget))
                    continue;

                const string globalPrefix = "global::";
                if (callTarget.StartsWith(globalPrefix, StringComparison.Ordinal))
                    callTarget = callTarget[globalPrefix.Length..];
                if (!intraModuleTargets.TryGetValue(callTarget, out var target))
                    continue;

                var sharesModuleClass =
                    declaration is FunctionNode
                    && string.Equals(
                        callerNamespace,
                        target.NamespaceIdentity,
                        StringComparison.Ordinal);
                if (sharesModuleClass)
                    continue;

                var separator = callTarget.LastIndexOf('.');
                var functionName = separator < 0
                    ? callTarget
                    : callTarget[(separator + 1)..];
                foreach (var function in module.Functions)
                {
                    if (!string.Equals(
                            GetModuleFunctionLookupName(function.Name),
                            functionName,
                            StringComparison.Ordinal)
                        || CrossModuleFunctionTarget.Create(module, function) != target)
                    {
                        continue;
                    }

                    result.Add(function);
                }
            }
        }

        return result;
    }

    private static string GetModuleFunctionLookupName(string name)
    {
        var genericStart = name.LastIndexOf('<');
        return genericStart > 0 && name.EndsWith('>')
            ? name[..genericStart]
            : name;
    }

    public string Emit(ModuleNode module)
    {
        return Emit(module, null);
    }

    private static IEnumerable<StatementNode> TraverseStatements(
        IReadOnlyList<StatementNode> body) =>
        Analysis.RecursiveAstWalker.EnumerateStatements(body);

    private static bool ContainsOpaqueCSharp(IReadOnlyList<StatementNode> body) =>
        TraverseStatements(body).Any(statement => statement is RawCSharpNode);

    // Pre-order: the node, then each child followed by that child's descendants. The
    // pending children are an explicit stack of enumerators rather than one nested
    // iterator per level, which handed every descendant up through each ancestor's
    // iterator. The order and the lazy reading of each node's children are the same (#1738).
    private static IEnumerable<AstNode> DescendantsAndSelf(AstNode node)
    {
        yield return node;
        var pending = new Stack<IEnumerator<AstNode>>();
        pending.Push(Analysis.RecursiveAstWalker.GetAllChildren(node).GetEnumerator());
        try
        {
            while (pending.TryPeek(out var children))
            {
                if (!children.MoveNext())
                {
                    pending.Pop().Dispose();
                    continue;
                }
                var child = children.Current;
                yield return child;
                pending.Push(Analysis.RecursiveAstWalker.GetAllChildren(child).GetEnumerator());
            }
        }
        finally
        {
            while (pending.TryPop(out var children))
                children.Dispose();
        }
    }

    private static HashSet<string> CollectReservedCallableIdentifiers(
        IReadOnlyList<StatementNode> body,
        IReadOnlyList<ParameterNode> parameters,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<PostconditionEmission> postconditions)
    {
        var reserved = parameters
            .Select(parameter => SanitizeIdentifier(parameter.Name))
            .ToHashSet(StringComparer.Ordinal);
        reserved.UnionWith(typeParameters.Select(parameter =>
            SanitizeIdentifier(parameter.Name)));

        foreach (var node in body.SelectMany(DescendantsAndSelf))
        {
            AddReservedIdentifiers(reserved, node);
        }

        foreach (var node in postconditions
                     .SelectMany(postcondition =>
                         DescendantsAndSelf(
                             postcondition.Contract.Condition)))
        {
            AddReservedIdentifiers(reserved, node);
        }

        return reserved;
    }

    private static HashSet<string> CollectReservedModuleIdentifiers(ModuleNode module)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in DescendantsAndSelf(module))
        {
            AddReservedIdentifiers(reserved, node);
        }
        return reserved;
    }

    private static void AddReservedIdentifiers(
        HashSet<string> reserved,
        AstNode node)
    {
        switch (node)
        {
            case RawCSharpNode raw:
                AddRawCSharpIdentifiers(reserved, raw.CSharpCode);
                break;
            case RawCSharpExpressionNode raw:
                AddRawCSharpIdentifiers(reserved, raw.CSharpCode);
                break;
            case CSharpInteropBlockNode interop:
                AddRawCSharpIdentifiers(reserved, interop.CSharpCode);
                break;
        }

        var name = node switch
        {
            BindStatementNode bind => bind.Name,
            ForStatementNode loop => loop.VariableName,
            ForeachStatementNode loop => loop.VariableName,
            DictionaryForeachNode loop => loop.KeyName,
            UsingStatementNode usingStatement => usingStatement.VariableName,
            CatchClauseNode catchClause => catchClause.VariableName,
            FixedStatementNode fixedStatement => fixedStatement.PointerName,
            LabelStatementNode label => label.Label,
            LambdaParameterNode parameter => parameter.Name,
            ParameterNode parameter => parameter.Name,
            TypeParameterNode parameter => parameter.Name,
            QuantifierVariableNode variable => variable.Name,
            IsPatternNode pattern => pattern.VariableName,
            VariablePatternNode pattern => pattern.Name,
            VarPatternNode pattern => pattern.Name,
            TypePatternNode pattern => pattern.BindingName,
            ReferenceNode reference when !reference.Name.Contains('.') =>
                reference.Name,
            _ => null
        };
        if (!string.IsNullOrEmpty(name))
        {
            reserved.Add(SanitizeIdentifier(name));
        }

        if (node is ForeachStatementNode { IndexVariableName: { } indexName })
        {
            reserved.Add(SanitizeIdentifier(indexName));
        }
        else if (node is DictionaryForeachNode dictionaryLoop)
        {
            reserved.Add(SanitizeIdentifier(dictionaryLoop.ValueName));
        }
    }

    private static void AddRawCSharpIdentifiers(
        HashSet<string> reserved,
        string source)
    {
        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(source);

        while (pending.Count > 0)
        {
            var fragment = pending.Pop();
            if (string.IsNullOrEmpty(fragment) || !visited.Add(fragment))
                continue;

            var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree
                .ParseText(fragment)
                .GetRoot();
            foreach (var token in root.DescendantTokens())
            {
                if (token.RawKind
                    != (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken)
                {
                    continue;
                }

                var value = token.ValueText;
                if (Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(value)
                        != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
                    || Microsoft.CodeAnalysis.CSharp.SyntaxFacts
                        .GetContextualKeywordKind(value)
                        != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None)
                {
                    continue;
                }

                reserved.Add(SanitizeIdentifier(value));
            }

            foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
            {
                if (trivia.RawKind
                        is (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.DisabledTextTrivia
                        or (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.SkippedTokensTrivia)
                {
                    pending.Push(trivia.ToFullString());
                }
            }
        }
    }

    /// <summary>
    /// <see cref="ReserveUniqueIdentifier"/> over the module-wide set, without re-probing
    /// every earlier suffix. The set only grows during a module's emission, so a
    /// candidate once found taken stays taken: resuming at the suffix after the last one
    /// this base name reserved yields exactly the first free candidate a probe from the
    /// bare name would. A per-loop probe from the start made emission quadratic in the
    /// number of for loops in a module.
    /// </summary>
    private string ReserveGeneratedIdentifier(string baseName)
    {
        var suffix = _generatedIdentifierCursors.GetValueOrDefault(baseName);
        while (!_reservedGeneratedIdentifiers.Add(suffix == 0 ? baseName : $"{baseName}_{suffix}"))
            suffix++;
        _generatedIdentifierCursors[baseName] = suffix + 1;
        return suffix == 0 ? baseName : $"{baseName}_{suffix}";
    }

    private static string ReserveUniqueIdentifier(
        HashSet<string> reserved,
        string baseName)
    {
        var candidate = baseName;
        var suffix = 1;
        while (!reserved.Add(candidate))
        {
            candidate = $"{baseName}_{suffix++}";
        }
        return candidate;
    }

    private static bool PatternBindsName(
        PatternNode pattern,
        string name) =>
        DescendantsAndSelf(pattern).Any(node => node switch
        {
            VariablePatternNode variable =>
                variable.Name.Equals(name, StringComparison.Ordinal),
            VarPatternNode variable =>
                variable.Name.Equals(name, StringComparison.Ordinal),
            TypePatternNode { BindingName: { } bindingName } =>
                bindingName.Equals(name, StringComparison.Ordinal),
            _ => false
        });

    private bool ExpressionBindsPatternName(
        ExpressionNode expression,
        string name,
        bool whenTruth = true)
    {
        var outcomes = AnalyzeBindingOutcomes(expression, name);
        return outcomes.Any(outcome => outcome.Truth == whenTruth)
            && outcomes
                .Where(outcome => outcome.Truth == whenTruth)
                .All(outcome => outcome.Bound);
    }

    private IReadOnlySet<(bool Truth, bool Bound)> AnalyzeBindingOutcomes(
        ExpressionNode expression,
        string name)
    {
        if (expression is BinaryOperationNode comparison
            && TryUnwrapPatternComparison(comparison, out var patternOperand, out var negated))
        {
            return AnalyzeBindingOutcomes(patternOperand, name)
                .Select(outcome => (negated ? !outcome.Truth : outcome.Truth, outcome.Bound))
                .ToHashSet();
        }
        if (expression is IsPatternNode pattern)
        {
            return pattern.VariableName?.Equals(
                    name,
                    StringComparison.Ordinal) == true
                ? new HashSet<(bool, bool)> { (true, true), (false, false) }
                : UnknownBindingOutcomes();
        }
        if (expression is BoolLiteralNode boolean)
        {
            return new HashSet<(bool, bool)> { (boolean.Value, false) };
        }
        if (expression is UnaryOperationNode
            {
                Operator: UnaryOperator.Not
            } unary)
        {
            return AnalyzeBindingOutcomes(unary.Operand, name)
                .Select(outcome => (!outcome.Truth, outcome.Bound))
                .ToHashSet();
        }
        if (expression is BinaryOperationNode binary
            && binary.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            return CombineBindingOutcomes(
                AnalyzeBindingOutcomes(binary.Left, name),
                AnalyzeBindingOutcomes(binary.Right, name),
                binary.Operator == BinaryOperator.And);
        }
        if (expression is ImplicationExpressionNode implication)
        {
            var negatedAntecedent = AnalyzeBindingOutcomes(
                    implication.Antecedent,
                    name)
                .Select(outcome => (!outcome.Truth, outcome.Bound))
                .ToHashSet();
            return CombineBindingOutcomes(
                negatedAntecedent,
                AnalyzeBindingOutcomes(implication.Consequent, name),
                isAnd: false);
        }
        if (expression is ConditionalExpressionNode conditional)
        {
            var outcomes = new HashSet<(bool, bool)>();
            foreach (var condition in AnalyzeBindingOutcomes(
                         conditional.Condition,
                         name))
            {
                var branch = condition.Truth
                    ? conditional.WhenTrue
                    : conditional.WhenFalse;
                foreach (var branchOutcome in AnalyzeBindingOutcomes(
                             branch,
                             name))
                {
                    outcomes.Add((
                        branchOutcome.Truth,
                        condition.Bound || branchOutcome.Bound));
                }
            }
            return outcomes;
        }
        return UnknownBindingOutcomes();
    }

    private static IReadOnlySet<(bool Truth, bool Bound)> CombineBindingOutcomes(
        IReadOnlySet<(bool Truth, bool Bound)> leftOutcomes,
        IReadOnlySet<(bool Truth, bool Bound)> rightOutcomes,
        bool isAnd)
    {
        var outcomes = new HashSet<(bool, bool)>();
        foreach (var left in leftOutcomes)
        {
            var shortCircuits = isAnd ? !left.Truth : left.Truth;
            if (shortCircuits)
            {
                outcomes.Add((left.Truth, left.Bound));
                continue;
            }
            foreach (var right in rightOutcomes)
            {
                outcomes.Add((
                    right.Truth,
                    left.Bound || right.Bound));
            }
        }
        return outcomes;
    }

    private static IReadOnlySet<(bool Truth, bool Bound)>
        UnknownBindingOutcomes() =>
        new HashSet<(bool, bool)> { (true, false), (false, false) };

    private void ReportUnsupportedPostconditionLowering(
        string declarationName,
        Parsing.TextSpan span,
        string reason,
        string diagnosticCode)
    {
        var message =
            $"Postconditions on '{declarationName}' are unsupported: {reason}";
        if (_diagnostics is null)
        {
            throw new InvalidOperationException(message);
        }

        _diagnostics.Add(new Diagnostics.Diagnostic(
            diagnosticCode,
            message,
            span,
            Diagnostics.DiagnosticSeverity.Error));
    }

    private CallableReturnShape GetCallableReturnShape(
        string returnType,
        bool isAsync,
        bool isIterator,
        IEnumerable<string>? typeParameterNames = null)
    {
        var mappedType = MapTypeName(returnType);
        if (isIterator)
        {
            RequireNamespace("System.Collections.Generic");
            return new CallableReturnShape(
                WrapInIEnumerable(mappedType),
                mappedType.Equals("void", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : mappedType);
        }

        if (!isAsync)
        {
            return new CallableReturnShape(
                mappedType,
                mappedType.Equals("void", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : mappedType);
        }

        RequireNamespace("System.Threading.Tasks");
        var classParameters = _moduleClasses.SelectMany(DescendantsAndSelf).OfType<ClassDefinitionNode>()
            .Where(cls => cls.Name == _currentClassName)
            .SelectMany(cls => Analysis.ReturnShape.GetCallableTypeParameters(cls, _asyncTypeModule)
                .Select(parameter => parameter.Name));
        var parameterNames = (typeParameterNames ?? []).Concat(classParameters).ToHashSet(StringComparer.Ordinal);
        var shape = Analysis.ReturnShape.GetAsyncReturnTypes(returnType, isAsync, _asyncTypeModule, parameterNames);
        if (shape.CallableType == returnType)
        {
            return new CallableReturnShape(mappedType,
                shape.BodyType == "void" ? null : MapTypeName(shape.BodyType));
        }

        var callableType = mappedType.Equals("void", StringComparison.OrdinalIgnoreCase)
            ? "global::System.Threading.Tasks.Task"
            : $"global::System.Threading.Tasks.Task<{mappedType}>";
        // Keep the conventional spelling unless a source declaration/alias would capture it.
        if (Parsing.AttributeHelper.ResolveAsyncCarrierName("Task", _asyncTypeModule)
            == "System.Threading.Tasks.Task" && !parameterNames.Contains("Task"))
            callableType = callableType.Replace("global::System.Threading.Tasks.Task", "Task", StringComparison.Ordinal);
        return new CallableReturnShape(callableType,
            mappedType.Equals("void", StringComparison.OrdinalIgnoreCase) ? null : mappedType);
    }

    private void EmitCallableBody(
        IReadOnlyList<StatementNode> body,
        IReadOnlyList<ParameterNode> parameters,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<PostconditionEmission> postconditions,
        string declarationName,
        Parsing.TextSpan declarationSpan,
        CallableReturnShape returnShape,
        string returnRefinementType,
        bool isIterator)
    {
        var previousReturnValueType = _currentReturnValueType;
        _currentReturnValueType = returnShape.ValueType;
        // 0.25 F3 (#847): names never qualified to a module function: this body's
        // local functions and, in a local body, every enclosing name (C# resolves
        // or rejects it, CS8421).
        var previousBareCallNames = _bareCallNames;
        var previousEnclosingNames = _enclosingCallableNames;
        _bareCallNames = new HashSet<string>(_localFunctionEnclosingNames ?? [], StringComparer.Ordinal);
        _localFunctionEnclosingNames = null;
        var locals = body.OfType<LocalFunctionStatementNode>().ToArray();
        _bareCallNames.UnionWith(locals.Select(local => local.Function.Name));
        _enclosingCallableNames = locals.Length == 0
            ? []
            : parameters.Select(parameter => parameter.Name)
                .Concat(body.SelectMany(DeclaredNames))
                .ToHashSet(StringComparer.Ordinal);
        try
        {
            EmitCallableBodyCore(body, parameters, typeParameters, postconditions,
                declarationName, declarationSpan, returnShape, returnRefinementType, isIterator);
        }
        finally
        {
            _currentReturnValueType = previousReturnValueType;
            _bareCallNames = previousBareCallNames;
            _enclosingCallableNames = previousEnclosingNames;
        }
    }

    private void EmitCallableBodyCore(
        IReadOnlyList<StatementNode> body,
        IReadOnlyList<ParameterNode> parameters,
        IReadOnlyList<TypeParameterNode> typeParameters,
        IReadOnlyList<PostconditionEmission> postconditions,
        string declarationName,
        Parsing.TextSpan declarationSpan,
        CallableReturnShape returnShape,
        string returnRefinementType,
        bool isIterator)
    {
        var emitsPostconditions =
            postconditions.Count > 0
            && _contractMode != EmitContractMode.Off;
        if (emitsPostconditions && isIterator)
        {
            ReportUnsupportedPostconditionLowering(
                declarationName,
                declarationSpan,
                "iterator postcondition semantics are not defined; remove the postcondition or the yield statements",
                Diagnostics.DiagnosticCode.IteratorPostconditionUnsupported);
            foreach (var statement in body)
            {
                EmitStatement(statement, _emissionContext);
            }
            return;
        }

        if (emitsPostconditions && ContainsOpaqueCSharp(body))
        {
            ReportUnsupportedPostconditionLowering(
                declarationName,
                declarationSpan,
                "its body contains raw C# whose returns cannot be identified structurally",
                Diagnostics.DiagnosticCode.PostconditionCheckNotLowered);
            foreach (var statement in body)
            {
                EmitStatement(statement, _emissionContext);
            }
            return;
        }

        var hasReturnRefinement =
            _refinementTypes.ContainsKey(returnRefinementType);
        if (!emitsPostconditions)
        {
            if (!hasReturnRefinement || isIterator)
            {
                foreach (var statement in body)
                {
                    EmitStatement(statement, _emissionContext);
                }
                return;
            }
        }

        var loweringIndex = _returnLoweringCounter++;
        var reservedIdentifiers =
            CollectReservedCallableIdentifiers(
                body,
                parameters,
                typeParameters,
                postconditions);
        var exitLabel = ReserveUniqueIdentifier(
            reservedIdentifiers,
            $"__calorPostconditionExit{loweringIndex}");
        var resultIdentifier = returnShape.HasValue
            ? ReserveUniqueIdentifier(
                reservedIdentifiers,
                $"__calorPostconditionResult{loweringIndex}")
            : null;
        if (resultIdentifier != null)
        {
            AppendLine($"{returnShape.ValueType} {resultIdentifier};");
        }

        var previousLowering = _currentReturnLowering;
        _currentReturnLowering = new ReturnLoweringContext(
            exitLabel,
            resultIdentifier);
        try
        {
            foreach (var statement in body)
            {
                EmitStatement(statement, _emissionContext);
            }
        }
        finally
        {
            _currentReturnLowering = previousLowering;
        }

        AppendLine($"{exitLabel}:");
        EmitPostconditionChecks(postconditions, resultIdentifier);
        if (resultIdentifier != null)
        {
            EmitReturnRefinementGuard(
                returnRefinementType,
                resultIdentifier);
            AppendLine($"return {resultIdentifier};");
        }
        else
        {
            AppendLine("return;");
        }
    }

    private void EmitPostconditionChecks(
        IReadOnlyList<PostconditionEmission> postconditions,
        string? resultIdentifier)
    {
        var previousResultIdentifier = _postconditionResultIdentifier;
        var previousPostconditionIndex = _currentPostconditionIndex;
        _postconditionResultIdentifier = resultIdentifier;
        _currentPostconditionIndex = 0;
        try
        {
            foreach (var postcondition in postconditions)
            {
                if (postcondition.InheritedFrom != null)
                {
                    AppendLine(
                        $"// Inherited from {postcondition.InheritedFrom}");
                }

                var check = Visit(postcondition.Contract);
                if (!string.IsNullOrEmpty(check))
                {
                    AppendLine(check);
                }
            }
        }
        finally
        {
            _postconditionResultIdentifier = previousResultIdentifier;
            _currentPostconditionIndex = previousPostconditionIndex;
        }
    }

    /// <summary>
    /// A <c>ref</c>/<c>out</c> argument lets the callee write the variable through an alias that
    /// no refinement guard sees, so <c>int.TryParse(s, out x)</c> could leave a Nat-typed
    /// <c>x</c> negative. Passing a refined variable that way is rejected (Calor1104); the
    /// program can pass a base-typed temporary and assign it back with a guarded §ASSIGN.
    /// </summary>
    private void ReportRefinedVariableByReference(ExpressionNode argument, string modifier)
    {
        var trimmed = modifier.Trim();
        if (!(trimmed.StartsWith("ref", StringComparison.Ordinal)
                || trimmed.StartsWith("out", StringComparison.Ordinal))
            || trimmed.StartsWith("ref readonly", StringComparison.Ordinal)
            || argument is not ReferenceNode reference
            || !TryGetRefinementConstraint(reference.Name, out var constraint))
        {
            return;
        }

        var message =
            $"'{reference.Name}' has {constraint.Description} and is passed as a '{trimmed}' argument. "
            + "The callee's write cannot be checked against the refinement. Pass a base-typed "
            + "temporary and assign it back; that assignment is guarded.";
        if (_diagnostics is null)
            throw new InvalidOperationException(message);
        _diagnostics.Add(new Diagnostics.Diagnostic(
            Diagnostics.DiagnosticCode.RefinedVariableByReference,
            message,
            argument.Span,
            Diagnostics.DiagnosticSeverity.Error));
    }

    private void ReportConstructorRefinementInitializerNotLowered(ConstructorNode node)
    {
        const string message =
            "A constructor has refinement entry guards and an explicit zero-argument initializer. C# executes the initializer before the constructor body and provides no initializer argument in which to enforce those guards. Add an initializer argument that can carry validation, remove the explicit initializer, or remove the parameter refinement.";
        if (_diagnostics is null)
        {
            throw new InvalidOperationException(
                $"Constructor '{node.Id}' cannot be emitted safely. {message}");
        }

        _diagnostics.Add(new Diagnostics.Diagnostic(
            Diagnostics.DiagnosticCode.ConstructorRefinementInitializerNotLowered,
            $"Constructor '{node.Id}' cannot be emitted safely. {message}",
            node.Initializer?.Span ?? node.Span,
            Diagnostics.DiagnosticSeverity.Error));
    }

    private void EmitStatement(
        StatementNode statement,
        EmissionContext context,
        bool skipEmptyLine = false)
    {
        var previousContext = _emissionContext;
        _emissionContext = context;
        _statementDepth++;
        try
        {
            var mapped = TryBeginLineMapping(statement);
            var isMutableRebind = statement is BindStatementNode bindStatement
                && bindStatement.IsMutable
                && IsVarDeclaredInScope(SanitizeIdentifier(bindStatement.Name));
            var code = statement.Accept(this);
            if (!skipEmptyLine || !string.IsNullOrEmpty(code))
            {
                AppendLine(code);
                if (statement is BindStatementNode bind
                    && !isMutableRebind
                    && TryGetRefinementConstraint(bind.Name, out var bindConstraint))
                {
                    if (ShouldEmitObligationGuard(
                        Verification.Obligations.ObligationKind.Subtype,
                        bind.Span,
                        bind.Name,
                        [bindConstraint]))
                    {
                        EmitRefinementValueGuard(
                            bindConstraint,
                            SanitizeIdentifier(bind.Name));
                    }
                }
            }
            EndLineMapping(mapped);
        }
        finally
        {
            _statementDepth--;
            _emissionContext = previousContext;
        }
    }

    /// <summary>
    /// Writes a <c>#line</c> directive mapping the next output line to the
    /// node's source location. Returns true if a directive was written (caller
    /// must then close the region with <see cref="EndLineMapping"/>).
    /// </summary>
    private bool TryBeginLineMapping(AstNode node)
    {
        if (_lineDirectiveFile == null || node.Span.Line <= 0)
        {
            return false;
        }

        AppendLine($"#line {node.Span.Line} \"{_lineDirectiveFile}\"");
        return true;
    }

    private void EndLineMapping(bool mapped)
    {
        if (mapped)
        {
            AppendLine("#line default");
        }
    }

    private void AppendLine(string line = "")
    {
        if (string.IsNullOrEmpty(line))
        {
            _emissionContext.Writer.AppendLine();
        }
        else
        {
            _emissionContext.Writer.Append(
                new string(' ', _emissionContext.IndentLevel * 4));
            _emissionContext.Writer.AppendLine(line);
        }
    }

    private void Indent() => _emissionContext.IndentLevel++;
    private void Dedent() => _emissionContext.IndentLevel--;

    public string Visit(ModuleNode node)
    {
        // Annotated projections support semantic analysis; only final output needs a lowering.
        if (AnnotateSource is null && !SupportsUnions
            && node.Items.OfType<UnionTypeDefinitionNode>().FirstOrDefault() is { } union)
            return Visit(union);

        _overflowContext = node.ShouldCheckIntegerOverflow() ? "checked" : "unchecked";
        var compilationUnitInterop =
            GetWholeCompilationUnitInterop(node);
        if (compilationUnitInterop != null)
        {
            var code = compilationUnitInterop.CSharpCode;
            _emissionContext.Writer.Append(AnnotateSource is { } annotate
                ? annotate(compilationUnitInterop, "\n" + code + "\n")
                : PreservedSourceNullableContext.Restore(
                    code, ProjectNullableContext, PreservedSourcePath));
            return _emissionContext.Writer.ToString();
        }

        AppendModulePreambleDirectivesInSourceOrder(node);

        AppendLine("// <auto-generated>");
        AppendLine("// This code was generated by the Calor compiler.");
        AppendLine("// Do not modify this file directly.");
        AppendLine("// </auto-generated>");
        // #1894: a module is a file label, not a CLR declaration, so its documentation is
        // kept as ordinary comments; declarations get XML documentation (EmitDocComment).
        foreach (var line in (node.DocComment ?? "").Replace("\r", "").Split('\n'))
            if (!string.IsNullOrWhiteSpace(line))
                AppendLine("// " + line.Trim());
        AppendLine();
        if (!ContainsPreservedNullableDirective(node))
        {
            if (node.HasObliviousNullability())
            {
                AppendLine("#nullable disable annotations");
                AppendLine("#nullable enable warnings");
                // Explicit '?' still carries Annotated metadata in an oblivious module.
                // CS8669 only warns about that syntax in generated annotation-disabled code.
                AppendLine("#pragma warning disable CS8669");
            }
            else
                AppendLine("#nullable enable");
            AppendLine();
        }

        // Placeholder for using directives — replaced after body emission
        const string usingPlaceholder = "/* __CALOR_USINGS_PLACEHOLDER__ */";
        AppendLine(usingPlaceholder);
        AppendLine();

        // Register indexed type erasure mappings (name → base type)
        foreach (var itype in node.IndexedTypes)
        {
            _indexedTypeErasure[itype.Name] = itype.BaseTypeName;
            _indexedTypes[itype.Name] = itype;
        }
        foreach (var refinementType in node.RefinementTypes)
        {
            _refinementTypes[refinementType.Name] = refinementType;
        }
        // The annotated binding image must not re-enter the type checker that
        // requested it. Refinement guards do not select user-defined operators.
        _inferredRefinements = AnnotateSource is null
            ? TypeChecking.TypeChecker.InferUnannotatedRefinements(node)
            : new Dictionary<AstNode, string>(ReferenceEqualityComparer.Instance);

        var userUsings = node.Usings.ToList();
        foreach (var usingDirective in userUsings)
        {
            _ = Visit(usingDirective);
        }
        foreach (var block in node.TypePreprocessorBlocks)
        {
            RegisterConditionalUsingDependencies(block);
        }
        var sourceOrderedUsingBlock = new StringBuilder();
        var sourceUsingKeys = new HashSet<UsingDirectiveKey>();
        AppendSourceOrderedCompilationUnitPreamble(
            sourceOrderedUsingBlock,
            node,
            sourceUsingKeys);
        var sourceImportCoverage =
            CollectSourceImportCoverage(node);

        // Emit module-level extended metadata as file-level comments
        if (node.Context != null)
        {
            var contextComment = Visit(node.Context);
            foreach (var line in contextComment.Split('\n'))
            {
                AppendLine(line);
            }
            AppendLine();
        }
        foreach (var decision in node.Decisions)
        {
            var decisionComment = Visit(decision);
            foreach (var line in decisionComment.Split('\n'))
            {
                AppendLine(line);
            }
            AppendLine();
        }

        foreach (var attribute in node.Items.OfType<CalorAttributeNode>())
            AppendLine(Visit(attribute));
        EmitCompilationUnitInteropInSourceOrder(node);
        if (HasExplicitNamespaceTopology(node))
            EmitExplicitNamespaceTopology(node, userUsings);
        else
            EmitLegacyModuleNamespace(node);

        // Replace the placeholder from the structural dependency registry.
        // No emitted-text scanning is permitted here: dependencies are registered
        // by AST visitors and MapTypeName.
        var output = _emissionContext.Writer.ToString();
        var usingBlock = new StringBuilder(
            sourceOrderedUsingBlock.ToString());
        var emittedUsings = new HashSet<UsingDirectiveKey>(
            sourceUsingKeys);

        foreach (var directive in userUsings.Where(
                     directive => directive.IsGlobal
                                  && directive.NamespaceScopeId == null))
            AppendUserUsing(directive);

        foreach (var ns in OrderRequiredNamespaces(_requiredNamespaces))
        {
            var directive = new UsingDirectiveNode(
                TextSpan.Empty,
                ns);
            AppendGeneratedUsing(directive);
        }

        foreach (var directive in userUsings.Where(
                     u => !u.IsGlobal && u.NamespaceScopeId == null))
            AppendUserUsing(directive);
        if (node.Items.Count == 0)
        {
            foreach (var block in node.TypePreprocessorBlocks)
            {
                AppendConditionalUsings(
                    usingBlock,
                    block,
                    globalOnly: true,
                    namespaceScopeId: null);
                AppendConditionalUsings(
                    usingBlock,
                    block,
                    globalOnly: false,
                    namespaceScopeId: null);
            }
        }

        void AppendUserUsing(UsingDirectiveNode directive)
        {
            var key = GetUsingDirectiveKey(directive);
            if (emittedUsings.Add(key))
                usingBlock.AppendLine(Visit(directive));
        }

        void AppendGeneratedUsing(UsingDirectiveNode directive)
        {
            var importedNamespace =
                NormalizeImportedNamespace(directive.Namespace);
            if (sourceImportCoverage.Unconditional.Contains(
                    importedNamespace))
            {
                return;
            }
            var key = GetUsingDirectiveKey(directive);
            if (!emittedUsings.Add(key))
                return;
            if (sourceImportCoverage.Conditional.TryGetValue(
                    importedNamespace,
                    out var conditions)
                && conditions.Count > 0)
            {
                var covered = string.Join(
                    " || ",
                    conditions.Select(condition => $"({condition})"));
                usingBlock.AppendLine($"#if !({covered})");
                usingBlock.AppendLine(Visit(directive));
                usingBlock.AppendLine("#endif");
            }
            else
            {
                usingBlock.AppendLine(Visit(directive));
            }
        }

        return output.Replace(usingPlaceholder + Environment.NewLine, usingBlock.ToString())
                     .Replace(usingPlaceholder + "\n", usingBlock.ToString())
                     .Replace(usingPlaceholder, usingBlock.ToString());
    }

    private void AppendModulePreambleDirectivesInSourceOrder(ModuleNode node)
    {
        var items = (node.Items.Count > 0
            ? node.Items.AsEnumerable()
            : node.InteropBlocks.Cast<AstNode>()
                .Concat(node.TypePreprocessorBlocks)
                .OrderBy(item => item.Span.Start))
            .ToList();
        var firstTokenPosition = FindFirstModuleTokenPosition(items);
        foreach (var item in items)
        {
            switch (item)
            {
                case CSharpInteropBlockNode interop
                    when interop.NamespaceScopeId == null
                         && interop.Span.Start < firstTokenPosition
                         && IsCompilerDirective(interop.CSharpCode):
                    AppendRawCSharp(interop.CSharpCode);
                    _preambleDirectiveStarts.Add(interop.Span.Start);
                    break;
                case CompilerDirectiveNode directive
                    when directive.NamespaceScopeId == null
                         && directive.Span.Start < firstTokenPosition:
                    AppendRawCSharp(directive.Code);
                    _preambleDirectiveStarts.Add(directive.Span.Start);
                    break;
                case TypePreprocessorBlockNode block
                    when block.NamespaceScopeId == null:
                    AppendConditionalPreambleDirectives(
                        block,
                        firstTokenPosition);
                    break;
            }
        }
    }

    private static int FindFirstModuleTokenPosition(
        IEnumerable<AstNode> items)
    {
        var positions = items
            .Select(FindFirstTokenPosition)
            .Where(position => position != int.MaxValue)
            .ToList();
        return positions.Count == 0 ? int.MaxValue : positions.Min();
    }

    private static int FindFirstTokenPosition(AstNode item)
        => item switch
        {
            CSharpInteropBlockNode interop
                when IsCompilerDirective(interop.CSharpCode) => int.MaxValue,
            CompilerDirectiveNode => int.MaxValue,
            TypePreprocessorBlockNode block => FindFirstModuleTokenPosition(
                block.Items.Concat(
                    block.ElseBranch == null
                        ? []
                        : [block.ElseBranch])),
            _ => item.Span.Start
        };

    private void EmitSourceOrderedModuleItem(AstNode item)
    {
        switch (item)
        {
            case UnionTypeDefinitionNode union:
                Visit(union);
                AppendLine();
                break;
            case UsingDirectiveNode directive:
                if (!_compilationUnitUsings.Contains(directive))
                {
                    throw new InvalidOperationException(
                        "A source using directive appears after compilation-unit declarations; preserve the compilation unit verbatim.");
                }
                break;
            case CalorAttributeNode:
            case FunctionNode:
            case RefinementTypeNode:
            case IndexedTypeNode:
                break;
            case InterfaceDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case ClassDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case EnumDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case EnumExtensionNode node:
                Visit(node);
                AppendLine();
                break;
            case DelegateDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case CSharpInteropBlockNode node:
                if (!_preambleDirectiveStarts.Contains(node.Span.Start)
                    && !_compilationUnitInteropStarts.Contains(node.Span.Start))
                {
                    Visit(node);
                    AppendLine();
                }
                break;
            case CompilerDirectiveNode node:
                if (!_preambleDirectiveStarts.Contains(node.Span.Start)
                    && !_compilationUnitDirectiveStarts.Contains(
                        node.Span.Start))
                    Visit(node);
                break;
            case TypePreprocessorBlockNode node when ContainsConditionalTypes(node):
                Visit(node);
                AppendLine();
                break;
            case TypePreprocessorBlockNode:
                break;
            default:
                throw new InvalidOperationException(
                    $"Unsupported source-ordered module item: {item.GetType().Name}");
        }
    }

    private static bool IsSymbolDirective(string code)
    {
        var trimmed = code.TrimStart();
        return trimmed.StartsWith("#define ", StringComparison.Ordinal)
            || trimmed.StartsWith("#undef ", StringComparison.Ordinal);
    }

    private static bool IsCompilerDirective(string code)
    {
        var trimmed = code.TrimStart();
        return trimmed.StartsWith("#", StringComparison.Ordinal);
    }

    private static bool HasExplicitNamespaceTopology(ModuleNode node)
        => node.NamespaceScopes.Count > 0
           || node.Usings.Any(item => item.NamespaceScopeId != null)
           || EnumerateModuleDeclarations(node).Any(item =>
               item.NamespaceScopeId != null
               && !(item.NamespaceScopeId == ""
                    && !string.IsNullOrEmpty(item.NamespaceIdentity)));

    private void EmitLegacyModuleNamespace(ModuleNode node)
    {
        var isGlobalNamespace = node.Name == "_global" || string.IsNullOrEmpty(node.Name);
        var namespaceName = isGlobalNamespace ? "" : SanitizeNamespace(node.Name);
        _currentNamespace = namespaceName;
        var emitNamespaceWrapper = !isGlobalNamespace
                                   && HasGeneratedNamespaceBody(node);

        if (emitNamespaceWrapper)
        {
            AppendLine($"namespace {namespaceName}");
            AppendLine("{");
            Indent();
        }

        EmitModuleDiagnostics(node);
        EmitScopedDeclarations(node, scopeId: null, namespaceName);

        if (emitNamespaceWrapper)
        {
            Dedent();
            AppendLine("}");
        }
    }

    private bool HasGeneratedNamespaceBody(ModuleNode node)
        => node.Interfaces.Count > 0
           || node.Classes.Count > 0
           || node.Enums.Count > 0
           || node.EnumExtensions.Count > 0
           || node.Delegates.Count > 0
           || node.Functions.Count > 0
           || node.InteropBlocks.Any(interop =>
               !_compilationUnitInteropStarts.Contains(interop.Span.Start))
           || node.TypePreprocessorBlocks.Any(ContainsConditionalTypes);

    private void EmitExplicitNamespaceTopology(
        ModuleNode node,
        IReadOnlyList<UsingDirectiveNode> userUsings)
    {
        _currentNamespace = "";
        EmitModuleDiagnostics(node);

        var hasGlobalScopedDeclarations =
            EnumerateModuleDeclarations(node).Any(item => item.NamespaceScopeId == "");
        if (hasGlobalScopedDeclarations)
            EmitScopedDeclarations(node, "", "");

        var emittedScopeIds = new HashSet<string>(StringComparer.Ordinal);
        var roots = node.NamespaceScopes
            .Where(scope => scope.ParentScopeId == null)
            .ToList();
        var canUseFileScopedNamespace =
            roots.Count == 1
            && roots[0].IsFileScoped
            && !roots[0].IsGlobal
            && !EnumerateModuleDeclarations(node).Any(item => item.NamespaceScopeId == "")
            && !node.NamespaceScopes.Any(scope => scope.ParentScopeId == roots[0].Id);

        foreach (var root in roots)
        {
            EmitNamespaceScope(
                node,
                userUsings,
                root,
                emittedScopeIds,
                useFileScopedSyntax: canUseFileScopedNamespace);
        }
        foreach (var directive in node.Items
                     .OfType<CompilerDirectiveNode>()
                     .Where(item =>
                         !hasGlobalScopedDeclarations
                         && item.NamespaceScopeId == null))
        {
            if (!_preambleDirectiveStarts.Contains(directive.Span.Start)
                && !_compilationUnitDirectiveStarts.Contains(
                    directive.Span.Start))
            {
                Visit(directive);
            }
        }

        var orphanScopeIds = EnumerateModuleDeclarations(node)
            .Select(item => item.NamespaceScopeId)
            .Concat(userUsings.Select(item => item.NamespaceScopeId))
            .Where(scopeId => !string.IsNullOrEmpty(scopeId) && !emittedScopeIds.Contains(scopeId))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var scopeId in orphanScopeIds)
        {
            var namespaceIdentity = EnumerateModuleDeclarations(node)
                .FirstOrDefault(item => item.NamespaceScopeId == scopeId)
                ?.NamespaceIdentity
                ?? userUsings.FirstOrDefault(item => item.NamespaceScopeId == scopeId)
                    ?.NamespaceIdentity;
            if (namespaceIdentity == null)
            {
                ReportMalformedNamespaceTopology(
                    EnumerateModuleDeclarations(node)
                        .FirstOrDefault(item => item.NamespaceScopeId == scopeId)
                    ?? userUsings.FirstOrDefault(item =>
                        item.NamespaceScopeId == scopeId),
                    $"Namespace scope '{scopeId}' has no scope declaration or namespace identity; " +
                    "its declarations were preserved in the global namespace.");
                namespaceIdentity = "";
            }
            EmitSyntheticNamespaceScope(
                node,
                userUsings,
                scopeId!,
                namespaceIdentity);
            emittedScopeIds.Add(scopeId!);
        }

        var unscopedDeclarations = EnumerateEmittableModuleDeclarations(node)
            .Where(item => item.NamespaceScopeId == null)
            .ToList();
        foreach (var namespaceGroup in unscopedDeclarations
                     .Where(item => !string.IsNullOrEmpty(item.NamespaceIdentity))
                     .GroupBy(item => item.NamespaceIdentity!, StringComparer.Ordinal))
        {
            EmitUnscopedNamespaceFallback(node, namespaceGroup.Key);
        }

        var unresolvedDeclarations = unscopedDeclarations
            .Where(item => item.NamespaceIdentity == null)
            .ToList();
        foreach (var declaration in unresolvedDeclarations)
        {
            ReportMalformedNamespaceTopology(
                declaration,
                "Explicit namespace topology contains declarations with neither a namespace scope " +
                "nor an explicit namespace identity; the declaration was preserved in the global namespace: " +
                (declaration.FullyQualifiedSymbolIdentity
                 ?? declaration.GetType().Name));
        }

        if (unresolvedDeclarations.Count > 0
            || unscopedDeclarations.Any(item => item.NamespaceIdentity == ""))
        {
            EmitUnscopedNamespaceFallback(
                node,
                "",
                includeMissingNamespaceIdentity: true);
        }
    }

    private void EmitNamespaceScope(
        ModuleNode node,
        IReadOnlyList<UsingDirectiveNode> userUsings,
        NamespaceScopeInfo scope,
        HashSet<string> emittedScopeIds,
        bool useFileScopedSyntax)
    {
        emittedScopeIds.Add(scope.Id);
        var previousNamespace = _currentNamespace;
        _currentNamespace = scope.IsGlobal ? "" : SanitizeNamespace(scope.FullName);

        if (scope.IsGlobal)
        {
            EmitNamespaceScopedUsings(node, userUsings, scope.Id);
            EmitScopedDeclarations(node, scope.Id, "");
            foreach (var child in node.NamespaceScopes.Where(
                         candidate => candidate.ParentScopeId == scope.Id))
            {
                EmitNamespaceScope(
                    node,
                    userUsings,
                    child,
                    emittedScopeIds,
                    useFileScopedSyntax: false);
            }
        }
        else if (useFileScopedSyntax)
        {
            AppendLine($"namespace {_currentNamespace};");
            AppendLine();
            EmitNamespaceScopedUsings(node, userUsings, scope.Id);
            EmitScopedDeclarations(node, scope.Id, scope.FullName);
        }
        else
        {
            var declaredName = SanitizeNamespace(scope.Name);
            AppendLine($"namespace {declaredName}");
            AppendLine("{");
            Indent();
            EmitNamespaceScopedUsings(node, userUsings, scope.Id);
            EmitScopedDeclarations(node, scope.Id, scope.FullName);
            foreach (var child in node.NamespaceScopes.Where(
                         candidate => candidate.ParentScopeId == scope.Id))
            {
                EmitNamespaceScope(
                    node,
                    userUsings,
                    child,
                    emittedScopeIds,
                    useFileScopedSyntax: false);
            }
            Dedent();
            AppendLine("}");
            AppendLine();
        }

        _currentNamespace = previousNamespace;
    }

    private void EmitUnscopedNamespaceFallback(
        ModuleNode node,
        string namespaceIdentity,
        bool includeMissingNamespaceIdentity = false)
    {
        var previousNamespace = _currentNamespace;
        _currentNamespace = string.IsNullOrEmpty(namespaceIdentity)
            ? ""
            : SanitizeNamespace(namespaceIdentity);
        if (string.IsNullOrEmpty(namespaceIdentity))
        {
            EmitScopedDeclarations(
                node,
                scopeId: null,
                namespaceIdentity,
                explicitUnscopedFallback: true,
                includeMissingNamespaceIdentity);
        }
        else
        {
            AppendLine($"namespace {_currentNamespace}");
            AppendLine("{");
            Indent();
            EmitScopedDeclarations(
                node,
                scopeId: null,
                namespaceIdentity,
                explicitUnscopedFallback: true,
                includeMissingNamespaceIdentity);
            Dedent();
            AppendLine("}");
            AppendLine();
        }
        _currentNamespace = previousNamespace;
    }

    private void EmitSyntheticNamespaceScope(
        ModuleNode node,
        IReadOnlyList<UsingDirectiveNode> userUsings,
        string scopeId,
        string namespaceIdentity)
    {
        var previousNamespace = _currentNamespace;
        _currentNamespace = string.IsNullOrEmpty(namespaceIdentity)
            ? ""
            : SanitizeNamespace(namespaceIdentity);
        if (string.IsNullOrEmpty(namespaceIdentity))
        {
            EmitNamespaceScopedUsings(node, userUsings, scopeId);
            EmitScopedDeclarations(node, scopeId, namespaceIdentity);
        }
        else
        {
            AppendLine($"namespace {_currentNamespace}");
            AppendLine("{");
            Indent();
            EmitNamespaceScopedUsings(node, userUsings, scopeId);
            EmitScopedDeclarations(node, scopeId, namespaceIdentity);
            Dedent();
            AppendLine("}");
            AppendLine();
        }
        _currentNamespace = previousNamespace;
    }

    private void EmitNamespaceScopedUsings(
        ModuleNode node,
        IReadOnlyList<UsingDirectiveNode> userUsings,
        string scopeId)
    {
        var emittedAny = false;
        foreach (var directive in userUsings.Where(
                     item => !item.IsGlobal && item.NamespaceScopeId == scopeId))
        {
            AppendLine(Visit(directive));
            emittedAny = true;
        }

        var conditional = new StringBuilder();
        foreach (var block in node.TypePreprocessorBlocks)
        {
            AppendConditionalUsings(
                conditional,
                block,
                globalOnly: false,
                namespaceScopeId: scopeId);
        }
        foreach (var line in conditional.ToString()
                     .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            AppendLine(line);
            emittedAny = true;
        }

        if (emittedAny)
            AppendLine();
    }

    private void EmitModuleDiagnostics(ModuleNode node)
    {
        foreach (var issue in node.Issues)
            AppendLine(Visit(issue));
        foreach (var assume in node.Assumptions)
            AppendLine(Visit(assume));
        foreach (var invariant in node.Invariants)
            AppendLine($"// INVARIANT: {Visit(invariant)}");
        if (node.Issues.Count > 0 || node.Assumptions.Count > 0 || node.Invariants.Count > 0)
            AppendLine();
    }

    private void EmitScopedDeclarations(
        ModuleNode node,
        string? scopeId,
        string namespaceIdentity,
        bool explicitUnscopedFallback = false,
        bool includeMissingNamespaceIdentity = false)
    {
        bool InScope(AstNode item) => explicitUnscopedFallback
            ? item.NamespaceScopeId == null
              && (string.Equals(
                      item.NamespaceIdentity,
                      namespaceIdentity,
                      StringComparison.Ordinal)
                  || includeMissingNamespaceIdentity
                  && item.NamespaceIdentity == null)
            : scopeId == null
              || item.NamespaceScopeId == scopeId
              || scopeId == ""
              && item.NamespaceScopeId == null
              && item is CompilerDirectiveNode;

        var previousModuleFunctionNames = _currentModuleFunctionNames;
        var functions = node.Functions.Where(InScope).ToList();
        _currentModuleFunctionNames = functions
            .Select(function => GetModuleFunctionLookupName(function.Name))
            .ToHashSet(StringComparer.Ordinal);

        if (node.Items.Count > 0)
        {
            foreach (var item in node.Items.Where(InScope))
            {
                if (item is UsingDirectiveNode)
                    continue;
                EmitSourceOrderedModuleItem(item);
            }
        }
        else
        {
            foreach (var iface in node.Interfaces.Where(InScope))
            {
                Visit(iface);
                AppendLine();
            }
            foreach (var enumDef in node.Enums.Where(InScope))
            {
                Visit(enumDef);
                AppendLine();
            }
            foreach (var enumExt in node.EnumExtensions.Where(InScope))
            {
                Visit(enumExt);
                AppendLine();
            }
            foreach (var del in node.Delegates.Where(InScope))
            {
                Visit(del);
                AppendLine();
            }
            foreach (var cls in node.Classes.Where(InScope))
            {
                Visit(cls);
                AppendLine();
            }
            foreach (var interop in node.InteropBlocks.Where(InScope))
            {
                if (!_preambleDirectiveStarts.Contains(interop.Span.Start)
                    && !_compilationUnitInteropStarts.Contains(
                        interop.Span.Start))
                {
                    Visit(interop);
                    AppendLine();
                }
            }
            foreach (var preprocessor in node.TypePreprocessorBlocks.Where(InScope))
            {
                if (ContainsConditionalTypes(preprocessor))
                {
                    Visit(preprocessor);
                    AppendLine();
                }
            }
        }

        if (functions.Count == 0)
        {
            _currentModuleFunctionNames = previousModuleFunctionNames;
            return;
        }

        var moduleClassName = string.IsNullOrEmpty(namespaceIdentity)
            ? "GlobalModule"
            : SanitizeIdentifier(namespaceIdentity.Split('.').Last()) + "Module";
        AppendLine($"public static partial class {moduleClassName}");
        AppendLine("{");
        Indent();
        foreach (var function in functions)
        {
            Visit(function);
            AppendLine();
        }
        Dedent();
        AppendLine("}");
        _currentModuleFunctionNames = previousModuleFunctionNames;
    }

    private void ReportMalformedNamespaceTopology(
        AstNode? declaration,
        string message)
    {
        EmissionDiagnostics.ReportError(
            declaration?.Span ?? TextSpan.Empty,
            Diagnostics.DiagnosticCode.MalformedNamespaceTopology,
            message);
    }

    private static IEnumerable<AstNode> EnumerateModuleDeclarations(ModuleNode node)
        => node.Interfaces.Cast<AstNode>()
            .Concat(node.Enums)
            .Concat(node.EnumExtensions)
            .Concat(node.Delegates)
            .Concat(node.Classes)
            .Concat(node.RefinementTypes)
            .Concat(node.IndexedTypes)
            .Concat(node.Functions)
            .Concat(node.InteropBlocks)
            .Concat(node.TypePreprocessorBlocks);

    private IEnumerable<AstNode> EnumerateEmittableModuleDeclarations(ModuleNode node)
        => node.Interfaces.Cast<AstNode>()
            .Concat(node.Enums)
            .Concat(node.EnumExtensions)
            .Concat(node.Delegates)
            .Concat(node.Classes)
            .Concat(node.Functions)
            .Concat(node.InteropBlocks)
            .Concat(node.TypePreprocessorBlocks.Where(ContainsConditionalTypes));

    public string Visit(UsingDirectiveNode node)
    {
        var globalPrefix = node.IsGlobal ? "global " : "";
        var target = node.IsStatic || node.Alias != null
            ? MapTypeName(node.Namespace)
            : node.Namespace.Contains("::", StringComparison.Ordinal)
                ? SanitizeTypeName(node.Namespace)
                : SanitizeNamespace(node.Namespace);
        if (node.IsStatic)
        {
            return $"{globalPrefix}using static {target};";
        }
        else if (node.Alias != null)
        {
            return $"{globalPrefix}using {SanitizeSingleIdentifier(node.Alias)} = {target};";
        }
        else
        {
            return $"{globalPrefix}using {target};";
        }
    }

    private void RegisterConditionalUsingDependencies(TypePreprocessorBlockNode block)
    {
        foreach (var item in block.Items)
        {
            if (item is UsingDirectiveNode directive)
                _ = Visit(directive);
            else if (item is TypePreprocessorBlockNode nested)
                RegisterConditionalUsingDependencies(nested);
        }
        if (block.ElseBranch != null)
            RegisterConditionalUsingDependencies(block.ElseBranch);
    }

    private void AppendSourceOrderedCompilationUnitPreamble(
        StringBuilder builder,
        ModuleNode module,
        HashSet<UsingDirectiveKey> emittedUsings)
    {
        var items = module.Items.Count > 0
            ? module.Items
            : module.Usings.Cast<AstNode>()
                .OrderBy(item => item.Span.Start)
                .ToList();
        foreach (var item in items)
        {
            switch (item)
            {
                case UsingDirectiveNode directive
                    when directive.NamespaceScopeId == null:
                    builder.AppendLine(Visit(directive));
                    emittedUsings.Add(GetUsingDirectiveKey(directive));
                    _compilationUnitUsings.Add(directive);
                    break;
                case CompilerDirectiveNode directive
                    when directive.NamespaceScopeId == null:
                    AppendCompilationUnitDirective(builder, directive);
                    break;
                case CSharpInteropBlockNode interop
                    when interop.NamespaceScopeId == null
                         && IsCompilerDirective(interop.CSharpCode):
                    AppendCompilationUnitDirective(builder, interop);
                    break;
                case TypePreprocessorBlockNode block
                    when block.NamespaceScopeId == null:
                    AppendConditionalCompilationUnitPrefix(builder, block);
                    if (!ContainsOnlyCompilationUnitPrefix(block))
                        return;
                    break;
                default:
                    return;
            }
        }
    }

    private void AppendConditionalCompilationUnitPrefix(
        StringBuilder builder,
        TypePreprocessorBlockNode block)
    {
        if (!HasCompilationUnitPrefix(block))
            return;
        AppendBranch(block, isFirst: true);
        builder.AppendLine("#endif");

        void AppendBranch(TypePreprocessorBlockNode branch, bool isFirst)
        {
            builder.AppendLine(isFirst
                ? $"#if {branch.Condition}"
                : string.IsNullOrEmpty(branch.Condition)
                    ? "#else"
                    : $"#elif {branch.Condition}");
            foreach (var item in GetCompilationUnitPrefixItems(branch.Items))
            {
                switch (item)
                {
                    case UsingDirectiveNode directive
                        when directive.NamespaceScopeId == null:
                        builder.AppendLine(Visit(directive));
                        _compilationUnitUsings.Add(directive);
                        break;
                    case CompilerDirectiveNode directive
                        when directive.NamespaceScopeId == null:
                        AppendCompilationUnitDirective(builder, directive);
                        break;
                    case CSharpInteropBlockNode interop
                        when interop.NamespaceScopeId == null
                             && IsCompilerDirective(interop.CSharpCode):
                        AppendCompilationUnitDirective(builder, interop);
                        break;
                    case TypePreprocessorBlockNode nested
                        when nested.NamespaceScopeId == null:
                        AppendConditionalCompilationUnitPrefix(
                            builder,
                            nested);
                        break;
                }
            }
            if (branch.ElseBranch != null)
                AppendBranch(branch.ElseBranch, isFirst: false);
        }
    }

    private void AppendConditionalUsings(
        StringBuilder builder,
        TypePreprocessorBlockNode block,
        bool globalOnly,
        string? namespaceScopeId)
    {
        if (!ContainsConditionalUsing(block, globalOnly, namespaceScopeId))
            return;

        AppendBranch(block, isFirst: true);
        builder.AppendLine("#endif");

        void AppendBranch(TypePreprocessorBlockNode branch, bool isFirst)
        {
            builder.AppendLine(isFirst
                ? $"#if {branch.Condition}"
                : string.IsNullOrEmpty(branch.Condition)
                    ? "#else"
                    : $"#elif {branch.Condition}");
            var seen = new HashSet<UsingDirectiveKey>();
            foreach (var item in branch.Items)
            {
                if (item is UsingDirectiveNode directive
                    && directive.IsGlobal == globalOnly
                    && directive.NamespaceScopeId == namespaceScopeId
                    && seen.Add(GetUsingDirectiveKey(directive)))
                {
                    builder.AppendLine(Visit(directive));
                }
                else if (item is TypePreprocessorBlockNode nested)
                {
                    AppendConditionalUsings(
                        builder,
                        nested,
                        globalOnly,
                        namespaceScopeId);
                }
            }
            if (branch.ElseBranch != null)
                AppendBranch(branch.ElseBranch, isFirst: false);
        }
    }

    private void AppendCompilationUnitDirective(
        StringBuilder builder,
        CompilerDirectiveNode directive)
    {
        if (_preambleDirectiveStarts.Contains(directive.Span.Start))
            return;
        builder.AppendLine(directive.Code);
        _compilationUnitDirectiveStarts.Add(directive.Span.Start);
    }

    private static bool ContainsConditionalUsing(
        TypePreprocessorBlockNode block,
        bool isGlobal,
        string? namespaceScopeId)
        => block.Usings.Any(directive =>
               directive.IsGlobal == isGlobal
               && directive.NamespaceScopeId == namespaceScopeId)
            || block.NestedBlocks.Any(nested =>
                ContainsConditionalUsing(nested, isGlobal, namespaceScopeId))
            || block.ElseBranch != null
            && ContainsConditionalUsing(
                block.ElseBranch,
                isGlobal,
                namespaceScopeId);

    private void AppendCompilationUnitDirective(
        StringBuilder builder,
        CSharpInteropBlockNode interop)
    {
        if (_preambleDirectiveStarts.Contains(interop.Span.Start))
            return;
        builder.AppendLine(interop.CSharpCode.TrimEnd('\r', '\n'));
        _compilationUnitInteropStarts.Add(interop.Span.Start);
    }

    private static IEnumerable<AstNode> GetCompilationUnitPrefixItems(
        IReadOnlyList<AstNode> items)
    {
        foreach (var item in items)
        {
            if (item is UsingDirectiveNode
                or CompilerDirectiveNode
                || item is TypePreprocessorBlockNode nested
                    && ContainsOnlyCompilationUnitPrefix(nested)
                || item is CSharpInteropBlockNode interop
                && IsCompilerDirective(interop.CSharpCode))
            {
                yield return item;
                continue;
            }
            yield break;
        }
    }

    private static bool HasCompilationUnitPrefix(
        TypePreprocessorBlockNode block)
        => GetCompilationUnitPrefixItems(block.Items).Any()
            || block.ElseBranch != null
            && HasCompilationUnitPrefix(block.ElseBranch);

    private static bool ContainsOnlyCompilationUnitPrefix(
        TypePreprocessorBlockNode block)
        => block.Items.All(item =>
                item is UsingDirectiveNode
                    or CompilerDirectiveNode
                || item is TypePreprocessorBlockNode nested
                    && ContainsOnlyCompilationUnitPrefix(nested)
                || item is CSharpInteropBlockNode interop
                    && IsCompilerDirective(interop.CSharpCode))
            && (block.ElseBranch == null
                || ContainsOnlyCompilationUnitPrefix(block.ElseBranch));

    private sealed record SourceImportCoverage(
        HashSet<string> Unconditional,
        Dictionary<string, List<string>> Conditional);

    private static SourceImportCoverage CollectSourceImportCoverage(
        ModuleNode module)
    {
        var unconditional = new HashSet<string>(StringComparer.Ordinal);
        var conditional = new Dictionary<string, List<string>>(
            StringComparer.Ordinal);
        foreach (var directive in module.Usings)
            AddUsing(directive, condition: null);
        foreach (var interop in module.InteropBlocks)
            AddInterop(interoperabilityBlock: interop, condition: null);
        foreach (var block in module.TypePreprocessorBlocks)
            AddBlock(block, parentCondition: null);
        return new SourceImportCoverage(unconditional, conditional);

        void AddBlock(
            TypePreprocessorBlockNode block,
            string? parentCondition)
        {
            var priorConditions = new List<string>();
            TypePreprocessorBlockNode? branch = block;
            var first = true;
            while (branch != null)
            {
                string branchCondition;
                if (first)
                {
                    branchCondition = Parenthesize(branch.Condition);
                }
                else if (string.IsNullOrEmpty(branch.Condition))
                {
                    branchCondition = NegateAny(priorConditions);
                }
                else
                {
                    branchCondition =
                        $"{NegateAny(priorConditions)}"
                        + $" && {Parenthesize(branch.Condition)}";
                }
                var effectiveCondition = string.IsNullOrEmpty(
                    parentCondition)
                    ? branchCondition
                    : $"{Parenthesize(parentCondition)}"
                        + $" && {Parenthesize(branchCondition)}";
                foreach (var directive in branch.Usings)
                    AddUsing(directive, effectiveCondition);
                foreach (var interop in branch.InteropBlocks)
                    AddInterop(interop, effectiveCondition);
                foreach (var nested in branch.NestedBlocks)
                    AddBlock(nested, effectiveCondition);
                if (!string.IsNullOrEmpty(branch.Condition))
                    priorConditions.Add(branch.Condition);
                branch = branch.ElseBranch;
                first = false;
            }
        }

        void AddUsing(
            UsingDirectiveNode directive,
            string? condition)
        {
            if (directive.NamespaceScopeId != null
                || directive.Alias != null
                || directive.IsStatic)
                return;
            var importedNamespace =
                NormalizeImportedNamespace(directive.Namespace);
            if (string.IsNullOrEmpty(condition))
                unconditional.Add(importedNamespace);
            else if (!conditional.TryGetValue(
                         importedNamespace,
                         out var conditions))
                conditional[importedNamespace] = [condition];
            else if (!conditions.Contains(
                         condition,
                         StringComparer.Ordinal))
                conditions.Add(condition);
        }

        void AddInterop(
            CSharpInteropBlockNode interoperabilityBlock,
            string? condition)
        {
            var root = CSharpSyntaxTree.ParseText(
                    interoperabilityBlock.CSharpCode)
                .GetCompilationUnitRoot();
            foreach (var usingDirective in root.Usings)
            {
                var namespaceOrType = usingDirective.NamespaceOrType;
                if (usingDirective.Alias != null
                    || usingDirective.StaticKeyword.RawKind != 0
                    || namespaceOrType == null)
                {
                    continue;
                }
                AddUsing(
                    new UsingDirectiveNode(
                        TextSpan.Empty,
                        namespaceOrType.ToString(),
                        isGlobal:
                            usingDirective.GlobalKeyword.RawKind != 0),
                    condition);
            }
        }

        static string Parenthesize(string condition)
            => $"({condition})";

        static string NegateAny(IReadOnlyList<string> conditions)
            => conditions.Count == 0
                ? "true"
                : $"!({string.Join(
                    " || ",
                    conditions.Select(Parenthesize))})";
    }

    private static string NormalizeImportedNamespace(string namespaceName)
        => namespaceName.StartsWith(
                "global::",
                StringComparison.Ordinal)
            ? namespaceName["global::".Length..]
            : namespaceName;

    private bool ContainsConditionalTypes(TypePreprocessorBlockNode block)
        => block.Classes.Count > 0
            || block.Interfaces.Count > 0
            || block.Enums.Count > 0
            || block.Delegates.Count > 0
            || block.Items.OfType<CompilerDirectiveNode>().Any(directive =>
                !_preambleDirectiveStarts.Contains(directive.Span.Start)
                && !_compilationUnitDirectiveStarts.Contains(
                    directive.Span.Start))
            || block.InteropBlocks.Any(interop =>
                !_preambleDirectiveStarts.Contains(interop.Span.Start)
                && !_compilationUnitInteropStarts.Contains(interop.Span.Start))
            || block.NestedBlocks.Any(ContainsConditionalTypes)
            || block.ElseBranch != null
            && ContainsConditionalTypes(block.ElseBranch);

    private void AppendConditionalPreambleDirectives(
        TypePreprocessorBlockNode block,
        int firstTokenPosition)
    {
        if (!ContainsConditionalPreambleDirective(
                block,
                firstTokenPosition))
            return;

        AppendBranch(block, isFirst: true);
        AppendLine("#endif");

        void AppendBranch(TypePreprocessorBlockNode branch, bool isFirst)
        {
            AppendLine(isFirst
                ? $"#if {branch.Condition}"
                : string.IsNullOrEmpty(branch.Condition)
                    ? "#else"
                    : $"#elif {branch.Condition}");
            foreach (var item in branch.Items)
            {
                if (item is CSharpInteropBlockNode interop
                    && interop.Span.Start < firstTokenPosition
                    && IsCompilerDirective(interop.CSharpCode))
                {
                    AppendRawCSharp(interop.CSharpCode);
                    _preambleDirectiveStarts.Add(interop.Span.Start);
                }
                else if (item is CompilerDirectiveNode directive
                    && directive.Span.Start < firstTokenPosition)
                {
                    AppendRawCSharp(directive.Code);
                    _preambleDirectiveStarts.Add(directive.Span.Start);
                }
                else if (item is TypePreprocessorBlockNode nested)
                {
                    AppendConditionalPreambleDirectives(
                        nested,
                        firstTokenPosition);
                }
            }
            if (branch.ElseBranch != null)
                AppendBranch(branch.ElseBranch, isFirst: false);
        }
    }

    private static bool ContainsConditionalPreambleDirective(
        TypePreprocessorBlockNode block,
        int firstTokenPosition)
        => block.InteropBlocks.Any(interop =>
               interop.Span.Start < firstTokenPosition
               && IsCompilerDirective(interop.CSharpCode))
            || block.Items.OfType<CompilerDirectiveNode>().Any(directive =>
                directive.Span.Start < firstTokenPosition)
            || block.NestedBlocks.Any(nested =>
                ContainsConditionalPreambleDirective(
                    nested,
                    firstTokenPosition))
            || block.ElseBranch != null
            && ContainsConditionalPreambleDirective(
                block.ElseBranch,
                firstTokenPosition);

    private void EmitCompilationUnitInteropInSourceOrder(ModuleNode node)
    {
        var items = (node.Items.Count > 0
            ? node.Items.AsEnumerable()
            : node.InteropBlocks.Cast<AstNode>()
                .Concat(node.TypePreprocessorBlocks)
                .OrderBy(item => item.Span.Start))
            .ToList();
        foreach (var item in items)
        {
            switch (item)
            {
                case CSharpInteropBlockNode interop
                    when IsNamespaceWrappedInterop(interop):
                    AppendRawCSharp(interop.CSharpCode, interop);
                    _compilationUnitInteropStarts.Add(interop.Span.Start);
                    break;
                case TypePreprocessorBlockNode block:
                    AppendConditionalCompilationUnitInterop(block);
                    break;
            }
        }
    }

    private void AppendConditionalCompilationUnitInterop(
        TypePreprocessorBlockNode block)
    {
        if (!ContainsConditionalCompilationUnitInterop(block))
            return;
        AppendBranch(block, isFirst: true);
        AppendLine("#endif");

        void AppendBranch(TypePreprocessorBlockNode branch, bool isFirst)
        {
            AppendLine(isFirst
                ? $"#if {branch.Condition}"
                : string.IsNullOrEmpty(branch.Condition)
                    ? "#else"
                    : $"#elif {branch.Condition}");
            foreach (var item in branch.Items)
            {
                if (item is CSharpInteropBlockNode interop
                    && IsNamespaceWrappedInterop(interop))
                {
                    AppendRawCSharp(interop.CSharpCode, interop);
                    _compilationUnitInteropStarts.Add(interop.Span.Start);
                }
                else if (item is TypePreprocessorBlockNode nested)
                {
                    AppendConditionalCompilationUnitInterop(nested);
                }
            }
            if (branch.ElseBranch != null)
                AppendBranch(branch.ElseBranch, isFirst: false);
        }
    }

    private static bool ContainsConditionalCompilationUnitInterop(
        TypePreprocessorBlockNode block)
        => block.InteropBlocks.Any(IsNamespaceWrappedInterop)
            || block.NestedBlocks.Any(
                ContainsConditionalCompilationUnitInterop)
            || block.ElseBranch != null
            && ContainsConditionalCompilationUnitInterop(block.ElseBranch);

    private static bool IsNamespaceWrappedInterop(
        CSharpInteropBlockNode interop)
    {
        var root = CSharpSyntaxTree.ParseText(interop.CSharpCode)
            .GetCompilationUnitRoot();
        return root.Members.Any(member =>
            member is BaseNamespaceDeclarationSyntax);
    }

    internal static CSharpInteropBlockNode?
        GetWholeCompilationUnitInterop(ModuleNode node)
        => node.Name == "_global"
            ? node.InteropBlocks.FirstOrDefault(
                interop =>
                    interop.IsCompilationUnitPassthrough)
            : null;

    private static bool ContainsPreservedNullableDirective(
        ModuleNode module)
    {
        var stack = new Stack<AstNode>();
        var seen = new HashSet<AstNode>(ReferenceEqualityComparer.Instance);
        stack.Push(module);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!seen.Add(node))
                continue;
            var code = node switch
            {
                CSharpInteropBlockNode interop => interop.CSharpCode,
                RawCSharpNode raw => raw.CSharpCode,
                CompilerDirectiveNode directive => directive.Code,
                _ => null
            };
            if (code != null && code
                    .Split('\n')
                    .Any(line => line.TrimStart()
                        .StartsWith(
                            "#nullable",
                            StringComparison.Ordinal)))
            {
                return true;
            }
            foreach (var child in Analysis.RecursiveAstWalker
                         .GetAllChildren(node))
            {
                stack.Push(child);
            }
        }
        return false;
    }

    public string Visit(FunctionNode node)
    {
        EmitDocComment(node);
        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        // Track current function ID for contract emission
        _currentFunctionId = node.Id;

        // Reset contract indices for this function
        _currentPostconditionIndex = 0;

        // Clear declared variables tracking for new function scope
        ResetDeclScopes(node.Parameters, node);

        // Emit extended metadata as documentation comments
        foreach (var issue in node.Issues)
        {
            AppendLine(Visit(issue));
        }
        if (node.Uses != null)
        {
            AppendLine(Visit(node.Uses));
        }
        if (node.UsedBy != null)
        {
            AppendLine(Visit(node.UsedBy));
        }
        foreach (var assume in node.Assumptions)
        {
            AppendLine(Visit(assume));
        }
        if (node.Complexity != null)
        {
            AppendLine(Visit(node.Complexity));
        }
        if (node.Since != null)
        {
            AppendLine(Visit(node.Since));
        }
        foreach (var breaking in node.BreakingChanges)
        {
            AppendLine(Visit(breaking));
        }
        foreach (var prop in node.Properties)
        {
            AppendLine(Visit(prop));
        }
        if (node.Lock != null)
        {
            AppendLine(Visit(node.Lock));
        }
        if (node.Author != null)
        {
            AppendLine(Visit(node.Author));
        }
        if (node.TaskRef != null)
        {
            AppendLine(Visit(node.TaskRef));
        }

        // Emit [Obsolete] attribute if deprecated
        if (node.Deprecated != null)
        {
            AppendLine(Visit(node.Deprecated));
        }

        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal
                when _moduleFunctionsRequiringWiderVisibility.Contains(node) => "internal",
            Visibility.PrivateProtected
                when _moduleFunctionsRequiringWiderVisibility.Contains(node) => "internal",
            Visibility.Protected
                when _moduleFunctionsRequiringWiderVisibility.Contains(node) => "internal",
            Visibility.Private
                when _moduleFunctionsRequiringWiderVisibility.Contains(node) => "internal",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "private"
        };

        var returnType = node.Output?.TypeName ?? "void";
        var isIterator = ContainsYieldStatements(node.Body);
        var returnShape = GetCallableReturnShape(
            returnType,
            node.IsAsync,
            isIterator,
            node.TypeParameters.Select(parameter => parameter.Name));
        var hasReturnRefinement = _refinementTypes.ContainsKey(returnType);
        var previousYieldRefinement = _currentYieldRefinement;
        _currentYieldRefinement = hasReturnRefinement && isIterator
            ? returnType
            : null;
        _inlineReturnGuardCounter = 0;

        var parameters = string.Join(", ", node.Parameters.Select(p => Visit(p)));

        var callableName = node.Name;
        var genericStart = callableName.LastIndexOf('<');
        var embeddedTypeParams = "";
        if (genericStart > 0 && callableName.EndsWith('>'))
        {
            embeddedTypeParams = callableName[genericStart..];
            callableName = callableName[..genericStart];
        }
        var methodName = SanitizeIdentifier(callableName);
        EnsureDefaultConstraintsLegal(
            node.TypeParameters,
            isLegal: false,
            owner: "a function");

        // Build type parameters if present
        var typeParams = "";
        var whereClause = "";
        if (node.TypeParameters.Count > 0)
        {
            typeParams = "<" + string.Join(", ", node.TypeParameters.Select(
                tp => EmitTypeParameter(tp, allowVariance: false, owner: "a function"))) + ">";

            // Build where clauses
            var whereClauses = new List<string>();
            foreach (var tp in node.TypeParameters)
            {
                if (tp.Constraints.Count > 0)
                {
                    var constraints = string.Join(", ", tp.Constraints.Select(c => EmitConstraint(c)));
                    whereClauses.Add(
                        $"where {SanitizeSingleIdentifier(tp.Name)} : {constraints}");
                }
            }
            if (whereClauses.Count > 0)
            {
                whereClause = " " + string.Join(" ", whereClauses);
            }
        }
        else
        {
            typeParams = embeddedTypeParams;
        }

        // Check if this is the entry point
        var isMain = node.Name.Equals("Main", StringComparison.OrdinalIgnoreCase);
        var staticKeyword = "static "; // All module functions are static
        var asyncKeyword = node.IsAsync ? "async " : "";

        AppendLine($"{visibility} {staticKeyword}{asyncKeyword}{returnShape.DeclarationType} {methodName}{typeParams}({parameters}){whereClause}");
        AppendLine("{");
        Indent();

        // Emit inline examples as Debug.Assert
        foreach (var example in node.Examples)
        {
            AppendLine(Visit(example));
        }

        // Emit preconditions (REQUIRES)
        foreach (var requires in node.Preconditions)
        {
            var check = Visit(requires);
            AppendLine(check);
        }
        EmitRefinementParameterGuards(node.Parameters);

        EmitCallableBody(
            node.Body,
            node.Parameters,
            node.TypeParameters,
            node.Postconditions
                .Select(postcondition => new PostconditionEmission(postcondition))
                .ToArray(),
            node.Name,
            node.Span,
            returnShape,
            returnType,
            isIterator);

        Dedent();
        AppendLine("}");
        _currentYieldRefinement = previousYieldRefinement;

        return "";
    }

    /// <summary>0.25 F3 (#847): emitted in place as a C# <c>static</c> local function,
    /// so any capture is a C# error; the enclosing emission state is restored.</summary>
    public string Visit(LocalFunctionStatementNode node)
    {
        var function = node.Function;
        if (CallableOrigin is { } origin)
            AppendLine(origin(function));
        var savedCaptured = _capturedParameterNames.ToArray();
        var saved = (_currentFunctionId, _currentPostconditionIndex, _currentInlineReturnRefinement,
            _currentYieldRefinement, _inlineReturnGuardCounter, _currentReturnLowering, _parameterTypes,
            _declScopes, _refinementDeclScopes, _indexedBoundScopes, _outParameterNames, _indexGuardCounter,
            _mutationGuardCounter, _statementDepth, _postconditionResultShadowDepth);
        try
        {
            (_currentFunctionId, _currentPostconditionIndex, _currentInlineReturnRefinement, _currentReturnLowering) =
                (function.Id, 0, null, null);
            (_parameterTypes, _declScopes, _refinementDeclScopes, _indexedBoundScopes, _outParameterNames) =
                (new(StringComparer.Ordinal), [], [], [], new(StringComparer.Ordinal));
            (_statementDepth, _postconditionResultShadowDepth) = (0, 0);
            ResetDeclScopes(function.Parameters, function);

            var returnType = function.Output?.TypeName ?? "void";
            var returnShape = GetCallableReturnShape(returnType, function.IsAsync, isIterator: false);
            _currentYieldRefinement = null;
            _inlineReturnGuardCounter = 0;
            var parameters = string.Join(", ", function.Parameters.Select(p => Visit(p)));
            _localFunctionEnclosingNames = _bareCallNames.Concat(_enclosingCallableNames).ToArray();
            var asyncKeyword = function.IsAsync ? "async " : "";
            AppendLine($"static {asyncKeyword}{returnShape.DeclarationType} {SanitizeIdentifier(function.Name)}({parameters})");
            AppendLine("{");
            Indent();
            EmitRefinementParameterGuards(function.Parameters);
            EmitCallableBody(function.Body, function.Parameters, function.TypeParameters,
                Array.Empty<PostconditionEmission>(), function.Name, function.Span,
                returnShape, returnType, isIterator: false);
            Dedent();
            AppendLine("}");
            return "";
        }
        finally
        {
            (_currentFunctionId, _currentPostconditionIndex, _currentInlineReturnRefinement,
                _currentYieldRefinement, _inlineReturnGuardCounter, _currentReturnLowering, _parameterTypes,
                _declScopes, _refinementDeclScopes, _indexedBoundScopes, _outParameterNames, _indexGuardCounter,
                _mutationGuardCounter, _statementDepth, _postconditionResultShadowDepth) = saved;
            _capturedParameterNames.Clear();
            _capturedParameterNames.UnionWith(savedCaptured);
        }
    }

    public string Visit(OutputNode node) => MapTypeName(node.TypeName);

    public string Visit(EffectsNode node) => "";

    public string Visit(ParameterNode node)
    {
        var attrPrefix = "";
        if (node.CSharpAttributes.Count > 0)
        {
            // #943 (D1 RO-NULL-3): an inert [NotNullWhen(true)] on an out parameter emitted its
            // arguments' type name; format them like every other attribute.
            var attrs = node.CSharpAttributes.Select(Visit);
            attrPrefix = string.Join(" ", attrs) + " ";
        }
        var prefix = "";
        if (node.Modifier.HasFlag(ParameterModifier.This)) prefix += "this ";
        if (node.Modifier.HasFlag(ParameterModifier.Ref)) prefix += "ref ";
        if (node.Modifier.HasFlag(ParameterModifier.Out)) prefix += "out ";
        if (node.Modifier.HasFlag(ParameterModifier.In)) prefix += "in ";
        if (node.Modifier.HasFlag(ParameterModifier.Params)) prefix += "params ";
        var result = $"{attrPrefix}{prefix}{MapTypeName(node.TypeName)} {SanitizeIdentifier(node.Name)}";
        if (node.DefaultValue != null)
        {
            result += $" = {node.DefaultValue.Accept(this)}";
        }
        return result;
    }

    /// <summary>
    /// Qualifies a call target that resolves to a function in another emitted
    /// module static class, whether that class comes from another file or another
    /// namespace in the same ModuleNode (G3/#809): `SaveSnapshot` →
    /// `global::Company.Store.StoreModule.SaveSnapshot`, using the function's
    /// actual emitted namespace and static module class rather than its Calor
    /// module name. Generic targets and names absent from the map pass through.
    /// Skip order matters (#823 review C1/C2): locals and parameters in scope
    /// (the emitter tracks them in _declScopes), the enclosing class's own
    /// members, and the module's own functions all shadow other modules'
    /// names — qualifying past any of them silently runs the wrong code.
    /// </summary>
    private string QualifyCrossModuleTarget(string target)
    {
        if (_guardScope != null && QualifyShadowedGuardTarget(_guardScope, target) is { } qualified)
            return qualified;

        if (target.Contains('.') && !HasValueReceiver(target))
        {
            if (_intraModuleFunctionModules.TryGetValue(
                    target,
                    out var localExplicitTarget))
            {
                var separator = target.LastIndexOf('.');
                var function = target[(separator + 1)..];
                return QualifyCrossModuleTarget(localExplicitTarget, function);
            }

            if (_allModuleQualifiedFunctionNames.Contains(target))
                return target;

            if (TryGetCrossModuleFunctionTarget(
                    target,
                    out var externalExplicitTarget))
            {
                var separator = target.LastIndexOf('.');
                var function = target[(separator + 1)..];
                return QualifyCrossModuleTarget(
                    externalExplicitTarget,
                    function);
            }
        }

        if (_suppressCrossModuleQualification
            || target.Length == 0
            || target.Contains('.')
            || target.Contains('<')
            || IsVarDeclaredInScope(target)
            || _bareCallNames.Contains(target)
            || _currentClassMemberNames.Contains(target)
            // ENCLOSING classes' members are bare-visible from nested types too
            // (#823 re-review NEW-1: a nested class calling an enclosing static
            // was mis-qualified to another module — silent wrong code). Union
            // over the scope stack errs toward under-qualification, the
            // accepted failure direction.
            || _classMemberScopes.Any(scope => scope.Members.Contains(target)))
        {
            return target;
        }

        if (_allModuleFunctionNames.Contains(target))
        {
            if (!_intraModuleFunctionModules.TryGetValue(
                    target,
                    out var localTarget))
            {
                return target;
            }

            if (_currentClassName == null
                && _currentModuleFunctionNames.Contains(target)
                && IsCurrentNamespace(localTarget))
            {
                return target;
            }

            return QualifyCrossModuleTarget(localTarget, target);
        }

        return TryGetCrossModuleFunctionTarget(target, out var externalTarget)
            && !IsCurrentNamespace(externalTarget)
                ? QualifyCrossModuleTarget(externalTarget, target)
                : target;
    }

    /// <summary>
    /// v0.17 R4(b) / #1137 — every member name inherited from
    /// <paramref name="baseClassName"/>, when the WHOLE chain is declared in
    /// this module. Returns false the moment a base cannot be resolved here:
    /// the chain is then opaque, inherited members are unknowable, and the
    /// caller must keep #823's conservative suppression rather than risk
    /// qualifying a name the base actually provides.
    /// </summary>
    private bool TryCollectVisibleInheritedMembers(
        string baseClassName,
        out HashSet<string> members)
    {
        members = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = baseClassName;
        while (!string.IsNullOrEmpty(current))
        {
            if (!seen.Add(current))
                return false;   // a cycle is not a chain we can reason about

            var declaration = _moduleClasses.FirstOrDefault(cls =>
                string.Equals(cls.Name, current, StringComparison.Ordinal));
            if (declaration == null)
                return false;   // opaque base — the #823 case, unchanged

            foreach (var name in declaration.Methods.Select(m => m.Name)
                         .Concat(declaration.Fields.Select(f => f.Name))
                         .Concat(declaration.Properties.Select(pr => pr.Name)))
            {
                members.Add(name);
            }

            current = declaration.BaseClass;
        }

        return true;
    }

    private bool TryGetCrossModuleFunctionTarget(
        string target,
        out CrossModuleFunctionTarget functionTarget)
    {
        if (CrossModuleFunctionModules != null
            && CrossModuleFunctionModules.TryGetValue(
                target,
                out functionTarget!))
        {
            return true;
        }

        functionTarget = null!;
        return false;
    }

    private bool IsCurrentNamespace(CrossModuleFunctionTarget target)
        => string.Equals(
            _currentNamespace,
            string.IsNullOrEmpty(target.NamespaceIdentity)
                ? ""
                : SanitizeNamespace(target.NamespaceIdentity),
            StringComparison.Ordinal);

    private bool HasValueReceiver(string target)
    {
        var separator = target.IndexOf('.');
        if (separator <= 0)
            return false;

        var receiver = target[..separator];
        return receiver is "this" or "base"
               || IsVarDeclaredInScope(receiver)
               || _currentClassMemberNames.Contains(receiver)
               || _classMemberScopes.Any(scope =>
                   scope.Members.Contains(receiver));
    }

    private static string QualifyCrossModuleTarget(
        CrossModuleFunctionTarget target,
        string function)
    {
        var className = SanitizeIdentifier(target.ModuleClassName);
        if (string.IsNullOrEmpty(target.NamespaceIdentity))
            return $"global::{className}.{function}";

        return $"global::{SanitizeNamespace(target.NamespaceIdentity)}.{className}.{function}";
    }

    public string Visit(CallStatementNode node)
    {
        var target = QualifyCrossModuleTarget(node.Target);
        RegisterQualifiedNameDependencies(target);
        target = SanitizeQualifiedName(target);
        if (node.TypeArguments is { Count: > 0 })
        {
            var typeArgs = string.Join(", ", node.TypeArguments.Select(MapTypeName));
            target += $"<{typeArgs}>";
        }
        return $"{target}({EmitCallArguments(node.Arguments, node.ArgumentNames, node.ArgumentModifiers)});";
    }

    private string EmitCallArguments(IReadOnlyList<ExpressionNode> arguments,
        IReadOnlyList<string?>? argumentNames, IReadOnlyList<string?>? argumentModifiers)
    {
        var argStrings = new List<string>();
        for (int i = 0; i < arguments.Count; i++)
        {
            var argStr = arguments[i].Accept(this);
            if (argumentModifiers != null && i < argumentModifiers.Count && argumentModifiers[i] != null)
            {
                ReportRefinedVariableByReference(arguments[i], argumentModifiers[i]!);
                argStr = $"{argumentModifiers[i]} {argStr}";
            }
            if (argumentNames != null && i < argumentNames.Count && argumentNames[i] != null)
            {
                argStr = $"{SanitizeSingleIdentifier(argumentNames[i]!)}: {argStr}";
            }
            argStrings.Add(argStr);
        }
        return string.Join(", ", argStrings);
    }

    public string Visit(ReturnStatementNode node)
    {
        if (_currentReturnLowering is { } lowering)
        {
            if (node.Expression == null)
            {
                return $"goto {lowering.ExitLabel};";
            }

            var loweredExpression = EmitTypedExpression(node.Expression, _currentReturnValueType);
            if (lowering.ResultIdentifier == null)
            {
                return $"return {loweredExpression};";
            }

            var continuationIndent = Environment.NewLine
                + new string(' ', _emissionContext.IndentLevel * 4);
            return $"{lowering.ResultIdentifier} = {loweredExpression};"
                + continuationIndent
                + $"goto {lowering.ExitLabel};";
        }

        if (node.Expression == null)
        {
            return "return;";
        }

        var expr = EmitTypedExpression(node.Expression, _currentReturnValueType);
        if (_currentInlineReturnRefinement != null
            && _refinementTypes.TryGetValue(
                _currentInlineReturnRefinement,
                out var refinementType)
            && ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.RefinementReturn))
        {
            var resultName = $"__refinedReturn{_inlineReturnGuardCounter++}";
            var condition = EmitRefinementCondition(
                GetEffectiveRefinementPredicate(refinementType),
                resultName);
            var continuationIndent = Environment.NewLine
                + new string(' ', _emissionContext.IndentLevel * 4);
            return $"var {resultName} = {expr};"
                + continuationIndent
                + $"if (!({condition})) throw new InvalidOperationException("
                + $"\"Return value violates refinement type '{refinementType.Name}'\");"
                + continuationIndent
                + $"return {resultName};";
        }

        return $"return {expr};";
    }

    public string Visit(IntLiteralNode node)
    {
        var digits = node.IsHex
            ? $"0x{node.Magnitude:X}"
            : node.Magnitude.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (node.IsUnsigned)
        {
            return digits + (node.IsLong ? "UL" : "U");
        }

        if (node.Sign == IntegerLiteralSign.Negative)
        {
            if (node.IsHex && node.Magnitude == 0x8000_0000UL && !node.IsLong)
                return "unchecked((int)0x80000000U)";
            if (node.IsHex && node.Magnitude == 0x8000_0000_0000_0000UL)
                return "unchecked((long)0x8000000000000000UL)";
            return $"-{digits}{(node.IsLong ? "L" : "")}";
        }

        return digits + (node.IsLong ? "L" : "");
    }

    public string Visit(StringLiteralNode node)
    {
        // Multiline strings (from triple-quote """ ... """) emit as C# verbatim strings
        if (node.IsMultiline && node.Value.Contains('\n'))
        {
            var verbatimValue = node.Value.Replace("\"", "\"\"");
            var multilineSuffix = node.IsUtf8 ? "u8" : "";
            return $"@\"{verbatimValue}\"{multilineSuffix}";
        }

        // Escape the string for C#
        var escapedValue = node.Value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\n", "\\n")
            .Replace("\r", "\\r")
            .Replace("\t", "\\t");

        var suffix = node.IsUtf8 ? "u8" : "";
        return $"\"{escapedValue}\"{suffix}";
    }

    /// <summary>
    /// Converts inline Calor interpolation syntax ${expr} to C# interpolation {expr}.
    /// Uses brace-depth tracking to support complex expressions (indexers, method calls, etc.).
    /// Limitation: quoted strings containing braces inside interpolation (e.g., ${map["key"]})
    /// will miscount brace depth because the Lexer terminates the string at the inner quote.
    /// Supporting that would require Lexer-level interpolation parsing.
    /// </summary>
    internal static (string converted, bool hasInterpolation) ConvertInlineInterpolation(string value)
    {
        // Fast path: skip StringBuilder allocation if there's no interpolation marker
        if (!value.Contains("${"))
            return (value, false);

        var sb = new System.Text.StringBuilder(value.Length);
        bool foundInterpolation = false;
        int i = 0;

        while (i < value.Length)
        {
            if (i + 1 < value.Length && value[i] == '$' && value[i + 1] == '{')
            {
                // Found ${, now find matching } using brace-depth tracking
                int exprStart = i + 2;
                int depth = 1;
                int j = exprStart;

                while (j < value.Length && depth > 0)
                {
                    if (value[j] == '{')
                        depth++;
                    else if (value[j] == '}')
                        depth--;
                    if (depth > 0)
                        j++;
                }

                if (depth == 0)
                {
                    // Found matching } at position j
                    string expr = value.Substring(exprStart, j - exprStart);

                    sb.Append('{');
                    sb.Append(ConvertPrefixToInfix(expr));
                    sb.Append('}');
                    foundInterpolation = true;

                    i = j + 1; // Skip past the closing }
                }
                else
                {
                    // Unmatched ${ — no closing }, treat as literal text
                    sb.Append(value[i]);
                    i++;
                }
            }
            else
            {
                sb.Append(value[i]);
                i++;
            }
        }

        return (sb.ToString(), foundInterpolation);
    }

    /// <summary>
    /// Returns the C# operator precedence level (higher = tighter binding).
    /// </summary>
    internal static int GetPrecedence(string op) => op switch
    {
        "*" or "/" or "%" => 13,
        "+" or "-" => 12,
        "<<" or ">>" => 11,
        "<" or ">" or "<=" or ">=" => 10,
        "==" or "!=" => 9,
        "&" => 8,
        "^" => 7,
        "|" => 6,
        "&&" => 5,
        "||" => 4,
        "??" => 3,
        _ => 0
    };

    /// <summary>
    /// Converts Calor prefix notation in interpolation expressions to C# infix.
    /// Handles (op left right) → left op right, with nesting support and correct parenthesization.
    /// </summary>
    internal static string ConvertPrefixToInfix(string expr)
    {
        expr = expr.Trim();

        // Must start with ( and end with )
        if (expr.Length < 5 || expr[0] != '(' || expr[^1] != ')')
            return expr;

        var inner = expr[1..^1].Trim();

        // Extract operator (first token)
        var spaceIdx = inner.IndexOf(' ');
        if (spaceIdx <= 0)
            return expr;

        var op = inner[..spaceIdx];
        var rest = inner[(spaceIdx + 1)..].Trim();

        // Map Calor operators to C# operators
        var csharpOp = op switch
        {
            "+" or "-" or "*" or "/" or "%" => op,
            "==" or "!=" or "<" or ">" or "<=" or ">=" => op,
            "&&" or "||" or "&" or "|" or "^" => op,
            "<<" or ">>" => op,
            "??" => op,
            "!" => op, // unary
            "~" => op, // unary bitwise not
            _ => null
        };

        if (csharpOp == null)
            return expr; // Not a known operator, pass through

        // Unary operators: wrap operand in parens if it's a compound expression
        if (csharpOp is "!" or "~")
        {
            var operand = ConvertPrefixToInfix(rest);
            if (operand.Contains(' '))
                operand = $"({operand})";
            return $"{csharpOp}{operand}";
        }

        // Split into left and right operands (respecting nesting)
        var (left, right) = SplitOperands(rest);
        if (left == null || right == null)
            return expr; // Can't split, pass through

        var leftConverted = ConvertPrefixToInfix(left);
        var rightConverted = ConvertPrefixToInfix(right);

        var parentPrec = GetPrecedence(csharpOp);

        // Wrap left child if it was a prefix expression and has lower precedence
        if (left.StartsWith('(') && left.EndsWith(')'))
        {
            var leftPrec = GetChildPrecedence(left);
            if (leftPrec > 0 && leftPrec < parentPrec)
                leftConverted = $"({leftConverted})";
        }

        // Equal-precedence right operands need parentheses for left-associative C#
        // operators (subtraction, division, shifts, comparisons, and mixed peers).
        if (right.StartsWith('(') && right.EndsWith(')'))
        {
            var rightPrec = GetChildPrecedence(right);
            if (rightPrec > 0 && rightPrec <= parentPrec)
                rightConverted = $"({rightConverted})";
        }

        return $"{leftConverted} {csharpOp} {rightConverted}";
    }

    /// <summary>
    /// Extracts the precedence of the top-level operator from a prefix expression.
    /// Returns 0 if not a recognized binary prefix expression.
    /// </summary>
    private static int GetChildPrecedence(string prefixExpr)
    {
        var trimmed = prefixExpr.Trim();
        if (trimmed.Length < 5 || trimmed[0] != '(' || trimmed[^1] != ')')
            return 0;
        var inner = trimmed[1..^1].Trim();
        var spaceIdx = inner.IndexOf(' ');
        if (spaceIdx <= 0)
            return 0;
        var op = inner[..spaceIdx];
        if (op is "!" or "~")
            return 0; // unary, not binary
        return GetPrecedence(op);
    }

    /// <summary>
    /// Splits a string into two operands, respecting parentheses nesting.
    /// </summary>
    private static (string? left, string? right) SplitOperands(string text)
    {
        text = text.Trim();
        int depth = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ' ' && depth == 0)
            {
                var left = text[..i].Trim();
                var right = text[(i + 1)..].Trim();
                if (left.Length > 0 && right.Length > 0)
                    return (left, right);
            }
        }

        return (null, null);
    }

    public string Visit(BoolLiteralNode node)
    {
        return node.Value ? "true" : "false";
    }

    public string Visit(ConditionalExpressionNode node)
        => EmitConditionalExpression(node, null);

    private string EmitConditionalExpression(ConditionalExpressionNode node, string? expectedType)
    {
        var condition = node.Condition.Accept(this);
        var previousShadowDepth = _postconditionResultShadowDepth;
        string whenTrue;
        try
        {
            if (ExpressionBindsPatternName(node.Condition, "result"))
            {
                _postconditionResultShadowDepth++;
            }
            whenTrue = EmitTypedExpression(node.WhenTrue, expectedType);
        }
        finally
        {
            _postconditionResultShadowDepth = previousShadowDepth;
        }
        string whenFalse;
        try
        {
            if (ExpressionBindsPatternName(
                    node.Condition,
                    "result",
                    whenTruth: false))
            {
                _postconditionResultShadowDepth++;
            }
            whenFalse = EmitTypedExpression(node.WhenFalse, expectedType);
        }
        finally
        {
            _postconditionResultShadowDepth = previousShadowDepth;
        }
        return $"({condition} ? {whenTrue} : {whenFalse})";
    }

    public string Visit(FloatLiteralNode node)
    {
        // #774: a single-precision literal recovers its exact float value (double→
        // float→string is the shortest round-trippable form, e.g. 3.14f → "3.14")
        // and re-emits the `f` suffix — never the widened 17-digit double expansion.
        if (node.IsSingle)
        {
            var single = ((float)node.Value).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return single + "f";
        }

        var str = node.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Ensure float literals always contain a decimal point so they aren't
        // reinterpreted as integers in the generated C# code.
        if (!node.IsDecimal && !str.Contains('.') && !str.Contains('E') && !str.Contains('e'))
        {
            str += ".0";
        }
        return node.IsDecimal ? str + "m" : str;
    }

    public string Visit(DecimalLiteralNode node)
    {
        var text = node.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var negativeZero = node.Value == 0 && (decimal.GetBits(node.Value)[3] & int.MinValue) != 0;
        return (negativeZero ? "-" : "") + text + "m";
    }

    public string Visit(ReferenceNode node)
    {
        if (!node.IsVerbatim && _postconditionResultIdentifier != null
            && _postconditionResultShadowDepth == 0
            && (node.Name.Equals("result", StringComparison.Ordinal)
                || node.Name.StartsWith("result.", StringComparison.Ordinal)))
        {
            return _postconditionResultIdentifier
                + (node.Name.Length == "result".Length ? ""
                    : "." + SanitizeIdentifier(node.Name["result.".Length..]));
        }

        if (node.IsNullLiteral)
        {
            return node.Name;
        }
        if (!node.IsVerbatim && node.Name == "this" && _currentClassName != null
            && !IsVarDeclaredInScope(node.Name)
            && !_currentClassMemberNames.Contains(node.Name)
            && !_classMemberScopes.Any(scope => scope.Members.Contains(node.Name)))
        {
            return node.Name;
        }
        if (!node.IsVerbatim && node.Name == "default")
        {
            return IsVarDeclaredInScope(node.Name) ||
                _currentClassMemberNames.Contains(node.Name) ||
                _classMemberScopes.Any(scope => scope.Members.Contains(node.Name))
                ? SanitizeIdentifier(node.Name)
                : node.Name;
        }

        RegisterQualifiedNameDependencies(node.Name);

        // v0.17 R4(c) / #1118 — a module-level function referenced AS A VALUE (a
        // method group passed as an argument, or assigned) was emitted bare,
        // while the same function CALLED from the same position was qualified
        // correctly. The generated identifier then lives in the class, not the
        // module's static class, and Roslyn reports CS0103 — surfaced as
        // Calor1002.
        //
        // The call path's qualifier is reused deliberately rather than
        // reimplemented: it already skips locals and parameters in scope, the
        // enclosing class's members, and honours the derived-class suppression
        // flag, so a method group cannot be qualified past a name that shadows
        // it. Names it does not recognise pass through unchanged.
        return SanitizeQualifiedName(QualifyCrossModuleTarget(node.Name));
    }

    // Phase 2: Control Flow

    private sealed record GuardScope(LoopStatementNode Loop, int Depth)
    {
        public Dictionary<string, string> Patterns { get; } = new(StringComparer.Ordinal);
    }

    private static bool ShadowsGuardName(LoopStatementNode loop, string name) => loop switch
    {
        ForeachStatementNode each => each.VariableName == name || each.IndexVariableName == name,
        DictionaryForeachNode each => each.KeyName == name || each.ValueName == name,
        WhileStatementNode test => DescendantsAndSelf(test.Condition).OfType<IsPatternNode>().Any(p => p.VariableName == name),
        DoWhileStatementNode test => DescendantsAndSelf(test.Condition).OfType<IsPatternNode>().Any(p => p.VariableName == name),
        ForStatementNode { Condition: { } test } counted when counted.VariableName != name =>
            DescendantsAndSelf(test).OfType<IsPatternNode>().Any(p => p.VariableName == name),
        _ => false
    };

    private string? QualifyShadowedGuardTarget(GuardScope guard, string target)
    {
        var name = target.Split('.')[0];
        for (var i = _declScopes.Count - 1; i >= guard.Depth; i--)
            if (_declScopes[i].Contains(SanitizeIdentifier(name)))
                return target;
        if (guard.Patterns.TryGetValue(name, out var pattern))
            return pattern + target[name.Length..];
        if (!ShadowsGuardName(guard.Loop, name))
            return null;
        var declaration = _currentClassDeclaration;
        var seen = new HashSet<ClassDefinitionNode>();
        while (declaration != null && seen.Add(declaration))
        {
            var field = declaration.Fields.FirstOrDefault(f => f.Name == name);
            var isStatic = field != null ? field.IsStatic || field.Modifiers.HasFlag(MethodModifiers.Const)
                : declaration.Properties.FirstOrDefault(p => p.Name == name)?.IsStatic
                    ?? declaration.Methods.FirstOrDefault(m => m.Name == name)?.IsStatic;
            if (isStatic.HasValue)
                return $"{(isStatic.Value ? MapTypeName(declaration.Name) : "this")}.{target}";
            declaration = _moduleClasses.FirstOrDefault(c => c.Name == declaration.BaseClass);
        }
        if (_intraModuleFunctionModules.TryGetValue(name, out var local))
            return QualifyCrossModuleTarget(local, target);
        return TryGetCrossModuleFunctionTarget(name, out var external)
            ? QualifyCrossModuleTarget(external, target) : null;
    }

    private void EmitLoopInvariants(LoopStatementNode loop)
    {
        if (_contractMode == EmitContractMode.Off || loop.Invariants.Count == 0)
            return;
        var previousGuard = _guardScope;
        foreach (var invariant in loop.Invariants)
        {
            _guardScope = new GuardScope(loop, _declScopes.Count);
            PushDeclScope();
            AppendLine("{");
            Indent();
            AppendLine(invariant.Accept(this));
            Dedent();
            AppendLine("}");
            PopDeclScope();
        }
        _guardScope = previousGuard;
    }

    private bool _redirectContinue;
    private string? _continueLabel;
    private GuardScope? _guardScope;

    private static bool EndsInTransfer(IReadOnlyList<StatementNode> body) => body.LastOrDefault() switch
    {
        BreakStatementNode or ReturnStatementNode or ThrowStatementNode or YieldBreakStatementNode => true,
        IfStatementNode { ElseBody: { } other } branch => EndsInTransfer(branch.ThenBody)
            && branch.ElseIfClauses.All(c => EndsInTransfer(c.Body)) && EndsInTransfer(other),
        TryStatementNode attempt => EndsInTransfer(attempt.TryBody)
            && attempt.CatchClauses.All(c => EndsInTransfer(c.Body)),
        _ => false
    };

    private void EmitLoopBody(LoopStatementNode loop, string? update = null)
    {
        // For loops already check at the header after their update. Other loops
        // need a common back edge outside body-local scopes and finally blocks.
        var redirect = _redirectContinue;
        var label = _continueLabel;
        _redirectContinue = (loop is not ForStatementNode || update != null) && loop.Invariants.Count != 0
            && _contractMode == EmitContractMode.Debug;
        _continueLabel = null;
        if (_redirectContinue)
        {
            AppendLine("{");
            Indent();
            PushDeclScope();
        }
        foreach (var statement in loop.Body)
            EmitStatement(statement, _emissionContext);
        if (_redirectContinue)
        {
            PopDeclScope();
            Dedent();
            AppendLine("}");
            if (_continueLabel != null)
                AppendLine($"{_continueLabel}:");
            if (_continueLabel != null || !EndsInTransfer(loop.Body))
            {
                if (update != null)
                    AppendLine($"{update};");
                else
                    EmitLoopInvariants(loop);
            }
        }
        _redirectContinue = redirect;
        _continueLabel = label;
    }

    public string Visit(ForStatementNode node)
    {
        var varName = SanitizeIdentifier(node.VariableName);
        if (node.Condition != null && node.Update != null)
        {
            var initializer = node.From.Accept(this);
            PushDeclScope();
            DeclareVarInScope(varName);
            var condition = node.Condition.Accept(this);
            var update = node.Update switch
            {
                AssignmentStatementNode assignment =>
                    $"{assignment.Target.Accept(this)} = {assignment.Value.Accept(this)}",
                ExpressionStatementNode expression => expression.Expression.Accept(this),
                _ => throw new InvalidOperationException("For update must be an assignment or invocation.")
            };
            var type = TypeMapper.CalorToCSharp(node.VariableType);
            var entryOnly = node.Invariants.Count != 0 && _contractMode == EmitContractMode.Release;
            var checkHeader = node.Invariants.Count != 0 && _contractMode == EmitContractMode.Debug;
            if (entryOnly)
            {
                AppendLine("{");
                Indent();
                AppendLine($"{type} {varName} = {initializer};");
                EmitLoopInvariants(node);
                AppendLine($"for (; {condition}; {update})");
            }
            else if (checkHeader)
                AppendLine($"for ({type} {varName} = {initializer}; ; )");
            else
                AppendLine($"for ({type} {varName} = {initializer}; {condition}; {update})");
            AppendLine("{");
            Indent();
            if (checkHeader)
            {
                EmitLoopInvariants(node);
                AppendLine($"if (!({condition})) break;");
            }
            // The update can use pattern variables introduced by the condition.
            EmitLoopBody(node, checkHeader ? update : null);
            Dedent();
            AppendLine("}");
            if (entryOnly)
            {
                Dedent();
                AppendLine("}");
            }
            PopDeclScope();
            return "";
        }
        var from = node.From.Accept(this);
        var to = node.To.Accept(this);
        var hasExplicitStep = node.Step != null;
        var step = node.Step?.Accept(this);
        var fromTemp = ReserveGeneratedIdentifier("__calorForFrom");
        var toTemp = ReserveGeneratedIdentifier("__calorForTo");
        var stepTemp = hasExplicitStep
            ? ReserveGeneratedIdentifier("__calorForStep")
            : null;
        var ascendingTemp = hasExplicitStep
            ? ReserveGeneratedIdentifier("__calorForAscending")
            : null;
        var firstTemp = ReserveGeneratedIdentifier("__calorForFirst");

        AppendLine("{");
        Indent();
        AppendLine($"var {fromTemp} = {from};");
        AppendLine($"var {toTemp} = {to};");
        if (hasExplicitStep)
        {
            AppendLine($"var {stepTemp} = {step};");
            AppendLine(
                $"if ({stepTemp} == 0) throw new ArgumentOutOfRangeException(" +
                $"nameof({stepTemp}), \"Calor for-loop step must not be zero\");");
            AppendLine($"var {ascendingTemp} = {stepTemp} > 0;");
        }
        AppendLine($"var {firstTemp} = true;");
        AppendLine($"var {varName} = {fromTemp};");
        PushDeclScope();
        DeclareVarInScope(varName);
        if (_contractMode == EmitContractMode.Release)
            EmitLoopInvariants(node);
        AppendLine("while (true)");
        AppendLine("{");
        Indent();

        AppendLine($"if (!{firstTemp})");
        AppendLine("{");
        Indent();
        AppendLine("try");
        AppendLine("{");
        Indent();
        AppendLine("checked");
        AppendLine("{");
        Indent();
        AppendLine(
            hasExplicitStep
                ? $"{varName} += {stepTemp};"
                : $"{varName}++;");
        Dedent();
        AppendLine("}");
        Dedent();
        AppendLine("}");
        AppendLine("catch (OverflowException)");
        AppendLine("{");
        Indent();
        if (_contractMode == EmitContractMode.Debug)
            EmitLoopInvariants(node);
        AppendLine("break;");
        Dedent();
        AppendLine("}");
        Dedent();
        AppendLine("}");
        AppendLine("else");
        AppendLine("{");
        Indent();
        AppendLine($"{firstTemp} = false;");
        Dedent();
        AppendLine("}");
        if (_contractMode == EmitContractMode.Debug)
            EmitLoopInvariants(node);
        AppendLine(hasExplicitStep
            ? $"if (!({ascendingTemp} ? {varName} <= {toTemp} : " +
                $"{varName} >= {toTemp})) break;"
            : $"if (!({varName} <= {toTemp})) break;");

        EmitLoopBody(node);
        PopDeclScope();

        Dedent();
        AppendLine("}");
        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(WhileStatementNode node)
    {
        var condition = node.Condition.Accept(this);

        EmitLoopInvariants(node);
        AppendLine($"while ({condition})");
        AppendLine("{");
        Indent();

        PushDeclScope();
        EmitLoopBody(node);
        PopDeclScope();

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(DoWhileStatementNode node)
    {
        var condition = node.Condition.Accept(this);

        EmitLoopInvariants(node);
        AppendLine("do");
        AppendLine("{");
        Indent();

        PushDeclScope();
        EmitLoopBody(node);
        PopDeclScope();

        Dedent();
        AppendLine($"}} while ({condition});");

        return "";
    }

    public string Visit(IfStatementNode node)
    {
        if (_canonicalLiteralReturns.TryGetValue(node, out var canonicalReturn))
            return Visit(canonicalReturn);

        var frames = new Stack<(IfStatementNode Node, IReadOnlyList<StatementNode> Body,
            int Statement, int Clause, bool Mapped, bool Nested)>();
        var initialDepth = _statementDepth;

        void BeginBody(string header)
        {
            AppendLine(header);
            AppendLine("{");
            Indent();
            PushDeclScope();
        }

        BeginBody($"if ({node.Condition.Accept(this)})");
        frames.Push((node, node.ThenBody, 0, 0, false, false));
        try
        {
            while (frames.TryPop(out var frame))
            {
                if (frame.Statement < frame.Body.Count)
                {
                    var statement = frame.Body[frame.Statement];
                    frames.Push(frame with { Statement = frame.Statement + 1 });
                    if (statement is IfStatementNode nested
                        && !_canonicalLiteralReturns.ContainsKey(nested))
                    {
                        // Conditional visitors write directly; avoid recursive dispatch.
                        _statementDepth++;
                        var mapped = TryBeginLineMapping(nested);
                        BeginBody($"if ({nested.Condition.Accept(this)})");
                        frames.Push((nested, nested.ThenBody, 0, 0, mapped, true));
                    }
                    else
                    {
                        EmitStatement(statement, _emissionContext);
                    }
                    continue;
                }

                PopDeclScope();
                Dedent();
                AppendLine("}");

                if (frame.Clause < frame.Node.ElseIfClauses.Count)
                {
                    var clause = frame.Node.ElseIfClauses[frame.Clause];
                    BeginBody($"else if ({clause.Condition.Accept(this)})");
                    frames.Push(frame with
                    {
                        Body = clause.Body,
                        Statement = 0,
                        Clause = frame.Clause + 1
                    });
                }
                else if (frame.Clause == frame.Node.ElseIfClauses.Count
                    && frame.Node.ElseBody is { } elseBody)
                {
                    BeginBody("else");
                    frames.Push(frame with
                    {
                        Body = elseBody,
                        Statement = 0,
                        Clause = frame.Clause + 1
                    });
                }
                else if (frame.Nested)
                {
                    AppendLine();
                    EndLineMapping(frame.Mapped);
                    _statementDepth--;
                }
            }
        }
        finally
        {
            _statementDepth = initialDepth;
        }

        return "";
    }

    public string Visit(ElseIfClauseNode node)
    {
        var condition = node.Condition.Accept(this);
        AppendLine($"else if ({condition})");
        AppendLine("{");
        Indent();
        PushDeclScope();
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }
        PopDeclScope();
        Dedent();
        AppendLine("}");
        return "";
    }

    public string Visit(BindStatementNode node)
    {
        // Discard-await (`§B{_} §AWAIT ...`, produced by the C# converter for a
        // bare `await X();` statement): emit a plain await statement. The old
        // `var _ = await X();` form is invalid C# (CS0815) when the awaited
        // task is non-generic, and the discard is a no-op for value-returning
        // awaits too (exposed by the #771 compile gate).
        if (node.Name == "_" && node.TypeName == null && node.Initializer is AwaitExpressionNode awaitInit)
        {
            return $"{awaitInit.Accept(this)};";
        }

        var varName = SanitizeIdentifier(node.Name);
        var typeName = node.TypeName != null ? MapTypeName(node.TypeName) : "var";
        // Resolved before this bind changes any scope: the initializer is read in the old scope.
        var bindRefinement = GetBindRefinementType(node);

        // Only emit assignment (not declaration) if:
        // 1. The variable is marked as mutable (§B{~name:type})
        // 2. AND it was already declared in this scope
        // This preserves Calor's shadowing semantics (S5-S6): immutable binds in inner
        // scopes create new shadowing variables, while mutable binds reassign.
        if (node.IsMutable && IsVarDeclaredInScope(varName))
        {
            TryGetRefinementConstraint(node.Name, out var existingConstraint);
            var hasExistingIndexedBound = TryGetIndexedBound(node.Name, out _);
            RefinementConstraint? reboundConstraint = bindRefinement is null
                ? null
                : NamedRefinementConstraint(bindRefinement);
            var reboundIndexedBound = GetIndexedBoundForBinding(node);
            // Emit the initializer against the old variable contract. It may
            // itself mutate the target, so installing the rebound metadata
            // first would validate nested writes against the wrong invariant.
            var initExpr = node.Initializer?.Accept(this);
            if (existingConstraint is null && reboundConstraint != null)
            {
                SetRefinementForExistingVariable(varName, reboundConstraint);
            }
            if (!hasExistingIndexedBound && reboundIndexedBound != null)
            {
                SetIndexedBoundForExistingVariable(varName, reboundIndexedBound);
            }

            // Mutable rebind - emit assignment only
            if (initExpr != null)
            {
                var constraints = new[] { existingConstraint, reboundConstraint }
                    .Where(constraint => constraint is not null)
                    .Cast<RefinementConstraint>()
                    .Distinct()
                    .ToArray();
                var changesEstablishedConstraint = existingConstraint != null
                    && reboundConstraint != null
                    && !ReferenceEquals(
                        existingConstraint.Predicate,
                        reboundConstraint.Predicate);
                if (constraints.Length > 0
                    && (changesEstablishedConstraint
                        || ShouldEmitObligationGuard(
                            Verification.Obligations.ObligationKind.Subtype,
                            node.Span,
                            node.Name,
                            constraints)))
                {
                    return EmitCheckedRefinedAssignment(
                        varName,
                        initExpr,
                        constraints[0],
                        restoreTargetOnFailure:
                            !_outParameterNames.Contains(varName)
                            || ExpressionReferencesName(
                                node.Initializer!,
                                node.Name),
                        additionalConstraints: constraints.Skip(1).ToArray());
                }
                return $"{varName} = {initExpr};";
            }
            return "";
        }

        DeclareVarInScope(varName);
        if (bindRefinement != null)
        {
            DeclareRefinementInScope(varName, NamedRefinementConstraint(bindRefinement));
        }
        else
        {
            DeclareRefinementInScope(varName, null);
        }
        DeclareIndexedBoundInScope(varName, GetIndexedBoundForBinding(node));

        if (node.Initializer != null)
        {
            var initExpr = node.Initializer.Accept(this);
            if (initExpr == "default")
                initExpr = DefaultFor(typeName);
            return $"{typeName} {varName} = {initExpr};";
        }

        // No initializer - need explicit type
        if (node.TypeName == null)
        {
            typeName = "int"; // Default to int
        }
        return $"{typeName} {varName} = {DefaultFor(typeName)};";
    }

    /// <summary>
    /// #1574 item 4: a binding that starts at <c>default</c> (an uninitialized local, a lowered
    /// <c>out string s</c>) has no value yet, as in the original C#. For a type that may be a
    /// non-nullable reference type, <c>default!</c> states that, so the generated C# does not
    /// raise CS8600. Built-in value types and nullable types keep a plain <c>default</c>.
    /// </summary>
    private static string DefaultFor(string csharpType)
        => csharpType.EndsWith('?') || csharpType is "var" or "int" or "long" or "short" or "byte" or "sbyte"
            or "uint" or "ulong" or "ushort" or "char" or "bool" or "float" or "double" or "decimal"
            or "nint" or "nuint"
            ? "default" : "default!";

    private static bool ExpressionReferencesName(
        ExpressionNode expression,
        string name)
    {
        if (expression is ReferenceNode reference
            && string.Equals(reference.Name, name, StringComparison.Ordinal))
        {
            return true;
        }

        return Calor.Compiler.Analysis.RecursiveAstWalker
            .GetAllChildren(expression)
            .OfType<ReferenceNode>()
            .Any(reference =>
                string.Equals(reference.Name, name, StringComparison.Ordinal));
    }

    public string Visit(BinaryOperationNode node)
    {
        var expression = EmitBinaryOperation(node);
        return node.Operator is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
            ? $"{_overflowContext}({expression})"
            : expression;
    }

    private string EmitBinaryOperation(BinaryOperationNode node)
    {
        // C# definite assignment recognizes the pattern itself, not `pattern == true`.
        if (TryUnwrapPatternComparison(node, out var patternOperand, out var negated))
        {
            var pattern = patternOperand.Accept(this);
            return negated ? $"!({pattern})" : $"({pattern})";
        }
        var left = node.Left.Accept(this);
        var previousShadowDepth = _postconditionResultShadowDepth;
        if (node.Operator is BinaryOperator.And or BinaryOperator.Or
            && ExpressionBindsPatternName(
                node.Left,
                "result",
                whenTruth: node.Operator == BinaryOperator.And))
        {
            _postconditionResultShadowDepth++;
        }

        string right;
        try
        {
            right = node.Right.Accept(this);
        }
        finally
        {
            _postconditionResultShadowDepth = previousShadowDepth;
        }

        // Special handling for Power operator (use Math.Pow)
        if (node.Operator == BinaryOperator.Power)
        {
            return $"Math.Pow({left}, {right})";
        }

        var op = node.Operator.ToCSharpOperator();
        var parentPrecedence = GetPrecedence(node.Operator);

        if (GetOperandPrecedence(node.Left) < parentPrecedence)
            left = $"({left})";
        if (GetOperandPrecedence(node.Right) <= parentPrecedence)
            right = $"({right})";

        return $"{left} {op} {right}";
    }

    public string Visit(OverflowContextExpressionNode node)
    {
        var previous = _overflowContext;
        _overflowContext = node.IsChecked ? "checked" : "unchecked";
        try
        {
            return $"{_overflowContext}({node.Operand.Accept(this)})";
        }
        finally
        {
            _overflowContext = previous;
        }
    }

    public string Visit(UnaryOperationNode node)
    {
        var expression = EmitUnaryOperation(node);
        return node.Operator is UnaryOperator.Negate or UnaryOperator.PreIncrement
            or UnaryOperator.PreDecrement or UnaryOperator.PostIncrement or UnaryOperator.PostDecrement
            ? $"{_overflowContext}({expression})"
            : expression;
    }

    private string EmitUnaryOperation(UnaryOperationNode node)
    {
        if (node.Operator is UnaryOperator.PreIncrement
                or UnaryOperator.PreDecrement
                or UnaryOperator.PostIncrement
                or UnaryOperator.PostDecrement
            && node.Operand is ReferenceNode refinedTarget
            && TryGetRefinementConstraint(
                refinedTarget.Name,
                out var refinementConstraint))
        {
            var valueName = SanitizeIdentifier(refinedTarget.Name);
            var operation = node.Operator is UnaryOperator.PostIncrement
                    or UnaryOperator.PostDecrement
                ? $"{valueName}{node.Operator.ToCSharpOperator()}"
                : $"{node.Operator.ToCSharpOperator()}{valueName}";
            if (!ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.Subtype,
                node.Span,
                refinedTarget.Name,
                [refinementConstraint]))
            {
                return operation;
            }

            var mutationId = _mutationGuardCounter++;
            var candidateName = $"__mutationCandidate{mutationId}";
            var operationResultName = $"__mutationOperation{mutationId}";
            var condition = EmitRefinementCondition(
                refinementConstraint.Predicate,
                candidateName);
            var candidateOperation =
                node.Operator is UnaryOperator.PostIncrement or UnaryOperator.PostDecrement
                    ? $"{candidateName}{node.Operator.ToCSharpOperator()}"
                    : $"{node.Operator.ToCSharpOperator()}{candidateName}";
            var candidateCapture = $"{valueName} is var {candidateName}"
                + $" && ({candidateOperation}) is var {operationResultName}"
                + $" && ({condition})";
            if (node.Operator is UnaryOperator.PostIncrement or UnaryOperator.PostDecrement)
            {
                var originalName = $"__mutationOriginal{mutationId}";
                return $"({valueName} is var {originalName}"
                    + $" && {candidateCapture}"
                    + $" ? (({valueName} = {candidateName}), {originalName}).Item2"
                    + " : throw new ArgumentOutOfRangeException("
                    + $"nameof({valueName}), \"Value violates {refinementConstraint.Description}\"))";
            }

            return $"({candidateCapture}"
                + $" ? {valueName} = {candidateName}"
                + " : throw new ArgumentOutOfRangeException("
                + $"nameof({valueName}), \"Value violates {refinementConstraint.Description}\"))";
        }

        if (node.Operator is UnaryOperator.PreIncrement
                or UnaryOperator.PreDecrement
                or UnaryOperator.PostIncrement
                or UnaryOperator.PostDecrement
            && node.Operand is ArrayAccessNode indexedOperand
            && indexedOperand.Array is ReferenceNode reference
            && TryGetIndexedBound(reference.Name, out var logicalLength))
        {
            var array = indexedOperand.Array.Accept(this);
            var index = indexedOperand.Index.Accept(this);
            var indexedOp = node.Operator.ToCSharpOperator();
            string Apply(string guardedIndex) =>
                node.Operator is UnaryOperator.PostIncrement or UnaryOperator.PostDecrement
                    ? $"{array}[{guardedIndex}]{indexedOp}"
                    : $"{indexedOp}{array}[{guardedIndex}]";

            if (IsMissingIndexedWitness(logicalLength, out var missingWitness))
            {
                return $"(false ? {Apply(index)} : throw new InvalidOperationException("
                    + $"\"Indexed-type size witness '{missingWitness}' is unavailable\"))";
            }
            if (!ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.IndexBounds,
                indexedOperand.Span,
                reference.Name))
            {
                return Apply(index);
            }

            var guardedIndex = $"__calorIndex{_indexGuardCounter++}";
            return $"(({index}) is var {guardedIndex}"
                + $" && {guardedIndex} >= 0"
                + $" && {guardedIndex} < {SanitizeIdentifier(logicalLength)}"
                + $" ? {Apply(guardedIndex)}"
                + " : throw new IndexOutOfRangeException("
                + "\"Indexed-type bound violated\"))";
        }

        var operand = node.Operand.Accept(this);
        var op = node.Operator.ToCSharpOperator();
        // Preserve both precedence and token boundaries: -(-x) must not become --x.
        var needsParens = !IsAtomicOperand(node.Operand) || operand.StartsWith('-');
        if (node.Operator is UnaryOperator.PostIncrement or UnaryOperator.PostDecrement)
            return needsParens ? $"({operand}){op}" : $"{operand}{op}";
        return needsParens ? $"{op}({operand})" : $"{op}{operand}";
    }

    private static bool IsAtomicOperand(ExpressionNode expression) =>
        expression is ReferenceNode or IntLiteralNode or FloatLiteralNode
            or BoolLiteralNode or StringLiteralNode or DecimalLiteralNode or SelfRefNode
            or ThisExpressionNode or BaseExpressionNode or NewExpressionNode
            or CallExpressionNode or ExpressionCallNode or FieldAccessNode
            or NullConditionalNode or ArrayAccessNode or MultiDimArrayAccessNode
            or StringOperationNode
            or CharOperationNode { Operation: not (CharOp.CharCode or CharOp.CharFromCode) };

    private bool TryUnwrapPatternComparison(
        BinaryOperationNode node, out ExpressionNode operand, out bool negated)
    {
        operand = node;
        negated = false;
        if (node.Operator is not (BinaryOperator.Equal or BinaryOperator.NotEqual))
            return false;
        BoolLiteralNode? literal;
        if (node.Right is BoolLiteralNode right)
        {
            literal = right;
            operand = node.Left;
        }
        else if (node.Left is BoolLiteralNode left)
        {
            literal = left;
            operand = node.Right;
        }
        else
            return false;

        if (!DescendantsAndSelf(operand).Any(child => child is IsPatternNode)
            || !IsBooleanPatternExpression(operand))
            return false;
        negated = literal.Value != (node.Operator == BinaryOperator.Equal);
        return true;
    }

    private bool IsBooleanPatternExpression(ExpressionNode expression)
    {
        IReadOnlyDictionary<string, string> types = _contractExpressionDepth > 0
            ? _parameterTypes : ImmutableDictionary<string, string>.Empty;
        if (_postconditionResultIdentifier != null && _postconditionResultShadowDepth == 0)
        {
            types = new Dictionary<string, string>(types, StringComparer.Ordinal)
            {
                ["result"] = _currentReturnValueType ?? ""
            };
        }
        return GetBuiltinExpressionKind(expression, types) == PrimitiveExpressionKind.Boolean;
    }

    private enum PrimitiveExpressionKind { Unknown, Boolean, Numeric, String, Reference, Null }

    private PrimitiveExpressionKind GetBuiltinExpressionKind(
        ExpressionNode expression, IReadOnlyDictionary<string, string> types)
    {
        if (GetLiteralTypeName(expression) is { } literalType)
            return GetPrimitiveExpressionKind(literalType);
        if (expression is ReferenceNode { IsNullLiteral: true })
            return PrimitiveExpressionKind.Null;
        if (IsStableLengthAccess(expression, types, out _))
            return PrimitiveExpressionKind.Numeric;
        if (expression is ReferenceNode reference)
            return GetPrimitiveExpressionKind(GetKnownReferenceType(reference.Name, types));
        if (expression is TypeOperationNode { Operation: TypeOp.Cast } cast)
            return GetPrimitiveExpressionKind(MapTypeName(cast.TargetType));
        if (expression is ArrayAccessNode { Array: ReferenceNode array })
        {
            var arrayType = GetKnownReferenceType(array.Name, types)?.TrimEnd('?');
            if (arrayType == "string")
                return PrimitiveExpressionKind.Numeric;
            if (arrayType != null && IsArrayType(arrayType))
                return GetPrimitiveExpressionKind(arrayType[..arrayType.LastIndexOf('[')]);
        }
        if (expression is MultiDimArrayAccessNode { Array: ReferenceNode matrix } access)
        {
            var arrayType = GetKnownReferenceType(matrix.Name, types)?.TrimEnd('?');
            if (arrayType is not null
                && Binding.TypeIdentity.TrySplitNativeArray(arrayType, out var element, out var rank)
                && rank == access.Indices.Count)
                return GetPrimitiveExpressionKind(element);
        }
        if (expression is ImplicationExpressionNode implication)
            return GetBuiltinExpressionKind(implication.Antecedent, types) == PrimitiveExpressionKind.Boolean
                && GetBuiltinExpressionKind(implication.Consequent, types) == PrimitiveExpressionKind.Boolean
                ? PrimitiveExpressionKind.Boolean : PrimitiveExpressionKind.Unknown;
        if (expression is IsPatternNode)
            return PrimitiveExpressionKind.Boolean;
        if (expression is UnaryOperationNode { Operator: UnaryOperator.Not } unary)
            return GetBuiltinExpressionKind(unary.Operand, types) == PrimitiveExpressionKind.Boolean
                ? PrimitiveExpressionKind.Boolean : PrimitiveExpressionKind.Unknown;
        if (expression is UnaryOperationNode { Operator: UnaryOperator.Negate or UnaryOperator.BitwiseNot } numericUnary)
            return GetBuiltinExpressionKind(numericUnary.Operand, types) == PrimitiveExpressionKind.Numeric
                ? PrimitiveExpressionKind.Numeric : PrimitiveExpressionKind.Unknown;
        if (expression is not BinaryOperationNode binary)
            return PrimitiveExpressionKind.Unknown;
        if (binary.Operator == BinaryOperator.Power)
            return PrimitiveExpressionKind.Unknown;

        var left = GetBuiltinExpressionKind(binary.Left, types);
        var rightTypes = types;
        if (binary.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            var scopedTypes = new Dictionary<string, string>(types, StringComparer.Ordinal);
            foreach (var pattern in DescendantsAndSelf(binary.Left).OfType<IsPatternNode>())
            {
                if (pattern.VariableName is { } name
                    && ExpressionBindsPatternName(binary.Left, name, binary.Operator == BinaryOperator.And))
                    scopedTypes[name] = TypeMapper.CalorToCSharp(pattern.TargetType);
            }
            rightTypes = scopedTypes;
        }
        var right = GetBuiltinExpressionKind(binary.Right, rightTypes);
        if (binary.Operator is BinaryOperator.And or BinaryOperator.Or)
            return left == PrimitiveExpressionKind.Boolean && right == PrimitiveExpressionKind.Boolean
                ? PrimitiveExpressionKind.Boolean : PrimitiveExpressionKind.Unknown;
        var numericOperands = left == PrimitiveExpressionKind.Numeric && right == PrimitiveExpressionKind.Numeric;
        if (binary.Operator is BinaryOperator.Equal or BinaryOperator.NotEqual)
            return numericOperands || left == right && left is PrimitiveExpressionKind.Boolean or PrimitiveExpressionKind.String
                || left is PrimitiveExpressionKind.Reference or PrimitiveExpressionKind.String or PrimitiveExpressionKind.Null
                    && right is PrimitiveExpressionKind.Reference or PrimitiveExpressionKind.String or PrimitiveExpressionKind.Null
                ? PrimitiveExpressionKind.Boolean : PrimitiveExpressionKind.Unknown;
        if (binary.Operator is BinaryOperator.LessThan or BinaryOperator.LessOrEqual
            or BinaryOperator.GreaterThan or BinaryOperator.GreaterOrEqual)
            return numericOperands ? PrimitiveExpressionKind.Boolean : PrimitiveExpressionKind.Unknown;
        return numericOperands ? PrimitiveExpressionKind.Numeric : PrimitiveExpressionKind.Unknown;
    }

    private static PrimitiveExpressionKind GetPrimitiveExpressionKind(string? type) => type switch
    {
        "bool" => PrimitiveExpressionKind.Boolean,
        "string" => PrimitiveExpressionKind.String,
        "object" => PrimitiveExpressionKind.Reference,
        "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong"
            or "float" or "double" or "decimal" or "char" => PrimitiveExpressionKind.Numeric,
        { } value when IsArrayType(value)
            || value.EndsWith('?') && GetPrimitiveExpressionKind(value[..^1]) != PrimitiveExpressionKind.Unknown
            => PrimitiveExpressionKind.Reference,
        _ => PrimitiveExpressionKind.Unknown
    };

    private string? GetKnownReferenceType(string name, IReadOnlyDictionary<string, string> types)
    {
        if (types.TryGetValue(name, out var type))
            return type;
        if (IsVarDeclaredInScope(SanitizeIdentifier(name)) || _currentClassName == null)
            return null;
        var classes = _moduleClasses.SelectMany(DescendantsAndSelf).OfType<ClassDefinitionNode>()
            .Distinct(ReferenceEqualityComparer.Instance).ToArray();
        var className = _currentClassName;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (className != null && visited.Add(className))
        {
            var matches = classes.OfType<ClassDefinitionNode>().Where(candidate => candidate.Name == className).ToArray();
            if (matches.Length != 1)
                return null;
            var current = matches[0];
            var property = current.Properties.FirstOrDefault(candidate => candidate.Name == name);
            if (property != null)
                return MapTypeName(property.TypeName);
            var field = current.Fields.FirstOrDefault(candidate => candidate.Name == name);
            if (field != null)
                return MapTypeName(field.TypeName);
            className = current.BaseClass;
        }
        return null;
    }

    private static bool IsArrayType(string type)
    {
        var bracket = type.LastIndexOf('[');
        return bracket > 0 && type.EndsWith(']') && type[(bracket + 1)..^1].All(character => character == ',');
    }

    private static bool IsStableLengthAccess(ExpressionNode expression, IReadOnlyDictionary<string, string> types, out string name)
    {
        name = expression switch
        {
            FieldAccessNode { FieldName: "Length", Target: ReferenceNode target } => target.Name,
            ReferenceNode reference when reference.Name.EndsWith(".Length", StringComparison.Ordinal)
                => reference.Name[..^7],
            _ => ""
        };
        if (!types.TryGetValue(name, out var type))
            return false;
        type = type.TrimEnd('?');
        return type == "string" || IsArrayType(type);
    }

    private string EmitGroupedOperand(ExpressionNode expression)
    {
        var text = expression.Accept(this);
        return IsAtomicOperand(expression) ? text : $"({text})";
    }

    private static int GetOperandPrecedence(ExpressionNode expression) => expression switch
    {
        BinaryOperationNode binary => GetPrecedence(binary.Operator),
        NullCoalesceNode => 2,
        IsPatternNode => 9,
        TypeOperationNode { Operation: TypeOp.Is or TypeOp.As } => 9,
        RawCSharpExpressionNode or LambdaExpressionNode or ThrowExpressionNode => 1,
        // Remaining emitters produce primary/unary expressions or explicit groups.
        _ => 14
    };

    /// <summary>
    /// Returns C# operator precedence (higher = binds tighter).
    /// Based on C# specification operator precedence table.
    /// </summary>
    private static int GetPrecedence(BinaryOperator op)
    {
        return op switch
        {
            BinaryOperator.Power => 13,
            BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Modulo => 12,
            BinaryOperator.Add or BinaryOperator.Subtract => 11,
            BinaryOperator.LeftShift or BinaryOperator.RightShift => 10,
            BinaryOperator.LessThan or BinaryOperator.LessOrEqual
                or BinaryOperator.GreaterThan or BinaryOperator.GreaterOrEqual => 9,
            BinaryOperator.Equal or BinaryOperator.NotEqual => 8,
            BinaryOperator.BitwiseAnd => 7,
            BinaryOperator.BitwiseXor => 6,
            BinaryOperator.BitwiseOr => 5,
            BinaryOperator.And => 4,
            BinaryOperator.Or => 3,
            _ => 1
        };
    }

    public string Visit(PrintStatementNode node)
    {
        var expr = node.Expression.Accept(this);
        var method = node.IsWriteLine ? "Console.WriteLine" : "Console.Write";
        return $"{method}({expr});";
    }

    public string Visit(ContinueStatementNode node)
    {
        if (_redirectContinue)
            return $"goto {_continueLabel ??= ReserveGeneratedIdentifier("__calorContinue")};";
        return "continue;";
    }

    public string Visit(BreakStatementNode node)
    {
        return "break;";
    }

    public string Visit(GotoStatementNode node)
    {
        if (node.CaseLabel != null)
            return $"goto case {node.CaseLabel.Accept(this)};";
        if (node.IsDefault)
            return "goto default;";
        return $"goto {SanitizeIdentifier(node.Label)};";
    }

    public string Visit(LabelStatementNode node)
    {
        return $"{SanitizeIdentifier(node.Label)}:;";
    }

    public string Visit(YieldReturnStatementNode node)
    {
        if (node.Expression == null)
        {
            throw new InvalidOperationException(
                "A valueless yield is invalid. Use 'yield break'.");
        }
        var expr = node.Expression.Accept(this);
        if (_currentYieldRefinement != null
            && _refinementTypes.TryGetValue(
                _currentYieldRefinement,
                out var refinementType)
            && ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.RefinementReturn))
        {
            var resultName = $"__refinedYield{_inlineReturnGuardCounter++}";
            var condition = EmitRefinementCondition(
                GetEffectiveRefinementPredicate(refinementType),
                resultName);
            var continuationIndent = Environment.NewLine
                + new string(' ', _emissionContext.IndentLevel * 4);
            return $"var {resultName} = {expr};"
                + continuationIndent
                + $"if (!({condition})) throw new InvalidOperationException("
                + $"\"Yielded value violates refinement type '{refinementType.Name}'\");"
                + continuationIndent
                + $"yield return {resultName};";
        }

        return $"yield return {expr};";
    }

    public string Visit(YieldBreakStatementNode node)
    {
        return "yield break;";
    }

    // Phase 3: Type System

    public string Visit(RecordDefinitionNode node)
    {
        EmitDocComment(node);
        AppendLine($"public record {SanitizeIdentifier(node.Name)}(");
        Indent();

        for (int i = 0; i < node.Fields.Count; i++)
        {
            var field = node.Fields[i];
            var typeName = MapTypeName(field.TypeName);
            var fieldName = SanitizeIdentifier(field.Name);
            var comma = i < node.Fields.Count - 1 ? "," : "";
            AppendLine($"{typeName} {fieldName}{comma}");
        }

        Dedent();
        AppendLine(");");

        return "";
    }

    public string Visit(FieldDefinitionNode node)
    {
        var defaultValue = node.DefaultValue is null ? "" : $" = {node.DefaultValue.Accept(this)}";
        return $"{MapTypeName(node.TypeName)} {SanitizeIdentifier(node.Name)}{defaultValue}";
    }

    public string Visit(UnionTypeDefinitionNode node)
    {
        if (AnnotateSource is null && !SupportsUnions)
        {
            EmissionDiagnostics.ReportError(node.IdentifierSpan, Diagnostics.DiagnosticCode.UnionEmissionUnsupported,
                $"Union '{node.Name}' requires C# 15 or later. Set LangVersion or pass --language-version 15; " +
                "older targets cannot represent the union by redeclaring its existing case types.");
            return "";
        }

        AppendLine($"public union {SanitizeIdentifier(node.Name)}({string.Join(", ", node.Variants.Select(Visit))});");
        return "";
    }

    public string Visit(VariantDefinitionNode node) => MapTypeName(node.Name);

    public string Visit(TypeReferenceNode node)
    {
        var typeName = MapTypeName(node.Name);
        return node.TypeArguments.Count == 0
            ? typeName
            : $"{typeName}<{string.Join(", ", node.TypeArguments.Select(Visit))}>";
    }

    public string Visit(EnumDefinitionNode node)
    {
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        // Generate C# enum with optional underlying type
        var typeName = SanitizeIdentifier(node.Name);
        var baseType = node.UnderlyingType != null
            ? $" : {MapTypeName(node.UnderlyingType)}"
            : "";

        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "internal"
        };

        AppendLine($"{visibility} enum {typeName}{baseType}");
        AppendLine("{");
        Indent();

        foreach (var member in node.Members)
        {
            Visit(member);
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(EnumMemberNode node)
    {
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);
        var memberName = SanitizeIdentifier(node.Name);
        var value = node.Value != null ? $" = {node.Value}" : "";
        AppendLine($"{memberName}{value},");
        return "";
    }

    public string Visit(EnumExtensionNode node)
    {
        // Generate a static extension class for the enum
        var enumName = SanitizeIdentifier(node.EnumName);
        var className = $"{enumName}Extensions";

        AppendLine($"public static class {className}");
        AppendLine("{");
        Indent();

        foreach (var method in node.Methods)
        {
            EmitExtensionMethod(method, enumName);
            AppendLine();
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    /// <summary>
    /// Emits an extension method for an enum.
    /// The first parameter with the enum type becomes the 'this' parameter.
    /// </summary>
    private void EmitExtensionMethod(FunctionNode method, string enumName)
    {
        // Track current function ID for contract emission
        _currentFunctionId = method.Id;
        _currentPostconditionIndex = 0;
        ResetDeclScopes(method.Parameters, method);

        // Emit extended metadata as documentation comments
        foreach (var issue in method.Issues)
        {
            AppendLine(Visit(issue));
        }
        if (method.Deprecated != null)
        {
            AppendLine(Visit(method.Deprecated));
        }

        var visibility = method.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "public"
        };

        var returnType = method.Output?.TypeName ?? "void";
        var isIterator = ContainsYieldStatements(method.Body);
        var returnShape = GetCallableReturnShape(
            returnType,
            method.IsAsync,
            isIterator,
            method.TypeParameters.Select(parameter => parameter.Name));
        var hasReturnRefinement = _refinementTypes.ContainsKey(returnType);
        var previousYieldRefinement = _currentYieldRefinement;
        _currentYieldRefinement = hasReturnRefinement && isIterator
            ? returnType
            : null;
        _inlineReturnGuardCounter = 0;

        // Find the 'self' parameter (the one with the enum type) and make it the 'this' parameter
        var selfParam = method.Parameters.FirstOrDefault(p =>
            p.TypeName.Equals(enumName, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Equals("self", StringComparison.OrdinalIgnoreCase));

        var parameters = new List<string>();
        var hasThisParam = false;

        foreach (var p in method.Parameters)
        {
            var paramType = MapTypeName(p.TypeName);
            var paramName = SanitizeIdentifier(p.Name);

            if (p == selfParam && !hasThisParam)
            {
                // This is the extension method 'this' parameter
                parameters.Add($"this {paramType} {paramName}");
                hasThisParam = true;
            }
            else
            {
                parameters.Add($"{paramType} {paramName}");
            }
        }

        var paramString = string.Join(", ", parameters);
        var methodName = SanitizeIdentifier(method.Name);
        EnsureDefaultConstraintsLegal(
            method.TypeParameters,
            isLegal: false,
            owner: "an enum extension method");

        // Build type parameters if present
        var typeParams = "";
        var whereClause = "";
        if (method.TypeParameters.Count > 0)
        {
            typeParams = "<" + string.Join(", ", method.TypeParameters.Select(
                tp => EmitTypeParameter(tp, allowVariance: false, owner: "a method"))) + ">";

            var whereClauses = new List<string>();
            foreach (var tp in method.TypeParameters)
            {
                if (tp.Constraints.Count > 0)
                {
                    var constraints = string.Join(", ", tp.Constraints.Select(c => EmitConstraint(c)));
                    whereClauses.Add(
                        $"where {SanitizeSingleIdentifier(tp.Name)} : {constraints}");
                }
            }
            if (whereClauses.Count > 0)
            {
                whereClause = " " + string.Join(" ", whereClauses);
            }
        }

        var asyncKeyword = method.IsAsync ? "async " : "";

        AppendLine($"{visibility} static {asyncKeyword}{returnShape.DeclarationType} {methodName}{typeParams}({paramString}){whereClause}");
        AppendLine("{");
        Indent();

        // Emit preconditions
        foreach (var requires in method.Preconditions)
        {
            var check = Visit(requires);
            AppendLine(check);
        }
        EmitRefinementParameterGuards(method.Parameters);

        EmitCallableBody(
            method.Body,
            method.Parameters,
            method.TypeParameters,
            method.Postconditions
                .Select(postcondition => new PostconditionEmission(postcondition))
                .ToArray(),
            method.Name,
            method.Span,
            returnShape,
            returnType,
            isIterator);

        Dedent();
        AppendLine("}");
        _currentYieldRefinement = previousYieldRefinement;
    }

    public string Visit(RecordCreationNode node)
    {
        var typeName = MapTypeName(node.TypeName);
        var fields = string.Join(", ", node.Fields.Select(f =>
            $"{SanitizeSingleIdentifier(f.FieldName)}: {f.Value.Accept(this)}"));
        return $"new {typeName}({fields})";
    }

    public string Visit(FieldAssignmentNode node)
        => $"{SanitizeSingleIdentifier(node.FieldName)}: {node.Value.Accept(this)}";

    public string Visit(FieldAccessNode node)
    {
        var target = node.Target is ReferenceNode { IsVerbatim: false } reference
            && SyntaxFactory.ParseTypeName(reference.Name) is PredefinedTypeSyntax
                ? reference.Name : EmitGroupedOperand(node.Target);
        // A negative literal is atomic as an operand but not as a receiver:
        // `-1.ToString()` binds as `-(1.ToString())`.
        if (target.StartsWith('-'))
            target = $"({target})";
        var fieldName = SanitizeIdentifier(node.FieldName);
        return $"{target}.{fieldName}";
    }

    private string EmitTypedExpression(ExpressionNode expression, string? expectedType)
    {
        var typeSyntax = expectedType == null ? null : SyntaxFactory.ParseTypeName(expectedType);
        if (typeSyntax is NullableTypeSyntax nullable)
            typeSyntax = nullable.ElementType;
        var generic = typeSyntax switch
        {
            GenericNameSyntax name => name,
            QualifiedNameSyntax { Right: GenericNameSyntax name } => name,
            _ => null
        };
        if (expression is LambdaExpressionNode lambda
            && generic is { Identifier.ValueText: "Func" }
            && generic.TypeArgumentList.Arguments.Count > 0)
            return EmitLambda(lambda, generic.TypeArgumentList.Arguments[^1].ToString());
        return expression switch
        {
            ConditionalExpressionNode conditional =>
                EmitConditionalExpression(conditional, expectedType),
            _ => expression.Accept(this)
        };
    }

    private static bool IsSupportedMatchExpressionArm(MatchCaseNode arm) =>
        arm.Body is [ReturnStatementNode { Expression: not null }];

    private static void ReportUnsupportedMatchExpressionArm(
        MatchCaseNode arm, Diagnostics.DiagnosticBag diagnostics) =>
        diagnostics.ReportError(arm.Span, Diagnostics.DiagnosticCode.ExpressionMatchBlockUnsupported,
            "Expression-match arms must contain exactly one value-return expression. "
            + "Multi-statement, empty, and valueless arms are not supported; use a statement match instead.");

    internal static void ValidateMatchExpressions(AstNode node, Diagnostics.DiagnosticBag diagnostics)
    {
        if (node is MatchExpressionNode match)
            foreach (var arm in match.Cases.Where(arm => !IsSupportedMatchExpressionArm(arm)))
                ReportUnsupportedMatchExpressionArm(arm, diagnostics);
        if (node is LocalFunctionStatementNode local) // a leaf for the walker (#847)
            ValidateMatchExpressions(local.Function, diagnostics);
        foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(node))
            ValidateMatchExpressions(child, diagnostics);
    }

    public string Visit(MatchExpressionNode node)
    {
        var unsupportedArms = node.Cases.Where(arm => !IsSupportedMatchExpressionArm(arm)).ToArray();
        if (unsupportedArms.Length > 0)
        {
            foreach (var arm in unsupportedArms)
                ReportUnsupportedMatchExpressionArm(arm, EmissionDiagnostics);
            return "throw new System.NotSupportedException(\"Expression-match block arms are unsupported\")";
        }

        // Generate as switch expression
        var target = node.Target.Accept(this);
        var sb = new System.Text.StringBuilder();
        sb.Append($"({target}) switch {{ ");

        for (int i = 0; i < node.Cases.Count; i++)
        {
            var matchCase = node.Cases[i];
            var pattern = EmitPattern(matchCase.Pattern);
            var previousShadowDepth = _postconditionResultShadowDepth;
            if (PatternBindsName(matchCase.Pattern, "result"))
            {
                _postconditionResultShadowDepth++;
            }

            try
            {
                // Emit guard clause if present
                var guard = matchCase.Guard != null ? $" when {matchCase.Guard.Accept(this)}" : "";

                var body = ((ReturnStatementNode)matchCase.Body[0]).Expression!.Accept(this);
                sb.Append($"{pattern}{guard} => {body}");
                if (i < node.Cases.Count - 1) sb.Append(", ");
            }
            finally
            {
                _postconditionResultShadowDepth = previousShadowDepth;
            }
        }

        sb.Append(" }");
        return sb.ToString();
    }

    public string Visit(MatchStatementNode node)
    {
        var target = node.Target.Accept(this);

        AppendLine($"switch ({target})");
        AppendLine("{");
        Indent();

        foreach (var matchCase in node.Cases)
        {
            var previousShadowDepth = _postconditionResultShadowDepth;
            if (PatternBindsName(matchCase.Pattern, "result"))
            {
                _postconditionResultShadowDepth++;
            }

            try
            {
                var guard = matchCase.Guard != null
                    ? $" when {matchCase.Guard.Accept(this)}"
                    : "";
                if (matchCase.Pattern is WildcardPatternNode
                    && matchCase.Guard == null)
                {
                    AppendLine("default:");
                }
                else
                {
                    var pattern = EmitPattern(matchCase.Pattern);
                    AppendLine($"case {pattern}{guard}:");
                }
                AppendLine("{");
                Indent();

                PushDeclScope();
                foreach (var stmt in matchCase.Body)
                {
                    EmitStatement(stmt, _emissionContext);
                }
                PopDeclScope();

                AppendLine("break;");
                Dedent();
                AppendLine("}");
            }
            finally
            {
                _postconditionResultShadowDepth = previousShadowDepth;
            }
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    private string EmitPattern(PatternNode pattern)
    {
        return pattern switch
        {
            WildcardPatternNode => "_",
            VariablePatternNode vp => vp.Name.Contains('.')
                ? SanitizeIdentifier(vp.Name)
                : $"var {SanitizeIdentifier(vp.Name)}",
            VarPatternNode varP => $"var {SanitizeIdentifier(varP.Name)}",
            TypePatternNode tp => Visit(tp),
            LiteralPatternNode lp => lp.Literal.Accept(this),
            RelationalPatternNode rp => Visit(rp),
            PropertyPatternNode pp => Visit(pp),
            PositionalPatternNode pos => Visit(pos),
            ConstantPatternNode cp => cp.Value.Accept(this),
            ListPatternNode lp => Visit(lp),
            NegatedPatternNode np => $"not {EmitPatternOperand(np.Inner, 3)}",
            OrPatternNode orp => $"{EmitPatternOperand(orp.Left, 1)} or {EmitPatternOperand(orp.Right, 1)}",
            AndPatternNode andp => $"{EmitPatternOperand(andp.Left, 2)} and {EmitPatternOperand(andp.Right, 2)}",
            // #774: no silent wildcard fallback — an unhandled pattern node would
            // broaden the arm to match everything. Fail loud instead.
            _ => throw new ArgumentOutOfRangeException(nameof(pattern),
                $"Unhandled pattern node in C# emitter: {pattern.GetType().Name}")
        };
    }

    private string EmitPatternOperand(PatternNode pattern, int parentPrecedence)
    {
        var precedence = pattern switch
        {
            OrPatternNode => 1,
            AndPatternNode => 2,
            NegatedPatternNode => 3,
            _ => 4
        };
        var text = EmitPattern(pattern);
        return precedence < parentPrecedence ? $"({text})" : text;
    }

    public string Visit(MatchCaseNode node)
    {
        var pattern = EmitPattern(node.Pattern);
        // For match statement context, case is emitted as part of switch
        return pattern;
    }

    public string Visit(WildcardPatternNode node) => "_";

    public string Visit(VariablePatternNode node) => node.Name.Contains('.')
        ? SanitizeIdentifier(node.Name)
        : $"var {SanitizeIdentifier(node.Name)}";

    public string Visit(LiteralPatternNode node) => node.Literal.Accept(this);

    public string Visit(TypePatternNode node)
        => node.BindingName is { } name
            ? $"{MapTypeName(node.TypeName)} {SanitizeIdentifier(name)}"
            : MapTypeName(node.TypeName);

    private string EmitContractExpression(ExpressionNode expression)
    {
        _contractExpressionDepth++;
        try
        {
            return expression.Accept(this);
        }
        finally
        {
            _contractExpressionDepth--;
        }
    }

    public string Visit(RequiresNode node)
    {
        // Off mode: no contract checks
        if (_contractMode == EmitContractMode.Off)
        {
            return ""; // No check emitted
        }

        RequireNamespace("Calor.Runtime");
        var condition = EmitContractExpression(node.Condition);
        var functionId = _currentFunctionId ?? "unknown";

        // Precondition guards are NEVER elided on verification results (#755, guarantees
        // plan D-G1.2): the verifier's precondition "Proven" is a satisfiability result
        // (∃ an input meeting it), not validity (∀ inputs meet it) — a caller can still
        // violate the precondition, so the runtime check is the contract. Only a genuine
        // ∀-proof could justify elision, and preconditions have none by construction.

        // Release mode: lean exception
        if (_contractMode == EmitContractMode.Release)
        {
            return $"if (!({condition})) throw new Calor.Runtime.ContractViolationException(\"{EscapeString(functionId)}\", Calor.Runtime.ContractKind.Requires);";
        }

        // Debug mode: full details
        var message = node.Message != null
            ? EscapeString(node.Message)
            : $"Precondition failed: {EscapeString(condition)}";
        var sourceFile = _currentFilePath != null ? $"\"{EscapeString(_currentFilePath)}\"" : "null";

        return $"if (!({condition})) throw new Calor.Runtime.ContractViolationException(" +
               $"\"{message}\", " +
               $"\"{EscapeString(functionId)}\", " +
               $"Calor.Runtime.ContractKind.Requires, " +
               $"startOffset: {node.Span.Start}, " +
               $"length: {node.Span.Length}, " +
               $"sourceFile: {sourceFile}, " +
               $"line: {node.Span.Line}, " +
               $"column: {node.Span.Column}, " +
               $"condition: \"{EscapeString(condition)}\");";
    }

    public string Visit(EnsuresNode node)
    {
        // Off mode: no contract checks
        if (_contractMode == EmitContractMode.Off)
        {
            _currentPostconditionIndex++;
            return ""; // No check emitted
        }

        RequireNamespace("Calor.Runtime");
        var condition = EmitContractExpression(node.Condition);
        var functionId = _currentFunctionId ?? "unknown";

        // Check verification status if available
        var verificationResult = GetPostconditionVerificationResult();
        _currentPostconditionIndex++;

        // Proven postconditions elide the runtime check unless the caller opted out
        // (ElideProvenGuards = false; default on since v0.15, roadmap §4.5).
        // A Proven verdict is a genuine ∀-proof (UNSAT on negation); a
        // VACUOUS proof never qualifies (guarantees plan D-G1.3): it holds only
        // because the precondition set is unsatisfiable, so the check is kept.
        if (ElideProvenGuards
            && verificationResult is { Status: ContractVerificationStatus.Proven }
            && verificationResult.EffectiveOutcome.CanElideGuard)
        {
            return $"// PROVEN: Postcondition statically verified: {condition}";
        }

        // Release mode: lean exception
        if (_contractMode == EmitContractMode.Release)
        {
            return $"if (!({condition})) throw new Calor.Runtime.ContractViolationException(\"{EscapeString(functionId)}\", Calor.Runtime.ContractKind.Ensures);";
        }

        // Debug mode: full details
        var message = node.Message != null
            ? EscapeString(node.Message)
            : $"Postcondition failed: {EscapeString(condition)}";
        var sourceFile = _currentFilePath != null ? $"\"{EscapeString(_currentFilePath)}\"" : "null";

        return $"if (!({condition})) throw new Calor.Runtime.ContractViolationException(" +
               $"\"{message}\", " +
               $"\"{EscapeString(functionId)}\", " +
               $"Calor.Runtime.ContractKind.Ensures, " +
               $"startOffset: {node.Span.Start}, " +
               $"length: {node.Span.Length}, " +
               $"sourceFile: {sourceFile}, " +
               $"line: {node.Span.Line}, " +
               $"column: {node.Span.Column}, " +
               $"condition: \"{EscapeString(condition)}\");";
    }

    public string Visit(InvariantNode node)
    {
        // Off mode: no contract checks
        if (_contractMode == EmitContractMode.Off)
        {
            return ""; // No check emitted
        }

        RequireNamespace("Calor.Runtime");
        var condition = EmitContractExpression(node.Condition);
        var functionId = _currentFunctionId ?? "unknown";

        // Release mode: lean exception
        if (_contractMode == EmitContractMode.Release)
        {
            return $"if (!({condition})) throw new Calor.Runtime.ContractViolationException(\"{EscapeString(functionId)}\", Calor.Runtime.ContractKind.Invariant);";
        }

        // Debug mode: full details
        var message = node.Message != null
            ? EscapeString(node.Message)
            : $"Invariant violated: {EscapeString(condition)}";
        var sourceFile = _currentFilePath != null ? $"\"{EscapeString(_currentFilePath)}\"" : "null";

        return $"if (!({condition})) throw new Calor.Runtime.ContractViolationException(" +
               $"\"{message}\", " +
               $"\"{EscapeString(functionId)}\", " +
               $"Calor.Runtime.ContractKind.Invariant, " +
               $"startOffset: {node.Span.Start}, " +
               $"length: {node.Span.Length}, " +
               $"sourceFile: {sourceFile}, " +
               $"line: {node.Span.Line}, " +
               $"column: {node.Span.Column}, " +
               $"condition: \"{EscapeString(condition)}\");";
    }

    private static string EscapeString(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
    }

    private Verification.Z3.ContractVerificationResult? GetPostconditionVerificationResult()
    {
        if (_verificationResults == null || _currentFunctionId == null)
            return null;

        var funcResult = _verificationResults.GetFunctionResult(_currentFunctionId);
        if (funcResult == null || _currentPostconditionIndex >= funcResult.PostconditionResults.Count)
            return null;

        return funcResult.PostconditionResults[_currentPostconditionIndex];
    }

    // Phase 6: Arrays and Collections

    public string Visit(ArrayCreationNode node)
    {
        var (elementType, elementRanks) = SplitArrayRanks(MapTypeName(node.ElementType));

        if (node.Size != null)
        {
            // Sized array expression: new int[10] or new int[n]
            var size = node.Size.Accept(this);
            var initializer = node.Initializer.Count > 0
                ? $" {{ {string.Join(", ", node.Initializer.Select(e => e.Accept(this)))} }}" : "";
            return $"new {elementType}[{size}]{elementRanks}{initializer}";
        }
        else if (node.Initializer.Count > 0)
        {
            // Initialized array expression: new[] { 1, 2, 3 }
            var elements = string.Join(", ", node.Initializer.Select(e => e.Accept(this)));
            return $"new {elementType}[]{elementRanks} {{ {elements} }}";
        }
        else
        {
            return $"new {elementType}[]{elementRanks} {{ }}";
        }
    }

    public string Visit(ArrayAccessNode node)
    {
        var array = node.Array.Accept(this);
        var index = node.Index.Accept(this);
        if (node.Array is ReferenceNode reference
            && TryGetIndexedBound(reference.Name, out var logicalLength))
        {
            if (IsMissingIndexedWitness(logicalLength, out var missingWitness))
            {
                return $"(false ? {array}[{index}] : throw new InvalidOperationException("
                    + $"\"Indexed-type size witness '{missingWitness}' is unavailable\"))";
            }
            if (!ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.IndexBounds,
                node.Span,
                reference.Name))
            {
                return $"{array}[{index}]";
            }

            var guardedIndex = $"__calorIndex{_indexGuardCounter++}";
            return $"(({index}) is var {guardedIndex}"
                + $" && {guardedIndex} >= 0"
                + $" && {guardedIndex} < {SanitizeIdentifier(logicalLength)}"
                + $" ? {array}[{guardedIndex}]"
                + " : throw new IndexOutOfRangeException("
                + "\"Indexed-type bound violated\"))";
        }

        return $"{array}[{index}]";
    }

    public string Visit(ArrayLengthNode node)
    {
        var array = node.Array.Accept(this);
        return $"{array}.Length";
    }

    public string Visit(ForeachStatementNode node)
    {
        EmitLoopInvariants(node);
        var varType = node.VariableType == "var"
            ? "var"
            : MapTypeName(node.VariableType);
        var varName = SanitizeIdentifier(node.VariableName);
        var collection = node.Collection.Accept(this);

        if (node.IndexVariableName != null)
        {
            // Index starts at -1 and increments at the top of each iteration so that
            // `continue` statements in the body don't skip the increment — matching
            // the semantics of C#'s Select((item, index) => ...).
            var indexName = SanitizeIdentifier(node.IndexVariableName);
            AppendLine($"var {indexName} = -1;");
            AppendLine($"foreach ({varType} {varName} in {collection})");
            AppendLine("{");
            Indent();
            AppendLine($"{indexName}++;");

            PushDeclScope();
            // Iteration/index variables are in scope for the body (#732). Note: a §B
            // rebind of a foreach variable is not valid C# (CS1656) regardless — see #738.
            DeclareVarInScope(varName);
            DeclareVarInScope(indexName);
            EmitLoopBody(node);
            PopDeclScope();

            Dedent();
            AppendLine("}");
        }
        else
        {
            AppendLine($"foreach ({varType} {varName} in {collection})");
            AppendLine("{");
            Indent();

            PushDeclScope();
            DeclareVarInScope(varName);
            EmitLoopBody(node);
            PopDeclScope();

            Dedent();
            AppendLine("}");
        }

        return "";
    }

    // Phase 6 Extended: Collections (List, Dictionary, HashSet)

    public string Visit(ListCreationNode node)
    {
        RequireNamespace("System.Collections.Generic");
        var elementType = MapTypeName(node.ElementType);

        if (node.Elements.Count > 0)
        {
            var elements = string.Join(", ", node.Elements.Select(e => e.Accept(this)));
            return $"new List<{elementType}>() {{ {elements} }}";
        }
        else
        {
            return $"new List<{elementType}>()";
        }
    }

    public string Visit(DictionaryCreationNode node)
    {
        RequireNamespace("System.Collections.Generic");
        var keyType = MapTypeName(node.KeyType);
        var valueType = MapTypeName(node.ValueType);

        if (node.Entries.Count > 0)
        {
            var entries = string.Join(", ", node.Entries.Select(e =>
            {
                var key = e.Key.Accept(this);
                var value = e.Value.Accept(this);
                return $"{{ {key}, {value} }}";
            }));
            return $"new Dictionary<{keyType}, {valueType}>() {{ {entries} }}";
        }
        else
        {
            return $"new Dictionary<{keyType}, {valueType}>()";
        }
    }

    public string Visit(KeyValuePairNode node)
    {
        var key = node.Key.Accept(this);
        var value = node.Value.Accept(this);
        return $"{{ {key}, {value} }}";
    }

    public string Visit(SetCreationNode node)
    {
        RequireNamespace("System.Collections.Generic");
        var elementType = MapTypeName(node.ElementType);

        if (node.Elements.Count > 0)
        {
            var elements = string.Join(", ", node.Elements.Select(e => e.Accept(this)));
            return $"new HashSet<{elementType}>() {{ {elements} }}";
        }
        else
        {
            return $"new HashSet<{elementType}>()";
        }
    }

    public string Visit(CollectionPushNode node)
    {
        var collectionName = SanitizeIdentifier(node.CollectionName);
        var value = node.Value.Accept(this);
        return $"{collectionName}.Add({value});";
    }

    public string Visit(DictionaryPutNode node)
    {
        var dictionaryName = SanitizeIdentifier(node.DictionaryName);
        var key = node.Key.Accept(this);
        var value = node.Value.Accept(this);
        return $"{dictionaryName}[{key}] = {value};";
    }

    public string Visit(CollectionRemoveNode node)
    {
        var collectionName = SanitizeIdentifier(node.CollectionName);
        var keyOrValue = node.KeyOrValue.Accept(this);
        return $"{collectionName}.Remove({keyOrValue});";
    }

    public string Visit(CollectionSetIndexNode node)
    {
        var collectionName = SanitizeIdentifier(node.CollectionName);
        var index = node.Index.Accept(this);
        var value = node.Value.Accept(this);
        if (TryGetIndexedBound(collectionName, out var logicalLength))
        {
            if (IsMissingIndexedWitness(logicalLength, out var missingWitness))
            {
                return "throw new InvalidOperationException("
                    + $"\"Indexed-type size witness '{missingWitness}' is unavailable\");";
            }
            if (!ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.IndexBounds,
                node.Span,
                node.CollectionName))
            {
                return $"{collectionName}[{index}] = {value};";
            }

            var guardedIndex = $"__calorIndex{_indexGuardCounter++}";
            var continuationIndent = Environment.NewLine
                + new string(' ', _emissionContext.IndentLevel * 4);
            return $"var {guardedIndex} = {index};"
                + continuationIndent
                + $"if ({guardedIndex} < 0"
                + $" || {guardedIndex} >= {SanitizeIdentifier(logicalLength)})"
                + " throw new IndexOutOfRangeException("
                + "\"Indexed-type bound violated\");"
                + continuationIndent
                + $"{collectionName}[{guardedIndex}] = {value};";
        }

        return $"{collectionName}[{index}] = {value};";
    }

    public string Visit(CollectionClearNode node)
    {
        var collectionName = SanitizeIdentifier(node.CollectionName);
        return $"{collectionName}.Clear();";
    }

    public string Visit(CollectionInsertNode node)
    {
        var collectionName = SanitizeIdentifier(node.CollectionName);
        var index = node.Index.Accept(this);
        var value = node.Value.Accept(this);
        return $"{collectionName}.Insert({index}, {value});";
    }

    public string Visit(CollectionContainsNode node)
    {
        var collectionName = SanitizeIdentifier(node.CollectionName);
        var keyOrValue = node.KeyOrValue.Accept(this);

        return node.Mode switch
        {
            ContainsMode.Key => $"{collectionName}.ContainsKey({keyOrValue})",
            ContainsMode.DictValue => $"{collectionName}.ContainsValue({keyOrValue})",
            ContainsMode.Value => $"{collectionName}.Contains({keyOrValue})",
            _ => $"{collectionName}.Contains({keyOrValue})"
        };
    }

    public string Visit(DictionaryForeachNode node)
    {
        EmitLoopInvariants(node);
        var keyName = SanitizeIdentifier(node.KeyName);
        var valueName = SanitizeIdentifier(node.ValueName);
        var dictionary = node.Dictionary.Accept(this);

        AppendLine($"foreach (var ({keyName}, {valueName}) in {dictionary})");
        AppendLine("{");
        Indent();

        PushDeclScope();
        DeclareVarInScope(keyName);
        DeclareVarInScope(valueName);
        EmitLoopBody(node);
        PopDeclScope();

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(CollectionCountNode node)
    {
        var collection = node.Collection.Accept(this);
        return $"{collection}.Count";
    }

    // Phase 7: Generics

    public string Visit(TypeParameterNode node)
        => EmitTypeParameter(node, allowVariance: true, owner: "an interface");

    private static string EmitTypeParameter(
        TypeParameterNode node,
        bool allowVariance,
        string owner)
    {
        if (!allowVariance && node.Variance != VarianceKind.None)
        {
            throw new InvalidOperationException(
                $"Type parameter variance is only legal on interfaces and delegates, not {owner}.");
        }

        var variance = node.Variance switch
        {
            VarianceKind.In => "in ",
            VarianceKind.Out => "out ",
            _ => ""
        };
        return $"{variance}{SanitizeSingleIdentifier(node.Name)}";
    }

    private static void EnsureDefaultConstraintsLegal(
        IReadOnlyList<TypeParameterNode> typeParameters,
        bool isLegal,
        string owner)
    {
        if (isLegal
            || !typeParameters.Any(typeParameter =>
                typeParameter.Constraints.Any(constraint =>
                    constraint.Kind == TypeConstraintKind.Default)))
        {
            return;
        }

        throw new InvalidOperationException(
            $"The 'default' constraint is only legal on override methods or explicit interface implementations, not {owner}.");
    }

    public string Visit(TypeConstraintNode node)
    {
        return EmitConstraint(node);
    }

    public string Visit(GenericTypeNode node)
    {
        var typeName = MapTypeName(node.TypeName);
        if (node.TypeArguments.Count == 0)
        {
            return typeName;
        }

        var typeArgs = string.Join(", ", node.TypeArguments.Select(MapTypeName));
        return $"{typeName}<{typeArgs}>";
    }

    private string EmitConstraint(TypeConstraintNode constraint)
    {
        return constraint.Kind switch
        {
            TypeConstraintKind.Class => "class",
            TypeConstraintKind.ClassNullable => "class?",
            TypeConstraintKind.Struct => "struct",
            TypeConstraintKind.Unmanaged => "unmanaged",
            TypeConstraintKind.New => "new()",
            TypeConstraintKind.Interface => MapTypeName(constraint.TypeName ?? "object"),
            TypeConstraintKind.BaseClass => MapTypeName(constraint.TypeName ?? "object"),
            TypeConstraintKind.TypeName => MapTypeName(constraint.TypeName ?? "object"),
            TypeConstraintKind.NotNull => "notnull",
            TypeConstraintKind.Default => "default",
            TypeConstraintKind.AllowsRefStruct => "allows ref struct",
            _ => "object"
        };
    }

    // Phase 8: Classes, Interfaces, Inheritance

    public string Visit(InterfaceDefinitionNode node)
    {
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);
        EnsureDefaultConstraintsLegal(
            node.TypeParameters,
            isLegal: false,
            owner: "an interface");

        var name = SanitizeIdentifier(node.Name);

        // Build type parameters
        var typeParams = "";
        var whereClause = "";
        if (node.TypeParameters.Count > 0)
        {
            typeParams = "<" + string.Join(", ", node.TypeParameters.Select(
                tp => EmitTypeParameter(tp, allowVariance: true, owner: "an interface"))) + ">";

            // Build where clauses
            var whereClauses = new List<string>();
            foreach (var tp in node.TypeParameters)
            {
                if (tp.Constraints.Count > 0)
                {
                    var constraints = string.Join(", ", tp.Constraints.Select(c => EmitConstraint(c)));
                    whereClauses.Add(
                        $"where {SanitizeSingleIdentifier(tp.Name)} : {constraints}");
                }
            }
            if (whereClauses.Count > 0)
            {
                whereClause = " " + string.Join(" ", whereClauses);
            }
        }

        var baseList = node.BaseInterfaces.Count > 0
            ? " : " + string.Join(", ", node.BaseInterfaces.Select(MapTypeName))
            : "";

        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.Internal => "internal",
            Visibility.Private => "private",
            Visibility.Protected => "protected",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            _ => throw new InvalidOperationException($"Unsupported interface visibility: {node.Visibility}.")
        };
        AppendLine($"{visibility} interface {name}{typeParams}{baseList}{whereClause}");
        AppendLine("{");
        Indent();

        if (node.Items.Count > 0)
        {
            foreach (var item in node.Items)
            {
                switch (item)
                {
                    case PropertyNode property:
                        Visit(property);
                        AppendLine();
                        break;
                    case IndexerNode indexer:
                        Visit(indexer);
                        AppendLine();
                        break;
                    case MethodSignatureNode method:
                        Visit(method);
                        break;
                    case CSharpInteropBlockNode interop:
                        if (!IsSymbolDirective(interop.CSharpCode))
                            Visit(interop);
                        AppendLine();
                        break;
                    case CompilerDirectiveNode directive:
                        Visit(directive);
                        break;
                    case MemberPreprocessorBlockNode preprocessor:
                        Visit(preprocessor);
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"Unsupported source-ordered interface item: {item.GetType().Name}");
                }
            }
        }
        else
        {
            foreach (var prop in node.Properties)
            {
                Visit(prop);
                AppendLine();
            }
            foreach (var indexer in node.Indexers)
            {
                Visit(indexer);
                AppendLine();
            }
            foreach (var method in node.Methods)
                Visit(method);
            foreach (var interop in node.InteropBlocks)
            {
                Visit(interop);
                AppendLine();
            }
            foreach (var preprocessor in node.PreprocessorBlocks)
                Visit(preprocessor);
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(MethodSignatureNode node)
    {
        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        EnsureDefaultConstraintsLegal(
            node.TypeParameters,
            isLegal: false,
            owner: "an interface method");
        // Emit XML comments for contracts
        if (node.HasContracts)
        {
            AppendLine("/// <summary>");
            AppendLine($"/// Interface method with contracts.");
            AppendLine("/// </summary>");

            foreach (var requires in Verification.ContractVerifier.EffectivePreconditions(node.Parameters, node.Preconditions))
            {
                var condition = requires.Condition.Accept(this);
                AppendLine($"/// <remarks>Requires: {condition}</remarks>");
            }

            foreach (var ensures in node.Postconditions)
            {
                var condition = ensures.Condition.Accept(this);
                AppendLine($"/// <remarks>Ensures: {condition}</remarks>");
            }
        }

        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        var returnType = node.Output?.TypeName ?? "void";
        var mappedReturnType = MapTypeName(returnType);
        var methodName = SanitizeIdentifier(node.Name);

        var typeParams = "";
        var whereClause = "";
        if (node.TypeParameters.Count > 0)
        {
            typeParams = "<" + string.Join(", ", node.TypeParameters.Select(
                tp => EmitTypeParameter(tp, allowVariance: false, owner: "a method"))) + ">";

            // Build where clauses
            var whereClauses = new List<string>();
            foreach (var tp in node.TypeParameters)
            {
                if (tp.Constraints.Count > 0)
                {
                    var constraints = string.Join(", ", tp.Constraints.Select(c => EmitConstraint(c)));
                    whereClauses.Add(
                        $"where {SanitizeSingleIdentifier(tp.Name)} : {constraints}");
                }
            }
            if (whereClauses.Count > 0)
            {
                whereClause = " " + string.Join(" ", whereClauses);
            }
        }

        var parameters = string.Join(", ", node.Parameters.Select(p => Visit(p)));

        AppendLine($"{mappedReturnType} {methodName}{typeParams}({parameters}){whereClause};");

        return "";
    }

    public string Visit(ClassDefinitionNode node)
    {
        if (TypeOrigin is { } origin)
            AppendLine(origin(node));
        // A positional record's primary constructor has no declaration of its own in C#;
        // its origin marks the record, so a module that binds against this one as a
        // companion can map the synthesized constructor back to its Calor node.
        if (CallableOrigin is { } callableOrigin
            && node.RecordPrimaryConstructor is { Parameters.Count: > 0 } primaryConstructor)
            AppendLine(callableOrigin(primaryConstructor));
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);
        EnsureDefaultConstraintsLegal(
            node.TypeParameters,
            isLegal: false,
            owner: node.IsStruct ? "a struct" : "a class");

        var name = SanitizeIdentifier(node.Name);

        var modifiers = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "internal"
        };
        if (node.IsAbstract) modifiers += " abstract";
        if (!node.IsStruct && node.IsSealed) modifiers += " sealed";
        if (node.IsStatic) modifiers += " static";
        if (node.IsReadOnly) modifiers += " readonly";
        if (node.IsPartial) modifiers += " partial";

        var keyword = node.IsRecord ? (node.IsStruct ? "record struct" : "record")
            : node.IsStruct ? "struct" : "class";

        // Build type parameters
        var typeParams = "";
        var whereClause = "";
        if (node.TypeParameters.Count > 0)
        {
            typeParams = "<" + string.Join(", ", node.TypeParameters.Select(
                tp => EmitTypeParameter(tp, allowVariance: false, owner: "a class"))) + ">";

            var whereClauses = new List<string>();
            foreach (var tp in node.TypeParameters)
            {
                if (tp.Constraints.Count > 0)
                {
                    var constraints = string.Join(", ", tp.Constraints.Select(c => EmitConstraint(c)));
                    whereClauses.Add(
                        $"where {SanitizeSingleIdentifier(tp.Name)} : {constraints}");
                }
            }
            if (whereClauses.Count > 0)
            {
                whereClause = " " + string.Join(" ", whereClauses);
            }
        }

        // Build inheritance list
        var baseList = new List<string>();
        if (!string.IsNullOrEmpty(node.BaseClass))
        {
            var recordBaseCall = node.RecordBaseArguments == null ? ""
                : "(" + string.Join(", ", node.RecordBaseArguments.Select(argument => argument.Accept(this))) + ")";
            baseList.Add(MapTypeName(node.BaseClass) + recordBaseCall);
        }
        baseList.AddRange(node.ImplementedInterfaces.Select(MapTypeName));
        var inheritance = baseList.Count > 0 ? " : " + string.Join(", ", baseList) : "";

        var positional = node.RecordParameters == null ? ""
            : "(" + string.Join(", ", node.RecordParameters.Select(parameter => parameter.Accept(this))) + ")";
        AppendLine($"{modifiers} {keyword} {name}{typeParams}{positional}{inheritance}{whereClause}");
        AppendLine("{");
        Indent();

        // Bare-name calls inside a class resolve to the class's OWN members first;
        // cross-module qualification must never override them (#823 review C1 —
        // mis-qualifying a sibling method call silently ran another module's
        // code). Nested classes push/pop so the outer class's set survives
        // (#823 re-review NEW-1). Classes with a base type suppress
        // qualification entirely: INHERITED members are not enumerable here
        // (the base may be C#), and mis-qualifying one silently runs another
        // module's code (#823 re-review NEW-2) — under-qualification (CS0103)
        // is the acceptable failure direction, silent wrong code is not.
        _classMemberScopes.Push((
            _currentClassName,
            _currentClassIdentity,
            _currentClassMemberNames,
            _suppressCrossModuleQualification));
        // Set current class name for constructor emission after saving the outer
        // context so nested types restore it correctly.
        var outerClass = _currentClassDeclaration;
        _currentClassDeclaration = node;
        _currentClassName = name;
        var identitySegment = node.TypeParameters.Count == 0
            ? node.Name : $"{node.Name}`{node.TypeParameters.Count}";
        _currentClassIdentity = _currentClassIdentity == null
            ? identitySegment : $"{_currentClassIdentity}.{identitySegment}";
        _currentClassMemberNames = node.Methods.Select(m => m.Name)
            .Concat(node.Fields.Select(f => f.Name))
            .Concat(node.Properties.Select(pr => pr.Name))
            .ToHashSet(StringComparer.Ordinal);
        // Inherited (OR'd with the enclosing class's flag): a nested type inside a
        // derived class also sees the enclosing base's statics bare (#823
        // re-review NEW-1 adjacent).
        // v0.17 R4(b) / #1137 — NARROWED, not removed. #823 suppressed
        // qualification for every derived class because inherited members are
        // not enumerable when the base may be C#, and mis-qualifying one runs
        // another module's code silently. That reasoning holds only while the
        // base chain is OPAQUE. When every base is declared in this module we
        // can enumerate the inherited members exactly, so there is nothing to
        // guess at and no reason to accept CS0103 — which is what a class with
        // `§EXT` got for every module-level call it made (#1137).
        //
        // The failure direction is preserved: an unresolvable base anywhere in
        // the chain, or a chain that loops, falls back to suppressing.
        if (!string.IsNullOrEmpty(node.BaseClass))
        {
            if (TryCollectVisibleInheritedMembers(node.BaseClass, out var inherited))
                _currentClassMemberNames.UnionWith(inherited);
            else
                _suppressCrossModuleQualification = true;
        }

        if (node.Items.Count > 0)
        {
            foreach (var item in node.Items)
            {
                if (!ReferenceEquals(item, node.RecordPrimaryConstructor)
                    && !ReferenceEquals(item, node.RecordCopyConstructor)
                    && !node.RecordPositionalProperties.Contains(item))
                    EmitSourceOrderedClassItem(item);
            }
        }
        else
        {
            foreach (var field in node.Fields)
                Visit(field);
            foreach (var prop in node.Properties)
            {
                if (node.RecordPositionalProperties.Contains(prop))
                    continue;
                Visit(prop);
                AppendLine();
            }
            foreach (var indexer in node.Indexers)
            {
                Visit(indexer);
                AppendLine();
            }
            foreach (var ctor in node.Constructors)
            {
                if (ReferenceEquals(ctor, node.RecordPrimaryConstructor) || ReferenceEquals(ctor, node.RecordCopyConstructor))
                    continue;
                Visit(ctor);
                AppendLine();
            }
            foreach (var method in node.Methods)
            {
                Visit(method);
                AppendLine();
            }
            foreach (var op in node.OperatorOverloads)
            {
                Visit(op);
                AppendLine();
            }
            foreach (var evt in node.Events)
                Visit(evt);
            foreach (var interop in node.InteropBlocks)
            {
                Visit(interop);
                AppendLine();
            }
            foreach (var ppBlock in node.PreprocessorBlocks)
            {
                Visit(ppBlock);
                AppendLine();
            }
            foreach (var nestedClass in node.NestedClasses)
            {
                Visit(nestedClass);
                AppendLine();
            }
            foreach (var nestedIface in node.NestedInterfaces)
            {
                Visit(nestedIface);
                AppendLine();
            }
            foreach (var nestedEnum in node.NestedEnums)
            {
                Visit(nestedEnum);
                AppendLine();
            }
            foreach (var nestedDelegate in node.NestedDelegates)
            {
                Visit(nestedDelegate);
                AppendLine();
            }
        }

        _currentClassDeclaration = outerClass;
        (_currentClassName,
            _currentClassIdentity,
            _currentClassMemberNames,
            _suppressCrossModuleQualification) = _classMemberScopes.Pop();

        Dedent();
        AppendLine("}");

        return "";
    }

    private void EmitSourceOrderedClassItem(AstNode item)
    {
        switch (item)
        {
            case ClassFieldNode node:
                Visit(node);
                break;
            case PropertyNode node:
                Visit(node);
                AppendLine();
                break;
            case IndexerNode node:
                Visit(node);
                AppendLine();
                break;
            case ConstructorNode node:
                Visit(node);
                AppendLine();
                break;
            case MethodNode node:
                Visit(node);
                AppendLine();
                break;
            case OperatorOverloadNode node:
                Visit(node);
                AppendLine();
                break;
            case EventDefinitionNode node:
                Visit(node);
                break;
            case CSharpInteropBlockNode node:
                Visit(node);
                AppendLine();
                break;
            case CompilerDirectiveNode node:
                Visit(node);
                break;
            case MemberPreprocessorBlockNode node:
                Visit(node);
                AppendLine();
                break;
            case ClassDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case InterfaceDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case EnumDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            case DelegateDefinitionNode node:
                Visit(node);
                AppendLine();
                break;
            default:
                throw new InvalidOperationException(
                    $"Unsupported source-ordered class item: {item.GetType().Name}");
        }
    }

    public string Visit(ClassFieldNode node)
    {
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "private"
        };

        var parts = new List<string>();
        if (node.IsRequired) parts.Add("required");
        parts.Add(visibility);
        if (node.Modifiers.HasFlag(MethodModifiers.Const)) parts.Add("const");
        else if (node.IsStatic) parts.Add("static");
        if (node.Modifiers.HasFlag(MethodModifiers.Readonly)) parts.Add("readonly");
        if (node.IsVolatile) parts.Add("volatile");
        var fullModifiers = string.Join(" ", parts);

        var typeName = MapTypeName(node.TypeName);
        var fieldName = SanitizeIdentifier(node.Name);

        if (node.DefaultValue != null)
        {
            var defaultVal = node.DefaultValue.Accept(this);
            AppendLine($"{fullModifiers} {typeName} {fieldName} = {defaultVal};");
        }
        else
        {
            AppendLine($"{fullModifiers} {typeName} {fieldName};");
        }

        return "";
    }

    public string Visit(MethodNode node)
    {
        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        // #879: the postcondition-elision key is a mutable cursor
        // (_currentFunctionId, _currentPostconditionIndex) that every emission path
        // visiting contracts MUST maintain. Before this was set here, class-method
        // postconditions never elided even when Proven, §MT contract violations
        // reported "unknown" (or a foreign id) as the failing function, and — had
        // §EEXT contracts ever been verified — a method's check could have been
        // deleted on an unrelated function's proof.
        _currentFunctionId = node.Id;
        _currentPostconditionIndex = 0;

        // Clear declared variables tracking for new method scope
        ResetDeclScopes(node.Parameters, node);

        if (node.Since != null) AppendLine(Visit(node.Since));
        foreach (var breaking in node.BreakingChanges) AppendLine(Visit(breaking));
        if (node.Deprecated != null) AppendLine(Visit(node.Deprecated));
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        var isExplicitInterfaceImplementation =
            node.Name.Contains('.', StringComparison.Ordinal);
        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "private"
        };

        var modifiers = isExplicitInterfaceImplementation
            ? new List<string>()
            : new List<string> { visibility };
        if (node.IsStatic) modifiers.Add("static");
        if (node.IsUnsafe) modifiers.Add("unsafe");
        if (node.IsExtern) modifiers.Add("extern");
        if (node.IsPartial) modifiers.Add("partial");
        if (node.IsAsync) modifiers.Add("async");
        if (node.IsAbstract) modifiers.Add("abstract");
        else if (node.IsVirtual) modifiers.Add("virtual");
        if (node.IsOverride) modifiers.Add("override");
        if (node.IsSealed && node.IsOverride) modifiers.Add("sealed");

        var returnType = node.Output?.TypeName ?? "void";
        var isIterator = ContainsYieldStatements(node.Body);
        var returnShape = GetCallableReturnShape(
            returnType,
            node.IsAsync,
            isIterator,
            node.TypeParameters.Select(parameter => parameter.Name));
        var hasReturnRefinement = _refinementTypes.ContainsKey(returnType);
        var methodName = SanitizeIdentifier(node.Name);
        EnsureDefaultConstraintsLegal(
            node.TypeParameters,
            node.IsOverride || isExplicitInterfaceImplementation,
            node.IsOverride
                ? "an override method"
                : isExplicitInterfaceImplementation
                    ? "an explicit interface implementation"
                    : "an ordinary method");

        // Build type parameters
        var typeParams = "";
        var whereClause = "";
        if (node.TypeParameters.Count > 0)
        {
            typeParams = "<" + string.Join(", ", node.TypeParameters.Select(
                tp => EmitTypeParameter(tp, allowVariance: false, owner: "a method"))) + ">";

            var whereClauses = new List<string>();
            foreach (var tp in node.TypeParameters)
            {
                if (tp.Constraints.Count > 0)
                {
                    var constraints = string.Join(", ", tp.Constraints.Select(c => EmitConstraint(c)));
                    whereClauses.Add(
                        $"where {SanitizeSingleIdentifier(tp.Name)} : {constraints}");
                }
            }
            if (whereClauses.Count > 0)
            {
                whereClause = " " + string.Join(" ", whereClauses);
            }
        }

        var parameters = string.Join(", ", node.Parameters.Select(p => Visit(p)));

        // Operator overload detection: op_ prefix methods emit C# operator syntax
        if (node.Name.StartsWith("op_"))
        {
            return EmitOperatorMethod(
                node,
                modifiers,
                returnShape,
                parameters,
                isIterator);
        }

        // Abstract methods, extern methods, and partial method stubs have no body
        if (node.IsAbstract || node.IsExtern || (node.IsPartial && node.Body.Count == 0))
        {
            AppendLine($"{string.Join(" ", modifiers)} {returnShape.DeclarationType} {methodName}{typeParams}({parameters}){whereClause};");
            return "";
        }

        AppendLine($"{string.Join(" ", modifiers)} {returnShape.DeclarationType} {methodName}{typeParams}({parameters}){whereClause}");
        AppendLine("{");
        Indent();

        // Check for inherited contracts
        var inheritedContracts = _currentClassIdentity != null && _inheritanceResult != null
            ? _inheritanceResult.GetInheritedContracts(_currentClassIdentity, node)
            : null;
        if (!node.HasContracts && inheritedContracts != null)
        {
            _capturedParameterNames.UnionWith(FindCapturedNames(
                inheritedContracts.Preconditions.Cast<AstNode>().Concat(inheritedContracts.Postconditions),
                node.Parameters.Select(parameter => parameter.Name)));
        }

        // Emit explicit preconditions
        foreach (var requires in node.Preconditions)
        {
            var check = Visit(requires);
            AppendLine(check);
        }
        EmitRefinementParameterGuards(node.Parameters);

        // Emit inherited preconditions (only if method has no explicit contracts). #1735: an
        // inherited refinement is checked exactly like a refinement written on this method;
        // only explicit inherited preconditions follow the contract mode.
        if (!node.HasContracts && inheritedContracts != null)
        {
            foreach (var guard in inheritedContracts.RefinementGuards)
            {
                AppendLine($"// Inherited from {inheritedContracts.SourceDisplayName}");
                EmitInheritedRefinementGuard(guard);
            }
            foreach (var requires in inheritedContracts.ExplicitPreconditions)
            {
                AppendLine($"// Inherited from {inheritedContracts.SourceDisplayName}");
                var check = Visit(requires);
                AppendLine(check);
            }
        }

        // Calculate effective postconditions
        var hasInheritedPostconditions = !node.HasContracts
            && inheritedContracts != null
            && inheritedContracts.Postconditions.Count > 0;
        var effectivePostconditions = node.Postconditions.Count > 0
            ? node.Postconditions
            : hasInheritedPostconditions
                ? inheritedContracts!.Postconditions
                : Array.Empty<EnsuresNode>();
        var previousYieldRefinement = _currentYieldRefinement;
        _currentYieldRefinement = hasReturnRefinement && isIterator
            ? returnType
            : null;
        _inlineReturnGuardCounter = 0;

        var postconditions = effectivePostconditions
            .Select(postcondition => new PostconditionEmission(
                postcondition,
                hasInheritedPostconditions
                    ? inheritedContracts!.SourceDisplayName
                    : null))
            .ToArray();
        EmitCallableBody(
            node.Body,
            node.Parameters,
            node.TypeParameters,
            postconditions,
            node.Name,
            node.Span,
            returnShape,
            returnType,
            isIterator);

        Dedent();
        AppendLine("}");
        _currentYieldRefinement = previousYieldRefinement;

        return "";
    }

    private void EmitRefinementParameterGuards(IReadOnlyList<ParameterNode> parameters)
    {
        foreach (var parameter in parameters)
        {
            // An out parameter has no readable entry value. Its refinement is
            // enforced after each assignment through refinement-scope tracking.
            if (parameter.Modifier == ParameterModifier.Out)
                continue;
            if (!ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.RefinementEntry,
                parameter.Span,
                parameter.Name))
            {
                continue;
            }

            if (!TryGetRefinementConstraint(
                    parameter.Name,
                    out var constraint))
                continue;

            // #1618: the parameter's own inline refinement is emitted from its projected
            // precondition node (RefinementPreconditions.For), the node the binder binds and the
            // effect checker walks, so operator and call bindings recovered from this C# land on
            // the nodes those passes look up.
            var projected = parameter.InlineRefinement is { } inline
                && ReferenceEquals(constraint.Predicate, inline.Predicate)
                    ? RefinementPreconditions.For(parameter).Condition
                    : null;
            var condition = EmitRefinementCondition(
                constraint.Predicate,
                parameter.Name,
                projected);
            AppendLine($"if (!({condition})) throw new ArgumentOutOfRangeException(" +
                $"nameof({SanitizeIdentifier(parameter.Name)}), \"Violation of {constraint.Description}\");");
        }
    }

    /// <summary>
    /// #1735: the guard of an inherited parameter refinement, emitted in every contract mode
    /// with the exception a direct refinement throws. Like an inherited precondition it is
    /// never elided: the implementation has no entry obligation of its own for it.
    /// </summary>
    private void EmitInheritedRefinementGuard(Verification.InheritedRefinementGuard guard)
    {
        var condition = EmitContractExpression(guard.Condition);
        var parameterName = guard.ParameterNames.Count == 1
            ? $"nameof({SanitizeIdentifier(guard.ParameterNames[0])})"
            : $"\"{EscapeString(string.Join(", ", guard.ParameterNames))}\"";
        AppendLine($"if (!({condition})) throw new ArgumentOutOfRangeException(" +
            $"{parameterName}, \"Violation of {EscapeString(guard.Description)}\");");
    }

    private void EmitReturnRefinementGuard(string returnType, string resultName)
    {
        if (!_refinementTypes.TryGetValue(returnType, out var refinementType))
            return;
        if (!ShouldEmitObligationGuard(
            Verification.Obligations.ObligationKind.RefinementReturn))
        {
            return;
        }

        var condition = EmitRefinementCondition(
            GetEffectiveRefinementPredicate(refinementType),
            resultName);
        AppendLine($"if (!({condition})) throw new InvalidOperationException(" +
            $"\"Return value violates refinement type '{refinementType.Name}'\");");
    }

    private void EmitRefinementValueGuard(
        RefinementConstraint constraint,
        string valueName)
    {
        var condition = EmitRefinementCondition(constraint.Predicate, valueName);
        AppendLine($"if (!({condition})) throw new ArgumentOutOfRangeException(" +
            $"nameof({valueName}), \"Value violates {constraint.Description}\");");
    }

    private string EmitRefinementCondition(
        ExpressionNode predicate, string valueName, ExpressionNode? projected = null)
    {
        var sanitizedValueName = SanitizeIdentifier(valueName);
        if (HasQuantifierBindingName(predicate, sanitizedValueName))
            return "false";

        // #1618: substitute # on the AST so the checked value has its declared type while the
        // predicate is emitted as a contract expression; quantifier bounds and bodies are
        // certified against those types. Any # the substitution does not model stays a
        // placeholder and is replaced textually below, as before.
        var substituted = projected ?? Calor.Compiler.Verification.Obligations.FactCollector.SubstituteSelf(
            predicate, new ReferenceNode(predicate.Span, valueName));
        var condition = EmitContractExpression(substituted);
        if (condition.Contains("STATIC ONLY:", StringComparison.Ordinal))
            return "false";

        return System.Text.RegularExpressions.Regex.Replace(
            condition,
            @"\b__self__\b",
            sanitizedValueName);
    }

    private static bool HasQuantifierBindingName(
        ExpressionNode predicate,
        string valueName)
    {
        if (predicate is ForallExpressionNode forall
            && forall.BoundVariables.Any(variable =>
                string.Equals(
                    SanitizeIdentifier(variable.Name),
                    valueName,
                    StringComparison.Ordinal)))
        {
            return true;
        }
        if (predicate is ExistsExpressionNode exists
            && exists.BoundVariables.Any(variable =>
                string.Equals(
                    SanitizeIdentifier(variable.Name),
                    valueName,
                    StringComparison.Ordinal)))
        {
            return true;
        }

        return Calor.Compiler.Analysis.RecursiveAstWalker
            .GetAllChildren(predicate)
            .OfType<ExpressionNode>()
            .Any(child => HasQuantifierBindingName(child, valueName));
    }

    private static readonly Dictionary<string, string> CilNameToOperator = new()
    {
        ["op_Addition"] = "+",
        ["op_Subtraction"] = "-",
        ["op_Multiply"] = "*",
        ["op_Division"] = "/",
        ["op_Modulus"] = "%",
        ["op_Equality"] = "==",
        ["op_Inequality"] = "!=",
        ["op_LessThan"] = "<",
        ["op_GreaterThan"] = ">",
        ["op_LessThanOrEqual"] = "<=",
        ["op_GreaterThanOrEqual"] = ">=",
        ["op_UnaryNegation"] = "-",
        ["op_UnaryPlus"] = "+",
        ["op_LogicalNot"] = "!",
        ["op_BitwiseAnd"] = "&",
        ["op_BitwiseOr"] = "|",
        ["op_ExclusiveOr"] = "^",
    };

    private string EmitOperatorMethod(
        MethodNode node,
        List<string> modifiers,
        CallableReturnShape returnShape,
        string parameters,
        bool isIterator)
    {
        var modStr = string.Join(" ", modifiers);

        if (node.Name == "op_Implicit")
        {
            AppendLine($"{modStr} implicit operator {returnShape.DeclarationType}({parameters})");
        }
        else if (node.Name == "op_Explicit")
        {
            AppendLine($"{modStr} explicit operator {returnShape.DeclarationType}({parameters})");
        }
        else if (CilNameToOperator.TryGetValue(node.Name, out var op))
        {
            AppendLine($"{modStr} {returnShape.DeclarationType} operator {op}({parameters})");
        }
        else
        {
            // Unknown operator — fall back to regular method
            AppendLine($"{modStr} {returnShape.DeclarationType} {SanitizeIdentifier(node.Name)}({parameters})");
        }

        AppendLine("{");
        Indent();

        // Emit explicit preconditions
        foreach (var requires in node.Preconditions)
        {
            var check = Visit(requires);
            AppendLine(check);
        }
        EmitRefinementParameterGuards(node.Parameters);

        var returnType = node.Output?.TypeName ?? "void";
        var hasReturnRefinement = _refinementTypes.ContainsKey(returnType);
        var previousYieldRefinement = _currentYieldRefinement;
        _currentYieldRefinement = hasReturnRefinement && isIterator
            ? returnType
            : null;
        _inlineReturnGuardCounter = 0;

        EmitCallableBody(
            node.Body,
            node.Parameters,
            node.TypeParameters,
            node.Postconditions
                .Select(postcondition => new PostconditionEmission(postcondition))
                .ToArray(),
            node.Name,
            node.Span,
            returnShape,
            returnType,
            isIterator);

        Dedent();
        AppendLine("}");
        _currentYieldRefinement = previousYieldRefinement;

        return "";
    }

    public string Visit(NewExpressionNode node)
    {
        var typeName = MapTypeName(node.TypeName);
        if (node.TypeArguments.Count > 0)
        {
            typeName += "<" + string.Join(", ", node.TypeArguments.Select(MapTypeName)) + ">";
        }

        var args = string.Join(", ", node.Arguments.Select((argument, index) =>
        {
            var value = argument.Accept(this);
            return node.ArgumentNames?[index] is { } name
                ? $"{SanitizeSingleIdentifier(name)}: {value}"
                : value;
        }));
        var result = $"new {typeName}({args})";

        if (node.Initializers.Count > 0)
        {
            var inits = node.Initializers.Select(i =>
                $"{SanitizeIdentifier(i.PropertyName)} = {i.Value.Accept(this)}");
            result += $" {{ {string.Join(", ", inits)} }}";
        }
        if (node.CollectionInitializers.Count > 0)
        {
            var elements = node.CollectionInitializers.Select(entry =>
                entry.Arguments.Count == 1 ? entry.Arguments[0].Accept(this)
                : "{ " + string.Join(", ", entry.Arguments.Select(argument => argument.Accept(this))) + " }");
            result += $" {{ {string.Join(", ", elements)} }}";
        }

        return result;
    }

    public string Visit(AnonymousObjectCreationNode node)
    {
        var props = node.Initializers.Select(i =>
            $"{SanitizeIdentifier(i.PropertyName)} = {i.Value.Accept(this)}");
        return $"new {{ {string.Join(", ", props)} }}";
    }

    public string Visit(CallExpressionNode node)
    {
        // Unescape braces that were escaped for Calor syntax: \{ -> { and \} -> }
        var target = UnescapeBraces(node.Target);
        // A leading dot (e.g., §C{.Method}) means implicit this — prepend "this"
        if (target.StartsWith("."))
            target = "this" + target;
        else
            target = QualifyCrossModuleTarget(target);
        RegisterQualifiedNameDependencies(target);
        target = SanitizeQualifiedName(target);

        // Append explicit generic type arguments: target<T1, T2>(args)
        if (node.TypeArguments is { Count: > 0 })
        {
            var typeArgs = string.Join(", ", node.TypeArguments.Select(MapTypeName));
            target += $"<{typeArgs}>";
        }

        return $"{target}({EmitCallArguments(node.Arguments, node.ArgumentNames, node.ArgumentModifiers)})";
    }

    /// <summary>
    /// Unescapes braces that were escaped for Calor syntax.
    /// \{ becomes { and \} becomes }
    /// </summary>
    private static string UnescapeBraces(string input)
    {
        if (!input.Contains('\\'))
            return input;

        return input.Replace("\\{", "{").Replace("\\}", "}");
    }

    public string Visit(ThisExpressionNode node)
    {
        return "this";
    }

    public string Visit(BaseExpressionNode node)
    {
        return "base";
    }

    public string Visit(TupleLiteralNode node)
    {
        var elements = string.Join(", ", node.Elements.Select(e => e.Accept(this)));
        return $"({elements})";
    }

    // Phase 9: Properties and Constructors

    public string Visit(PropertyNode node)
    {
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "public"
        };

        var modifiers = new List<string>();
        if (node.IsRequired) modifiers.Add("required");
        modifiers.Add(visibility);
        if (node.IsStatic) modifiers.Add("static");
        if (node.IsAbstract) modifiers.Add("abstract");
        else if (node.IsVirtual) modifiers.Add("virtual");
        if (node.IsOverride) modifiers.Add("override");
        if (node.IsSealed && node.IsOverride) modifiers.Add("sealed");

        var modifierStr = string.Join(" ", modifiers);
        var typeName = MapTypeName(node.TypeName);
        var propName = SanitizeIdentifier(node.Name);

        // Auto-property with default value
        if (node.IsAutoProperty)
        {
            // The semantic projection marks each accessor so initializer analysis can map
            // a bound accessor symbol back to its declaration. Ordinary output is unchanged.
            string Origin(PropertyAccessorNode? accessor) =>
                CallableOrigin is { } origin && accessor != null ? origin(accessor) : "";
            var getVis = FormatAccessorVisibility(node.Getter?.Visibility, node.Visibility);
            var accessors = $"{Origin(node.Getter)}get;";
            if (node.Setter != null)
            {
                var setVis = FormatAccessorVisibility(node.Setter.Visibility, node.Visibility);
                accessors = $"{Origin(node.Getter)}{getVis}get; {Origin(node.Setter)}{setVis}set;";
            }
            else if (node.Initer != null)
            {
                var initVis = FormatAccessorVisibility(node.Initer.Visibility, node.Visibility);
                accessors = $"{Origin(node.Getter)}{getVis}get; {Origin(node.Initer)}{initVis}init;";
            }
            if (node.DefaultValue != null)
            {
                var defaultVal = node.DefaultValue.Accept(this);
                AppendLine($"{modifierStr} {typeName} {propName} {{ {accessors} }} = {defaultVal};");
            }
            else
            {
                AppendLine($"{modifierStr} {typeName} {propName} {{ {accessors} }}");
            }
            return "";
        }

        // Property with accessors
        AppendLine($"{modifierStr} {typeName} {propName}");
        AppendLine("{");
        Indent();

        if (node.Getter != null)
        {
            EmitPropertyAccessor(node.Getter, node.Visibility);
        }

        if (node.Setter != null)
        {
            EmitPropertyAccessor(node.Setter, node.Visibility);
        }

        if (node.Initer != null)
        {
            EmitPropertyAccessor(node.Initer, node.Visibility);
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(IndexerNode node)
    {
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "public"
        };

        var modifiers = new List<string>();
        modifiers.Add(visibility);
        if (node.IsAbstract) modifiers.Add("abstract");
        else if (node.IsVirtual) modifiers.Add("virtual");
        if (node.IsOverride) modifiers.Add("override");
        if (node.IsSealed && node.IsOverride) modifiers.Add("sealed");

        var modifierStr = string.Join(" ", modifiers);
        var typeName = MapTypeName(node.TypeName);

        // Build parameter list
        var paramList = string.Join(", ", node.Parameters.Select(p => p.Accept(this)));

        // Auto-indexer
        if (node.IsAutoIndexer)
        {
            var getVis = FormatAccessorVisibility(node.Getter?.Visibility, node.Visibility);
            var accessors = "get;";
            if (node.Setter != null)
            {
                var setVis = FormatAccessorVisibility(node.Setter.Visibility, node.Visibility);
                accessors = $"{getVis}get; {setVis}set;";
            }
            else if (node.Initer != null)
            {
                var initVis = FormatAccessorVisibility(node.Initer.Visibility, node.Visibility);
                accessors = $"{getVis}get; {initVis}init;";
            }
            AppendLine($"{modifierStr} {typeName} this[{paramList}] {{ {accessors} }}");
            return "";
        }

        // Indexer with accessor bodies
        AppendLine($"{modifierStr} {typeName} this[{paramList}]");
        AppendLine("{");
        Indent();

        if (node.Getter != null)
        {
            EmitPropertyAccessor(node.Getter, node.Visibility);
        }

        if (node.Setter != null)
        {
            EmitPropertyAccessor(node.Setter, node.Visibility);
        }

        if (node.Initer != null)
        {
            EmitPropertyAccessor(node.Initer, node.Visibility);
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    private static string FormatAccessorVisibility(Visibility? visibility, Visibility ownerVisibility = Visibility.Public)
        => visibility == ownerVisibility ? "" : visibility switch
    {
        Visibility.Private => "private ",
        Visibility.PrivateProtected => "private protected ",
        Visibility.ProtectedInternal => "protected internal ",
        Visibility.Internal => "internal ",
        Visibility.Protected => "protected ",
        _ => ""
    };

    public string Visit(PropertyAccessorNode node) => EmitPropertyAccessor(node, Visibility.Public);

    private string EmitPropertyAccessor(PropertyAccessorNode node, Visibility ownerVisibility)
    {
        // Accessor preconditions remain unverified. Only written loop clauses have
        // a reporting owner; neither path supplies proofs that can elide guards.
        var loopOwner = ContractVerificationPass.GetLoopInvariantOwner(node);
        _currentFunctionId = loopOwner is { } owner
            && ContractVerificationPass.GetLoopInvariants(owner.Body).Count > 0 ? owner.Id : null;
        _currentPostconditionIndex = 0;

        var accessorKeyword = node.Kind switch
        {
            PropertyAccessorNode.AccessorKind.Get => "get",
            PropertyAccessorNode.AccessorKind.Set => "set",
            PropertyAccessorNode.AccessorKind.Init => "init",
            _ => "get"
        };

        var visibilityPrefix = FormatAccessorVisibility(node.Visibility, ownerVisibility);

        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        if (node.IsAutoImplemented)
        {
            AppendLine($"{visibilityPrefix}{accessorKeyword};");
        }
        else
        {
            // Clear declared variables tracking for new accessor scope
            ResetDeclScopes();

            AppendLine($"{visibilityPrefix}{accessorKeyword}");
            AppendLine("{");
            Indent();

            foreach (var pre in node.Preconditions)
            {
                AppendLine(Visit(pre));
            }

            foreach (var stmt in node.Body)
            {
                EmitStatement(stmt, _emissionContext);
            }

            Dedent();
            AppendLine("}");
        }

        return "";
    }

    public string Visit(ConstructorNode node)
    {
        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        // #879: constructors are never verified, so their own id is the honest cursor
        // key — the results lookup misses (guard kept) and violations report this
        // constructor, not whatever method the cursor last pointed at.
        _currentFunctionId = node.Id;
        _currentPostconditionIndex = 0;

        // Clear declared variables tracking for new constructor scope
        ResetDeclScopes(node.Parameters, node);

        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        // Constructor name is the class name
        var ctorName = _currentClassName ?? "UnknownClass";

        if (node.IsStatic)
        {
            AppendLine($"static {ctorName}()");
        }
        else
        {
            var visibility = node.Visibility switch
            {
                Visibility.Public => "public",
                Visibility.ProtectedInternal => "protected internal",
                Visibility.PrivateProtected => "private protected",
                Visibility.Internal => "internal",
                Visibility.Protected => "protected",
                Visibility.Private => "private",
                _ => "public"
            };

            var parameters = string.Join(", ", node.Parameters.Select(p => Visit(p)));

            var initializerStr = "";
            if (node.Initializer != null)
            {
                var initArgs = node.Initializer.Arguments
                    .Select(argument => argument.Accept(this))
                    .ToArray();
                var entryChecks = node.Parameters
                    .Where(parameter => parameter.Modifier != ParameterModifier.Out)
                    .Select(parameter =>
                    {
                        if (!TryGetRefinementConstraint(
                                parameter.Name,
                                out var constraint)
                            || !ShouldEmitObligationGuard(
                                Verification.Obligations.ObligationKind.RefinementEntry,
                                parameter.Span,
                                parameter.Name))
                        {
                            return null;
                        }

                        return EmitRefinementCondition(
                            constraint.Predicate,
                            parameter.Name);
                    })
                    .Where(check => check is not null)
                    .ToArray();
                if (initArgs.Length > 0)
                {
                    if (entryChecks.Length > 0)
                    {
                        initArgs[0] = $"({string.Join(" && ", entryChecks)}"
                            + $" ? {initArgs[0]}"
                            + " : throw new ArgumentOutOfRangeException("
                            + "\"constructor parameter\", "
                            + "\"Constructor refinement violated\"))";
                    }
                }
                else if (entryChecks.Length > 0)
                {
                    ReportConstructorRefinementInitializerNotLowered(node);
                }
                var renderedInitArgs = string.Join(", ", initArgs);
                initializerStr = node.Initializer.IsBaseCall
                    ? $" : base({renderedInitArgs})"
                    : $" : this({renderedInitArgs})";
            }

            AppendLine($"{visibility} {ctorName}({parameters}){initializerStr}");
        }
        AppendLine("{");
        Indent();

        foreach (var pre in node.Preconditions)
        {
            AppendLine(Visit(pre));
        }
        EmitRefinementParameterGuards(node.Parameters);

        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(OperatorOverloadNode node)
    {
        _currentFunctionId = node.Id;
        _currentPostconditionIndex = 0;

        ResetDeclScopes(node.Parameters, node);

        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        EmitDocComment(node);
        EmitCSharpAttributes(node.CSharpAttributes);

        var returnTypeName = node.Output?.TypeName ?? "void";
        var isIterator = ContainsYieldStatements(node.Body);
        var returnShape = GetCallableReturnShape(
            returnTypeName,
            isAsync: false,
            isIterator);
        var hasReturnRefinement =
            _refinementTypes.ContainsKey(returnTypeName);
        var previousYieldRefinement = _currentYieldRefinement;
        _currentYieldRefinement = hasReturnRefinement && isIterator
            ? returnTypeName
            : null;
        _inlineReturnGuardCounter = 0;
        var parameters = string.Join(", ", node.Parameters.Select(p => Visit(p)));

        if (node.IsConversion)
        {
            // implicit/explicit operator: public static implicit operator TargetType(SourceType value)
            AppendLine($"public static {node.OperatorToken} operator {returnShape.DeclarationType}({parameters})");
        }
        else
        {
            AppendLine($"public static {returnShape.DeclarationType} operator {node.OperatorToken}({parameters})");
        }

        AppendLine("{");
        Indent();

        foreach (var pre in node.Preconditions)
        {
            AppendLine(Visit(pre));
        }
        EmitRefinementParameterGuards(node.Parameters);

        EmitCallableBody(
            node.Body,
            node.Parameters,
            Array.Empty<TypeParameterNode>(),
            node.Postconditions
                .Select(postcondition => new PostconditionEmission(postcondition))
                .ToArray(),
            $"operator {node.OperatorToken}",
            node.Span,
            returnShape,
            returnTypeName,
            isIterator);

        Dedent();
        AppendLine("}");
        _currentYieldRefinement = previousYieldRefinement;

        return "";
    }

    public string Visit(ConstructorInitializerNode node)
    {
        var args = string.Join(", ", node.Arguments.Select(a => a.Accept(this)));
        return node.IsBaseCall ? $"base({args})" : $"this({args})";
    }

    public string Visit(AssignmentStatementNode node)
    {
        if (node.Target is ArrayAccessNode indexedTarget
            && TryEmitIndexedAssignment(
                indexedTarget,
                "=",
                node.Value,
                out var indexedAssignment))
        {
            return indexedAssignment;
        }

        if (node.Target is TupleLiteralNode tupleTarget)
            return EmitTupleAssignment(node, tupleTarget);

        var target = node.Target.Accept(this);
        var value = node.Value.Accept(this);
        if (node.Target is ReferenceNode reference
            && TryGetRefinementConstraint(
                reference.Name,
                out var refinementConstraint)
            && ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.Subtype,
                node.Span,
                reference.Name,
                [refinementConstraint]))
        {
            return EmitCheckedRefinedAssignment(
                target,
                value,
                refinementConstraint);
        }
        return $"{target} = {value};";
    }

    /// <summary>
    /// #2262: a tuple write to refined variables is checked once all of its stores are done. The
    /// assignment itself is emitted unchanged, so store order is kept for aliased `ref`
    /// parameters, and a refinement that reads another element sees that element's new value.
    /// </summary>
    private string EmitTupleAssignment(AssignmentStatementNode node, TupleLiteralNode tupleTarget)
    {
        var lines = new List<string>
        {
            $"{tupleTarget.Accept(this)} = {node.Value.Accept(this)};"
        };
        foreach (var reference in TupleLiteralNode.AssignedLocations(tupleTarget)
                     .OfType<ReferenceNode>()
                     .DistinctBy(reference => reference.Name))
        {
            if (!TryGetRefinementConstraint(reference.Name, out var constraint)
                || !ShouldEmitObligationGuard(
                    Verification.Obligations.ObligationKind.Subtype,
                    node.Span,
                    reference.Name,
                    [constraint]))
            {
                continue;
            }

            var target = reference.Accept(this);
            lines.Add($"if (!({EmitRefinementCondition(constraint.Predicate, target)})) "
                + "throw new ArgumentOutOfRangeException("
                + $"nameof({target}), \"Value violates {constraint.Description}\");");
        }

        return string.Join(
            Environment.NewLine + new string(' ', _emissionContext.IndentLevel * 4),
            lines);
    }

    public string Visit(CompoundAssignmentStatementNode node)
    {
        var statement = EmitCompoundAssignment(node);
        return $"{_overflowContext} {{ {statement} }}";
    }

    private string EmitCompoundAssignment(CompoundAssignmentStatementNode node)
    {
        var op = node.Operator switch
        {
            CompoundAssignmentOperator.Add => "+=",
            CompoundAssignmentOperator.Subtract => "-=",
            CompoundAssignmentOperator.Multiply => "*=",
            CompoundAssignmentOperator.Divide => "/=",
            CompoundAssignmentOperator.Modulo => "%=",
            CompoundAssignmentOperator.BitwiseAnd => "&=",
            CompoundAssignmentOperator.BitwiseOr => "|=",
            CompoundAssignmentOperator.BitwiseXor => "^=",
            CompoundAssignmentOperator.LeftShift => "<<=",
            CompoundAssignmentOperator.RightShift => ">>=",
            CompoundAssignmentOperator.NullCoalesce => "??=",
            // #774: no silent fallback to "+=" — an unmapped compound operator
            // would change the arithmetic. This switch is exhaustive over the enum.
            _ => throw new ArgumentOutOfRangeException(nameof(node),
                $"Unhandled compound assignment operator: {node.Operator}")
        };
        if (node.Target is ArrayAccessNode indexedTarget
            && TryEmitIndexedAssignment(
                indexedTarget,
                op,
                node.Value,
                out var indexedAssignment))
        {
            return indexedAssignment;
        }

        var target = node.Target.Accept(this);
        var value = node.Value.Accept(this);
        if (node.Target is ReferenceNode reference
            && TryGetRefinementConstraint(
                reference.Name,
                out var refinementConstraint)
            && ShouldEmitObligationGuard(
                Verification.Obligations.ObligationKind.Subtype,
                node.Span,
                reference.Name,
                [refinementConstraint]))
        {
            return EmitCheckedRefinedAssignment(
                target,
                value,
                refinementConstraint,
                op);
        }
        return $"{target} {op} {value};";
    }

    private string EmitCheckedRefinedAssignment(
        string target,
        string value,
        RefinementConstraint constraint,
        string? compoundOperator = null,
        bool restoreTargetOnFailure = false,
        IReadOnlyList<RefinementConstraint>? additionalConstraints = null)
    {
        var candidateName = $"__refinementCandidate{_mutationGuardCounter++}";
        var continuationIndent = Environment.NewLine
            + new string(' ', _emissionContext.IndentLevel * 4);
        var initializeCandidate = compoundOperator is null
            ? $"{MapTypeName(constraint.TypeName)} {candidateName} = {value};"
            : $"var {candidateName} = {target};"
                + continuationIndent
                + $"{candidateName} {compoundOperator} {value};";
        var constraints = new[] { constraint }
            .Concat(additionalConstraints ?? [])
            .Distinct()
            .ToArray();
        var condition = string.Join(
            " && ",
            constraints.Select(item =>
                $"({EmitRefinementCondition(item.Predicate, candidateName)})"));
        var description = string.Join(
            " and ",
            constraints.Select(item => item.Description));
        var checkedAssignment = initializeCandidate
            + continuationIndent
            + $"if (!({condition})) throw new ArgumentOutOfRangeException("
            + $"nameof({target}), \"Value violates {description}\");"
            + continuationIndent
            + $"{target} = {candidateName};";
        if (!restoreTargetOnFailure)
        {
            return checkedAssignment;
        }

        var snapshotName = $"__refinementSnapshot{_mutationGuardCounter++}";
        var nestedIndent = continuationIndent + "    ";
        var nestedAssignment = checkedAssignment.Replace(
            continuationIndent,
            nestedIndent,
            StringComparison.Ordinal);
        return $"var {snapshotName} = {target};"
            + continuationIndent
            + "try"
            + continuationIndent
            + "{"
            + nestedIndent
            + nestedAssignment
            + continuationIndent
            + "}"
            + continuationIndent
            + "catch"
            + continuationIndent
            + "{"
            + nestedIndent
            + $"{target} = {snapshotName};"
            + nestedIndent
            + "throw;"
            + continuationIndent
            + "}";
    }

    private bool TryEmitIndexedAssignment(
        ArrayAccessNode target,
        string assignmentOperator,
        ExpressionNode value,
        out string code)
    {
        if (target.Array is not ReferenceNode reference
            || !TryGetIndexedBound(reference.Name, out var logicalLength))
        {
            code = "";
            return false;
        }

        var array = target.Array.Accept(this);
        var index = target.Index.Accept(this);
        var emittedValue = value.Accept(this);
        if (IsMissingIndexedWitness(logicalLength, out var missingWitness))
        {
            code = "throw new InvalidOperationException("
                + $"\"Indexed-type size witness '{missingWitness}' is unavailable\");";
            return true;
        }
        if (!ShouldEmitObligationGuard(
            Verification.Obligations.ObligationKind.IndexBounds,
            target.Span,
            reference.Name))
        {
            code = $"{array}[{index}] {assignmentOperator} {emittedValue};";
            return true;
        }

        var guardedIndex = $"__calorIndex{_indexGuardCounter++}";
        var continuationIndent = Environment.NewLine
            + new string(' ', _emissionContext.IndentLevel * 4);
        code = $"var {guardedIndex} = {index};"
            + continuationIndent
            + $"if ({guardedIndex} < 0"
            + $" || {guardedIndex} >= {SanitizeIdentifier(logicalLength)})"
            + " throw new IndexOutOfRangeException("
            + "\"Indexed-type bound violated\");"
            + continuationIndent
            + $"{array}[{guardedIndex}] {assignmentOperator} {emittedValue};";
        return true;
    }

    public string Visit(UsingStatementNode node)
    {
        var typePart = node.VariableType is null or "var"
            ? "var"
            : MapTypeName(node.VariableType);
        var namePart = node.VariableName != null ? SanitizeIdentifier(node.VariableName) : "_";
        var resource = node.Resource.Accept(this);

        AppendLine($"using ({typePart} {namePart} = {resource})");
        AppendLine("{");
        Indent();

        PushDeclScope();
        if (node.VariableName != null)
        {
            DeclareVarInScope(namePart); // using resource binding is in scope for the body
        }
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }
        PopDeclScope();

        Dedent();
        AppendLine("}");

        return "";
    }

    // Phase 10: Try/Catch/Finally

    public string Visit(TryStatementNode node)
    {
        AppendLine("try");
        AppendLine("{");
        Indent();

        PushDeclScope();
        foreach (var stmt in node.TryBody)
        {
            EmitStatement(stmt, _emissionContext);
        }
        PopDeclScope();

        Dedent();
        AppendLine("}");

        foreach (var catchClause in node.CatchClauses)
        {
            Visit(catchClause);
        }

        if (node.FinallyBody != null)
        {
            AppendLine("finally");
            AppendLine("{");
            Indent();

            PushDeclScope();
            foreach (var stmt in node.FinallyBody)
            {
                EmitStatement(stmt, _emissionContext);
            }
            PopDeclScope();

            Dedent();
            AppendLine("}");
        }

        return "";
    }

    public string Visit(CatchClauseNode node)
    {
        var catchPart = "catch";
        if (node.ExceptionType != null)
        {
            var exType = MapTypeName(node.ExceptionType);
            if (node.VariableName != null)
            {
                var varName = SanitizeIdentifier(node.VariableName);
                catchPart = $"catch ({exType} {varName})";
            }
            else
            {
                catchPart = $"catch ({exType})";
            }
        }

        if (node.Filter != null)
        {
            var filter = node.Filter.Accept(this);
            catchPart += $" when ({filter})";
        }

        AppendLine(catchPart);
        AppendLine("{");
        Indent();

        PushDeclScope();
        if (node.VariableName != null)
        {
            DeclareVarInScope(SanitizeIdentifier(node.VariableName)); // exception variable is in scope
        }
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }
        PopDeclScope();

        Dedent();
        AppendLine("}");

        return "";
    }

    public string Visit(ThrowStatementNode node)
    {
        if (node.Exception != null)
        {
            var exception = node.Exception.Accept(this);
            if (node.Exception is StringLiteralNode or InterpolatedStringNode)
            {
                return $"throw new System.Exception({exception});";
            }
            if (node.Exception is IntLiteralNode or BoolLiteralNode or FloatLiteralNode or DecimalLiteralNode or CharOperationNode)
            {
                return $"throw new System.Exception({exception}.ToString());";
            }
            return $"throw {exception};";
        }
        return "throw;";
    }

    public string Visit(ThrowExpressionNode node)
    {
        var exception = node.Exception.Accept(this);
        if (node.Exception is StringLiteralNode or InterpolatedStringNode)
        {
            return $"throw new System.Exception({exception})";
        }
        if (node.Exception is IntLiteralNode or BoolLiteralNode or FloatLiteralNode or DecimalLiteralNode or CharOperationNode)
        {
            return $"throw new System.Exception({exception}.ToString())";
        }
        return $"throw {exception}";
    }

    public string Visit(RethrowStatementNode node)
    {
        return "throw;";
    }

    // Phase 11: Lambdas, Delegates, Events

    public string Visit(LambdaParameterNode node)
    {
        if (node.TypeName != null)
        {
            var mappedType = MapTypeName(node.TypeName);
            // A bare "?" with no base type (e.g., from unresolved nullable) produces invalid C#.
            // Drop the type annotation and let C# infer it.
            if (!string.IsNullOrEmpty(mappedType) && mappedType != "?")
            {
                return $"{mappedType} {SanitizeIdentifier(node.Name)}";
            }
        }
        return SanitizeIdentifier(node.Name);
    }

    public string Visit(LambdaExpressionNode node)
        => EmitLambda(node, null);

    private string EmitLambda(LambdaExpressionNode node, string? returnValueType)
    {
        var staticMod = node.IsStatic ? "static " : "";
        var async = node.IsAsync ? "async " : "";
        var parameters = node.Parameters.Count switch
        {
            0 => "()",
            1 when node.Parameters[0].TypeName == null => SanitizeIdentifier(node.Parameters[0].Name),
            _ => "(" + string.Join(", ", node.Parameters.Select(p => Visit(p))) + ")"
        };
        var previousInlineReturnRefinement = _currentInlineReturnRefinement;
        var previousYieldRefinement = _currentYieldRefinement;
        var previousReturnLowering = _currentReturnLowering;
        var previousReturnValueType = _currentReturnValueType;
        var previousParameterTypes = _parameterTypes;
        var previousCapturedNames = _capturedParameterNames.ToArray();
        var inheritsScope = _statementDepth > 0 || _contractExpressionDepth > 0 || _lambdaDepth > 0;
        var previousDeclScopes = _declScopes;
        var previousRefinementScopes = _refinementDeclScopes;
        var previousIndexedScopes = _indexedBoundScopes;
        var previousOutParameters = _outParameterNames;
        var previousFunctionId = _currentFunctionId;
        var loopOwner = ContractVerificationPass.GetLoopInvariantOwner(node);
        var ownsLoopInvariants = loopOwner is { } owner
            && ContractVerificationPass.GetLoopInvariants(owner.Body).Count > 0;
        if (!inheritsScope)
        {
            _declScopes = [new(StringComparer.Ordinal)];
            _refinementDeclScopes = [new(StringComparer.Ordinal)];
            _indexedBoundScopes = [new(StringComparer.Ordinal)];
            _outParameterNames = new(StringComparer.Ordinal);
            _currentFunctionId = null;
        }
        if (ownsLoopInvariants)
            _currentFunctionId = loopOwner?.Id;
        _parameterTypes = inheritsScope
            ? new Dictionary<string, string>(_parameterTypes, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        _capturedParameterNames.Clear();
        if (inheritsScope)
            _capturedParameterNames.UnionWith(previousCapturedNames.Except(node.Parameters.Select(parameter => parameter.Name)));
        IEnumerable<AstNode> lambdaBody = node.StatementBody != null
            ? node.StatementBody
            : node.ExpressionBody != null ? [node.ExpressionBody] : [];
        _capturedParameterNames.UnionWith(FindCapturedNames(lambdaBody, node.Parameters.Select(parameter => parameter.Name)));
        _lambdaDepth++;
        foreach (var parameter in node.Parameters)
        {
            _parameterTypes.Remove(parameter.Name);
            if (parameter.TypeName != null)
                _parameterTypes[parameter.Name] = TypeMapper.CalorToCSharp(parameter.TypeName);
        }
        InvalidateScopeDeclarations(node);
        var previousPostconditionResultShadowDepth =
            _postconditionResultShadowDepth;
        _currentInlineReturnRefinement = null;
        _currentYieldRefinement = null;
        _currentReturnLowering = null;
        _currentReturnValueType = returnValueType;
        if (node.Parameters.Any(parameter =>
                parameter.Name.Equals("result", StringComparison.Ordinal)))
        {
            _postconditionResultShadowDepth++;
        }

        try
        {
            if (node.IsExpressionLambda && node.ExpressionBody != null)
            {
                PushDeclScope();
                RegisterLambdaParameters(node.Parameters);
                string body;
                try
                {
                    body = EmitTypedExpression(node.ExpressionBody, returnValueType);
                }
                finally
                {
                    PopDeclScope();
                }
                return $"{staticMod}{async}{parameters} => {body}";
            }
            else if (node.StatementBody != null && node.StatementBody.Count > 0)
            {
                var lambdaContext = new EmissionContext(indentLevel: 1);
                PushDeclScope();
                RegisterLambdaParameters(node.Parameters);

                string body;
                try
                {
                    foreach (var stmt in node.StatementBody)
                    {
                        EmitStatement(stmt, lambdaContext);
                    }
                    body = lambdaContext.Writer.ToString().TrimEnd();
                }
                finally
                {
                    PopDeclScope();
                }

                return $"{staticMod}{async}{parameters} => {{\n{body}\n}}";
            }

            return $"{staticMod}{async}{parameters} => default";
        }
        finally
        {
            _currentInlineReturnRefinement = previousInlineReturnRefinement;
            _currentYieldRefinement = previousYieldRefinement;
            _currentReturnLowering = previousReturnLowering;
            _currentReturnValueType = previousReturnValueType;
            _parameterTypes = previousParameterTypes;
            _capturedParameterNames.Clear();
            _capturedParameterNames.UnionWith(previousCapturedNames);
            _lambdaDepth--;
            if (!inheritsScope)
            {
                _declScopes = previousDeclScopes;
                _refinementDeclScopes = previousRefinementScopes;
                _indexedBoundScopes = previousIndexedScopes;
                _outParameterNames = previousOutParameters;
                _currentFunctionId = previousFunctionId;
            }
            if (ownsLoopInvariants)
                _currentFunctionId = previousFunctionId;
            _postconditionResultShadowDepth =
                previousPostconditionResultShadowDepth;
        }
    }

    private void RegisterLambdaParameters(
        IReadOnlyList<LambdaParameterNode> parameters)
    {
        foreach (var parameter in parameters)
        {
            var name = SanitizeIdentifier(parameter.Name);
            var known = _parameterTypes.TryGetValue(parameter.Name, out var type);
            DeclareVarInScope(name);
            if (known)
                _parameterTypes[parameter.Name] = type!;
            DeclareRefinementInScope(name, null);
            DeclareIndexedBoundInScope(name, null);
        }

        foreach (var parameter in parameters)
        {
            if (parameter.TypeName is null)
            {
                // #1529 review: a lambda parameter typed by its target delegate carries the
                // delegate parameter's named refinement, so writes to it are guarded.
                if (_inferredRefinements.TryGetValue(parameter, out var inferredName)
                    && _refinementTypes.TryGetValue(inferredName, out var inferredRefinement))
                {
                    DeclareRefinementInScope(
                        SanitizeIdentifier(parameter.Name),
                        NamedRefinementConstraint(inferredRefinement));
                }
                continue;
            }

            var name = SanitizeIdentifier(parameter.Name);
            if (_refinementTypes.TryGetValue(parameter.TypeName, out var refinementType))
            {
                DeclareRefinementInScope(name, NamedRefinementConstraint(refinementType));
            }

            var indexedTypeName = parameter.TypeName;
            var genericIndex = indexedTypeName.IndexOf('<');
            if (genericIndex > 0)
                indexedTypeName = indexedTypeName[..genericIndex];
            if (_indexedTypes.TryGetValue(indexedTypeName, out var indexedType))
            {
                var hasWitness = parameters.Any(candidate =>
                    string.Equals(
                        SanitizeIdentifier(candidate.Name),
                        SanitizeIdentifier(indexedType.SizeParam),
                        StringComparison.Ordinal));
                DeclareIndexedBoundInScope(
                    name,
                    hasWitness
                        ? indexedType.SizeParam
                        : $"missing:{indexedType.SizeParam}");
            }
        }
    }

    public string Visit(DelegateDefinitionNode node)
    {
        EmitDocComment(node);
        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        var name = SanitizeIdentifier(node.Name);
        var returnType = node.Output?.TypeName ?? "void";
        var mappedReturnType = MapTypeName(returnType);
        var parameters = string.Join(", ", node.Parameters.Select(p => Visit(p)));

        AppendLine($"public delegate {mappedReturnType} {name}({parameters});");
        return "";
    }

    public string Visit(EventDefinitionNode node)
    {
        var previousFunctionId = _currentFunctionId;
        var loopOwner = ContractVerificationPass.GetLoopInvariantOwner(node);
        var ownsLoopInvariants = loopOwner is { } owner
            && ContractVerificationPass.GetLoopInvariants(owner.Body).Count > 0;
        if (ownsLoopInvariants)
            _currentFunctionId = node.Id;
        EmitDocComment(node);
        if (CallableOrigin is { } origin)
            AppendLine(origin(node));
        var visibility = node.Visibility switch
        {
            Visibility.Public => "public",
            Visibility.ProtectedInternal => "protected internal",
            Visibility.PrivateProtected => "private protected",
            Visibility.Internal => "internal",
            Visibility.Protected => "protected",
            Visibility.Private => "private",
            _ => "public"
        };

        var eventName = SanitizeIdentifier(node.Name);
        var delegateType = MapTypeName(node.DelegateType);
        var staticModifier = node.IsStatic ? " static" : "";

        if (node.HasAccessors)
        {
            AppendLine($"{visibility}{staticModifier} event {delegateType} {eventName}");
            AppendLine("{");
            Indent();

            if (node.AddBody != null)
            {
                ResetDeclScopes();
                AppendLine("add");
                AppendLine("{");
                Indent();
                foreach (var stmt in node.AddBody)
                {
                    EmitStatement(stmt, _emissionContext);
                }
                Dedent();
                AppendLine("}");
            }

            if (node.RemoveBody != null)
            {
                ResetDeclScopes();
                AppendLine("remove");
                AppendLine("{");
                Indent();
                foreach (var stmt in node.RemoveBody)
                {
                    EmitStatement(stmt, _emissionContext);
                }
                Dedent();
                AppendLine("}");
            }

            Dedent();
            AppendLine("}");
        }
        else
        {
            AppendLine($"{visibility}{staticModifier} event {delegateType} {eventName};");
        }

        if (ownsLoopInvariants)
            _currentFunctionId = previousFunctionId;
        return "";
    }

    public string Visit(EventSubscribeNode node)
    {
        var @event = node.Event.Accept(this);
        var handler = node.Handler.Accept(this);
        return $"{@event} += {handler};";
    }

    public string Visit(EventUnsubscribeNode node)
    {
        var @event = node.Event.Accept(this);
        var handler = node.Handler.Accept(this);
        return $"{@event} -= {handler};";
    }

    // Phase 12: Async/Await

    public string Visit(AwaitExpressionNode node)
    {
        var awaited = EmitGroupedOperand(node.Awaited);

        // Handle ConfigureAwait if specified
        if (node.ConfigureAwait.HasValue)
        {
            var configValue = node.ConfigureAwait.Value ? "true" : "false";
            return $"await {awaited}.ConfigureAwait({configValue})";
        }

        return $"await {awaited}";
    }

    // Phase 9: String Interpolation and Modern Operators

    public string Visit(InterpolatedStringNode node)
    {
        if (node.IsUtf8)
        {
            throw new InvalidOperationException(
                "Interpolated UTF-8 string literals are not supported");
        }

        if (node.Parts.Count > 0
            && node.Parts.All(part =>
                part is InterpolatedStringTextNode
                || part is InterpolatedStringExpressionNode
                {
                    Intent: InterpolationPartIntent.LiteralPlaceholder
                }))
        {
            var literal = new StringBuilder();
            foreach (var part in node.Parts)
            {
                if (part is InterpolatedStringTextNode text)
                    literal.Append(text.Text);
                else if (part is InterpolatedStringExpressionNode expression)
                    literal.Append("${").Append(GetInterpolationSource(expression)).Append('}');
            }
            return Visit(new StringLiteralNode(node.Span, literal.ToString())
            {
                IsMultiline = node.IsMultiline,
                IsUtf8 = node.IsUtf8
            });
        }

        var sb = new StringBuilder();
        var useVerbatim = node.IsMultiline
            && node.Parts.OfType<InterpolatedStringTextNode>().Any(part => part.Text.Contains('\n'));
        sb.Append(useVerbatim ? "$@\"" : "$\"");

        foreach (var part in node.Parts)
        {
            if (part is InterpolatedStringTextNode textPart)
            {
                var escaped = useVerbatim
                    ? textPart.Text
                        .Replace("\"", "\"\"")
                        .Replace("{", "{{")
                        .Replace("}", "}}")
                    : textPart.Text
                        .Replace("\\", "\\\\")
                        .Replace("\"", "\\\"")
                        .Replace("\n", "\\n")
                        .Replace("\r", "\\r")
                        .Replace("\t", "\\t")
                        .Replace("\0", "\\0")
                        .Replace("{", "{{")
                        .Replace("}", "}}");
                sb.Append(escaped);
            }
            else if (part is InterpolatedStringExpressionNode exprPart)
            {
                if (exprPart.Intent == InterpolationPartIntent.LiteralPlaceholder)
                {
                    sb.Append("${{");
                    sb.Append(GetInterpolationSource(exprPart));
                    sb.Append("}}");
                    continue;
                }

                sb.Append("{");
                sb.Append(exprPart.Expression.Accept(this));
                if (!string.IsNullOrEmpty(exprPart.AlignmentClause))
                {
                    sb.Append(",");
                    sb.Append(exprPart.AlignmentClause);
                }
                if (!string.IsNullOrEmpty(exprPart.FormatSpecifier))
                {
                    sb.Append(":");
                    sb.Append(exprPart.FormatSpecifier);
                }
                sb.Append("}");
            }
        }

        sb.Append("\"");
        return sb.ToString();
    }

    private string GetInterpolationSource(InterpolatedStringExpressionNode node)
    {
        if (!string.IsNullOrEmpty(node.SourceText))
            return node.SourceText;

        var alignment = !string.IsNullOrEmpty(node.AlignmentClause) ? $",{node.AlignmentClause}" : "";
        var format = !string.IsNullOrEmpty(node.FormatSpecifier) ? $":{node.FormatSpecifier}" : "";
        return $"{node.Expression.Accept(this)}{alignment}{format}";
    }

    public string Visit(InterpolatedStringTextNode node)
    {
        // This is typically only called standalone, not as part of interpolation
        return node.Text;
    }

    public string Visit(InterpolatedStringExpressionNode node)
    {
        // This is typically only called standalone, not as part of interpolation
        var alignment = !string.IsNullOrEmpty(node.AlignmentClause) ? $",{node.AlignmentClause}" : "";
        var format = !string.IsNullOrEmpty(node.FormatSpecifier) ? $":{node.FormatSpecifier}" : "";
        return $"{node.Expression.Accept(this)}{alignment}{format}";
    }

    public string Visit(NullCoalesceNode node)
    {
        var left = node.Left.Accept(this);
        var right = node.Right.Accept(this);
        if (GetOperandPrecedence(node.Left) <= 2)
            left = $"({left})";
        if (GetOperandPrecedence(node.Right) < 2 && node.Right is not ThrowExpressionNode)
            right = $"({right})";
        return $"{left} ?? {right}";
    }

    public string Visit(NullConditionalNode node)
    {
        var target = EmitGroupedOperand(node.Target);
        return $"{target}?.{SanitizeIdentifier(node.MemberName)}";
    }

    public string Visit(RangeExpressionNode node)
    {
        var start = node.Start == null ? "" : EmitGroupedOperand(node.Start);
        var end = node.End == null ? "" : EmitGroupedOperand(node.End);
        return $"{start}..{end}";
    }

    public string Visit(IndexFromEndNode node)
    {
        var offset = EmitGroupedOperand(node.Offset);
        return $"^{offset}";
    }

    // Phase 10: Advanced Patterns

    public string Visit(WithExpressionNode node)
    {
        var target = EmitGroupedOperand(node.Target);
        var assignments = string.Join(", ", node.Assignments.Select(a =>
            $"{SanitizeIdentifier(a.PropertyName)} = {a.Value.Accept(this)}"));
        return $"{target} with {{ {assignments} }}";
    }

    public string Visit(WithPropertyAssignmentNode node)
    {
        var value = node.Value.Accept(this);
        return $"{SanitizeIdentifier(node.PropertyName)} = {value}";
    }

    public string Visit(PositionalPatternNode node)
    {
        var patterns = string.Join(", ", node.Patterns.Select(p => p.Accept(this)));
        return $"{MapTypeName(node.TypeName)}({patterns})";
    }

    public string Visit(PropertyPatternNode node)
    {
        var matches = string.Join(", ", node.Matches.Select(m => m.Accept(this)));
        var typePart = string.IsNullOrEmpty(node.TypeName) ? "" : MapTypeName(node.TypeName) + " ";
        return $"{typePart}{{ {matches} }}";
    }

    public string Visit(PropertyMatchNode node)
    {
        var pattern = node.Pattern.Accept(this);
        return $"{SanitizeIdentifier(node.PropertyName)}: {pattern}";
    }

    public string Visit(RelationalPatternNode node)
    {
        var value = node.Value.Accept(this);
        var op = node.Operator.ToLowerInvariant() switch
        {
            "lt" => "<",
            "lte" => "<=",
            "gt" => ">",
            "gte" => ">=",
            "eq" => "",
            _ => node.Operator
        };
        return string.IsNullOrEmpty(op) ? value : $"{op} {value}";
    }

    public string Visit(ListPatternNode node)
    {
        var parts = new List<string>();
        var sliceText = node.SlicePattern == null ? null
            : node.SlicePattern.Name == "_" ? ".."
            : $"..{node.SlicePattern.Accept(this)}";

        for (int i = 0; i < node.Patterns.Count; i++)
        {
            if (sliceText != null && i == node.SliceIndex)
            {
                parts.Add(sliceText);
            }
            parts.Add(node.Patterns[i].Accept(this));
        }
        // Slice at end (or no non-slice patterns before it)
        if (sliceText != null && node.SliceIndex >= node.Patterns.Count)
        {
            parts.Add(sliceText);
        }
        return $"[{string.Join(", ", parts)}]";
    }

    public string Visit(VarPatternNode node)
    {
        return $"var {SanitizeIdentifier(node.Name)}";
    }

    public string Visit(ConstantPatternNode node)
    {
        return node.Value.Accept(this);
    }

    public string Visit(NegatedPatternNode node) => EmitPattern(node);

    public string Visit(OrPatternNode node) => EmitPattern(node);

    public string Visit(AndPatternNode node) => EmitPattern(node);

    #region Extended Features Visit Methods

    /// <summary>
    /// Emits Debug.Assert for an inline example/test.
    /// </summary>
    public string Visit(ExampleNode node)
    {
        var expr = node.Expression.Accept(this);
        var expected = node.Expected.Accept(this);
        var message = node.Message ?? $"Example {node.Id ?? ""}";
        return $"System.Diagnostics.Debug.Assert(object.Equals({expr}, {expected}), \"{EscapeString(message)}\");";
    }

    /// <summary>
    /// Emits a structured comment for issues (TODO, FIXME, HACK).
    /// </summary>
    public string Visit(IssueNode node)
    {
        var idPart = node.Id != null ? $"[{node.Id}]" : "";
        var categoryPart = node.Category != null ? $"({node.Category})" : "";
        var priorityPart = node.Priority != IssuePriority.Medium ? $" [{node.Priority}]" : "";
        return $"// {node.Kind.ToString().ToUpperInvariant()}{idPart}{categoryPart}{priorityPart}: {node.Description}";
    }

    /// <summary>
    /// Emits nothing for dependency nodes (used as part of Uses/UsedBy).
    /// </summary>
    public string Visit(DependencyNode node)
    {
        var versionPart = node.Version != null ? $"@{node.Version}" : "";
        var optionalPart = node.IsOptional ? "?" : "";
        return $"{node.Target}{versionPart}{optionalPart}";
    }

    /// <summary>
    /// Emits a comment for USES declarations.
    /// </summary>
    public string Visit(UsesNode node)
    {
        if (node.Dependencies.Count == 0)
            return "";

        var deps = string.Join(", ", node.Dependencies.Select(d => d.Accept(this)));
        return $"// USES: {deps}";
    }

    /// <summary>
    /// Emits a comment for USEDBY declarations.
    /// </summary>
    public string Visit(UsedByNode node)
    {
        if (node.Dependents.Count == 0 && !node.HasUnknownCallers)
            return "";

        var deps = string.Join(", ", node.Dependents.Select(d => d.Accept(this)));
        var unknownPart = node.HasUnknownCallers ? (deps.Length > 0 ? ", [external]" : "[external]") : "";
        return $"// USEDBY: {deps}{unknownPart}";
    }

    /// <summary>
    /// Emits a comment for ASSUME declarations.
    /// </summary>
    public string Visit(AssumeNode node)
    {
        var categoryPart = node.Category.HasValue ? $"[{node.Category.Value.ToString().ToLowerInvariant()}]" : "";
        return $"// ASSUME{categoryPart}: {node.Description}";
    }

    /// <summary>
    /// Emits a comment for COMPLEXITY declarations.
    /// </summary>
    public string Visit(ComplexityNode node)
    {
        var parts = new List<string>();
        var prefix = node.IsWorstCase ? "Worst-case " : "";

        if (node.TimeComplexity.HasValue)
            parts.Add($"time: {FormatComplexity(node.TimeComplexity.Value)}");
        if (node.SpaceComplexity.HasValue)
            parts.Add($"space: {FormatComplexity(node.SpaceComplexity.Value)}");
        if (node.CustomExpression != null)
            parts.Add(node.CustomExpression);

        if (parts.Count == 0)
            return "";

        return $"// COMPLEXITY: {prefix}{string.Join(", ", parts)}";
    }

    private static string FormatComplexity(ComplexityClass c)
    {
        return c switch
        {
            ComplexityClass.O1 => "O(1)",
            ComplexityClass.OLogN => "O(log n)",
            ComplexityClass.ON => "O(n)",
            ComplexityClass.ONLogN => "O(n log n)",
            ComplexityClass.ON2 => "O(n²)",
            ComplexityClass.ON3 => "O(n³)",
            ComplexityClass.O2N => "O(2ⁿ)",
            ComplexityClass.ONFact => "O(n!)",
            _ => c.ToString()
        };
    }

    /// <summary>
    /// Emits a comment for SINCE declarations.
    /// </summary>
    public string Visit(SinceNode node)
    {
        return $"// SINCE: {node.Version}";
    }

    /// <summary>
    /// Emits an [Obsolete] attribute for DEPRECATED declarations.
    /// </summary>
    public string Visit(DeprecatedNode node)
    {
        var parts = new List<string>();
        parts.Add($"Deprecated since {node.SinceVersion}");

        if (node.Replacement != null)
            parts.Add($"Use {node.Replacement} instead");
        if (node.Reason != null)
            parts.Add(node.Reason);
        if (node.RemovedInVersion != null)
            parts.Add($"Will be removed in {node.RemovedInVersion}");

        var message = string.Join(". ", parts);
        return $"[System.Obsolete(\"{EscapeString(message)}\")]";
    }

    /// <summary>
    /// Emits a comment for BREAKING declarations.
    /// </summary>
    public string Visit(BreakingChangeNode node)
    {
        return $"// BREAKING CHANGE ({node.Version}): {SymbolDisplay.FormatLiteral(node.Description, quote: false)}";
    }

    /// <summary>
    /// Emits documentation comment for a DECISION record.
    /// </summary>
    public string Visit(DecisionNode node)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// DECISION[{node.Id}]: {node.Title}");
        sb.AppendLine($"// Chosen: {node.ChosenOption}");
        foreach (var reason in node.ChosenReasons)
        {
            sb.AppendLine($"//   Reason: {reason}");
        }
        foreach (var rejected in node.RejectedOptions)
        {
            var rejectedText = Visit(rejected);
            foreach (var line in rejectedText.Split('\n'))
            {
                sb.AppendLine(line);
            }
        }
        if (node.Context != null)
            sb.AppendLine($"// Context: {node.Context}");
        if (node.Date.HasValue)
            sb.AppendLine($"// Date: {node.Date.Value:yyyy-MM-dd}");
        if (node.Author != null)
            sb.AppendLine($"// Author: {node.Author}");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Emits documentation for a rejected option in a decision record.
    /// </summary>
    public string Visit(RejectedOptionNode node)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// Rejected: {node.Name}");
        foreach (var reason in node.Reasons)
        {
            sb.AppendLine($"//   Reason: {reason}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Emits a comment for CONTEXT partial view markers.
    /// </summary>
    public string Visit(ContextNode node)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// CONTEXT{(node.IsPartial ? " (partial)" : "")}");

        if (node.VisibleFiles.Count > 0)
        {
            sb.AppendLine("// Visible:");
            foreach (var file in node.VisibleFiles)
            {
                sb.AppendLine($"//   - {file.FilePath}{(file.Description != null ? $" ({file.Description})" : "")}");
            }
        }

        if (node.HiddenFiles.Count > 0)
        {
            sb.AppendLine("// Hidden:");
            foreach (var file in node.HiddenFiles)
            {
                sb.AppendLine($"//   - {file.FilePath}{(file.Description != null ? $" ({file.Description})" : "")}");
            }
        }

        if (node.FocusTarget != null)
            sb.AppendLine($"// Focus: {node.FocusTarget}");

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Emits a comment for FILE references.
    /// </summary>
    public string Visit(FileRefNode node)
    {
        var descPart = node.Description != null ? $" ({node.Description})" : "";
        return $"// FILE: {node.FilePath}{descPart}";
    }

    /// <summary>
    /// Emits a property-based test method stub.
    /// </summary>
    public string Visit(PropertyTestNode node)
    {
        var quantifiers = node.Quantifiers.Count > 0
            ? $"∀{string.Join(",", node.Quantifiers)}: "
            : "";
        var predicate = node.Predicate.Accept(this);
        return $"// PROPERTY: {quantifiers}{predicate}";
    }

    /// <summary>
    /// Emits a comment for LOCK declarations.
    /// </summary>
    public string Visit(LockNode node)
    {
        var parts = new List<string> { $"agent={node.AgentId}" };
        if (node.Acquired.HasValue)
            parts.Add($"acquired={node.Acquired.Value:O}");
        if (node.Expires.HasValue)
            parts.Add($"expires={node.Expires.Value:O}");

        return $"// LOCK: {string.Join(", ", parts)}";
    }

    /// <summary>
    /// Emits a comment for AUTHOR declarations.
    /// </summary>
    public string Visit(AuthorNode node)
    {
        var parts = new List<string> { $"agent={node.AgentId}", $"date={node.Date:yyyy-MM-dd}" };
        if (node.TaskId != null)
            parts.Add($"task={node.TaskId}");

        return $"// AUTHOR: {string.Join(", ", parts)}";
    }

    /// <summary>
    /// Emits a comment for TASK references.
    /// </summary>
    public string Visit(TaskRefNode node)
    {
        return $"// TASK[{node.TaskId}]: {node.Description}";
    }

    #endregion

    private static string? GetLiteralTypeName(ExpressionNode expr)
    {
        return expr switch
        {
            IntLiteralNode integer => integer.IsUnsigned
                ? integer.IsLong ? "ulong" : "uint"
                : integer.IsLong ? "long" : "int",
            FloatLiteralNode { IsSingle: true } => "float",
            FloatLiteralNode { IsDecimal: true } or DecimalLiteralNode => "decimal",
            FloatLiteralNode => "double",
            BoolLiteralNode => "bool",
            StringLiteralNode => "string",
            CharOperationNode { Operation: CharOp.CharLiteral } => "char",
            ReferenceNode { IsNullLiteral: true } => "object",
            _ => null
        };
    }

    private static UsingDirectiveKey GetUsingDirectiveKey(UsingDirectiveNode node)
        => new(
            node.Namespace,
            node.Alias,
            node.IsStatic,
            node.IsGlobal,
            node.NamespaceScopeId);

    private static IEnumerable<string> OrderRequiredNamespaces(
        IEnumerable<string> namespaces)
    {
        string[] preferredOrder =
        [
            "System",
            "Calor.Runtime",
            "System.Collections.Generic",
            "System.IO",
            "System.Linq",
            "System.Net.Http",
            "System.Text",
            "System.Threading",
            "System.Threading.Tasks"
        ];

        return namespaces
            .OrderBy(ns =>
            {
                var index = Array.IndexOf(preferredOrder, ns);
                return index >= 0 ? index : preferredOrder.Length;
            })
            .ThenBy(ns => ns, StringComparer.Ordinal);
    }

    private void RequireNamespace(string @namespace)
        => _requiredNamespaces.Add(@namespace);

    private void RegisterTypeDependencies(string mappedType)
    {
        foreach (var identifier in EnumerateIdentifierTokens(mappedType))
        {
            switch (identifier)
            {
                case "List":
                case "Dictionary":
                case "HashSet":
                case "IEnumerable":
                case "IEnumerator":
                case "IList":
                case "IDictionary":
                case "ICollection":
                case "ISet":
                case "IReadOnlyList":
                case "IReadOnlyCollection":
                case "IReadOnlyDictionary":
                case "IReadOnlySet":
                case "IAsyncEnumerable":
                case "IAsyncEnumerator":
                case "KeyValuePair":
                    RequireNamespace("System.Collections.Generic");
                    break;
                case "Task":
                case "ValueTask":
                    RequireNamespace("System.Threading.Tasks");
                    break;
                case "CancellationToken":
                    RequireNamespace("System.Threading");
                    break;
                case "File":
                case "Directory":
                case "Path":
                case "Stream":
                case "MemoryStream":
                case "StreamReader":
                case "StreamWriter":
                case "FileInfo":
                case "DirectoryInfo":
                    RequireNamespace("System.IO");
                    break;
                case "HttpClient":
                case "HttpRequestMessage":
                case "HttpResponseMessage":
                    RequireNamespace("System.Net.Http");
                    break;
                case "StringBuilder":
                    RequireNamespace("System.Text");
                    break;
                case "Enumerable":
                    RequireNamespace("System.Linq");
                    break;
                case "ContractViolationException":
                    RequireNamespace("Calor.Runtime");
                    break;
            }
        }
    }

    private void RegisterQualifiedNameDependencies(string name)
    {
        var identifiers = EnumerateIdentifierTokens(name).ToArray();
        if (identifiers.Length == 0)
            return;

        RegisterTypeDependencies(name);

        RegisterLinqMethodDependency(identifiers[^1]);
    }

    private void RegisterLinqMethodDependency(string methodName)
    {
        if (methodName is
            "Select" or "Where" or "Any" or "All" or "First" or
            "FirstOrDefault" or "OrderBy" or "OrderByDescending" or
            "GroupBy" or "ToList" or "ToArray" or "Count" or "Single" or
            "SingleOrDefault")
        {
            RequireNamespace("System.Linq");
        }
    }

    private string MapTypeName(string calorType)
    {
        // Check indexed type erasure: SizedList → List, NonEmptyArr → int[], etc.
        var baseTypeName = calorType;
        var genericIdx = calorType.IndexOf('<');
        var lookupName = genericIdx > 0 ? calorType.Substring(0, genericIdx) : calorType;
        if (_indexedTypeErasure.TryGetValue(lookupName, out var erasedBase))
        {
            // Preserve generic arguments: SizedList<i32> → List<int>
            baseTypeName = genericIdx > 0
                ? erasedBase + calorType.Substring(genericIdx)
                : erasedBase;
        }
        else if (_refinementTypes.TryGetValue(lookupName, out var refinementType))
        {
            baseTypeName = ResolveRefinementBaseType(refinementType);
        }

        // Use the centralized TypeMapper for every type-bearing position, then
        // sanitize qualified identifiers without corrupting C# type syntax.
        var mappedType = TypeMapper.CalorToCSharp(baseTypeName);
        RegisterTypeDependencies(mappedType);
        return SanitizeTypeName(mappedType);
    }

    private string ResolveRefinementBaseType(RefinementTypeNode refinementType)
    {
        var baseTypeName = refinementType.BaseTypeName;
        var visited = new HashSet<string>(StringComparer.Ordinal)
        {
            refinementType.Name
        };
        while (_refinementTypes.TryGetValue(baseTypeName, out var baseRefinement)
               && visited.Add(baseRefinement.Name))
        {
            baseTypeName = baseRefinement.BaseTypeName;
        }
        return baseTypeName;
    }

    private ExpressionNode GetEffectiveRefinementPredicate(
        RefinementTypeNode refinementType)
    {
        var predicates = new Stack<ExpressionNode>();
        var current = refinementType;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(current.Name))
        {
            predicates.Push(current.Predicate);
            if (!_refinementTypes.TryGetValue(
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
    /// Wraps a return type in IEnumerable for iterator methods.
    /// </summary>
    private static string WrapInIEnumerable(string returnType)
    {
        // Don't wrap types that are already IEnumerable/IEnumerator
        if (returnType.StartsWith("IEnumerable<", StringComparison.Ordinal) ||
            returnType == "IEnumerable" ||
            returnType.StartsWith("IEnumerator<", StringComparison.Ordinal) ||
            returnType == "IEnumerator")
        {
            return returnType;
        }

        // void -> IEnumerable, T -> IEnumerable<T>
        return returnType == "void" ? "IEnumerable" : $"IEnumerable<{returnType}>";
    }

    /// <summary>
    /// Checks whether a statement list contains any yield statements.
    /// </summary>
    private static bool ContainsYieldStatements(
        IReadOnlyList<StatementNode> statements) =>
        TraverseStatements(statements).Any(statement =>
            statement is YieldReturnStatementNode or YieldBreakStatementNode);

    internal static string SanitizeIdentifier(string name)
    {
        return name.Contains('.') || name.Contains("::", StringComparison.Ordinal)
            ? SanitizeQualifiedName(name)
            : SanitizeSingleIdentifier(name);
    }

    private static string SanitizeSingleIdentifier(string name)
    {
        // Replace any characters that aren't valid in C# identifiers
        var sb = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
            }
        }

        var result = sb.ToString();
        if (result.Length == 0)
        {
            return "_";
        }

        // Ensure identifier doesn't start with a digit
        if (result.Length > 0 && char.IsDigit(result[0]))
        {
            result = "_" + result;
        }

        // Literal, receiver and predefined-type syntax is handled by its visitors,
        // not by identifier escaping.
        if (Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(result)
            != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None)
        {
            return "@" + result;
        }

        return result switch
        {
            // Contextual keywords that conflict when used as identifiers
            "var" or "dynamic" or "yield" or "async" or "await" or
            "nameof" or "when"
            => "@" + result,
            _ => result
        };
    }

    private static readonly HashSet<string> PredefinedTypeKeywords =
    [
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long",
        "ulong", "nint", "nuint", "char", "float", "double", "decimal",
        "string", "object", "dynamic", "void"
    ];

    private static string SanitizeQualifiedName(string name)
    {
        name = TypeMapper.CalorToCSharpQualifiedName(name);
        return RewriteIdentifierTokens(
            name,
            (identifier, start, end) =>
            {
                var next = end;
                while (next < name.Length && char.IsWhiteSpace(name[next]))
                    next++;
                if (start == 0
                    && next < name.Length
                    && ((identifier is "this" or "base" && name[next] == '.')
                        || (identifier == "global"
                            && name.AsSpan(next).StartsWith("::", StringComparison.Ordinal))))
                {
                    return identifier;
                }
                if (PredefinedTypeKeywords.Contains(identifier)
                    && ((next < name.Length && name[next] == '.')
                        || IsInsideGenericTypeArgument(name, start)))
                {
                    return identifier;
                }

                return SanitizeSingleIdentifier(identifier);
            });
    }

    private static bool IsInsideGenericTypeArgument(string text, int offset)
    {
        var depth = 0;
        for (var i = 0; i < offset; i++)
        {
            if (text[i] == '<')
                depth++;
            else if (text[i] == '>' && depth > 0)
                depth--;
        }
        return depth > 0;
    }

    private static string SanitizeTypeName(string name)
        => RewriteIdentifierTokens(
            name,
            (identifier, _, _) =>
                identifier == "global" || PredefinedTypeKeywords.Contains(identifier)
                    ? identifier
                    : SanitizeSingleIdentifier(identifier));

    private static string RewriteIdentifierTokens(
        string text,
        Func<string, int, int, string> rewrite)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            var tokenStart = i;
            if (text[i] == '@'
                && i + 1 < text.Length
                && IsIdentifierStart(text[i + 1]))
            {
                i++;
                tokenStart = i;
            }

            if (!IsIdentifierStart(text[i]))
            {
                result.Append(text[i]);
                i++;
                continue;
            }

            i++;
            while (i < text.Length && IsIdentifierPart(text[i]))
                i++;

            var identifier = text[tokenStart..i];
            result.Append(rewrite(identifier, tokenStart, i));
        }

        return result.ToString();
    }

    private static IEnumerable<string> EnumerateIdentifierTokens(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '@'
                && i + 1 < text.Length
                && IsIdentifierStart(text[i + 1]))
            {
                i++;
            }

            if (!IsIdentifierStart(text[i]))
            {
                i++;
                continue;
            }

            var start = i++;
            while (i < text.Length && IsIdentifierPart(text[i]))
                i++;
            yield return text[start..i];
        }
    }

    private static bool IsIdentifierStart(char value)
        => value == '_' || char.IsLetter(value);

    private static bool IsIdentifierPart(char value)
        => value == '_' || char.IsLetterOrDigit(value);

    private static string SanitizeNamespace(string name)
    {
        return string.Join(
            ".",
            name.Split('.').Select(SanitizeSingleIdentifier));
    }

    /// <summary>
    /// Emits C#-style attributes.
    /// </summary>
    private void EmitCSharpAttributes(IReadOnlyList<CalorAttributeNode> attributes)
    {
        foreach (var attr in attributes)
        {
            AppendLine(Visit(attr));
        }
    }

    /// <summary>
    /// #1647: writes a declaration's Calor documentation (<c>///</c> lines) back as a C# XML doc
    /// comment. A migrated library that builds with GenerateDocumentationFile and warnings as
    /// errors (Serilog) otherwise fails with CS1591 on every public member. Cross-references the
    /// converter kept as text (<c>@throws</c>, <c>@see</c>) stay text: a cref the generated file
    /// cannot resolve would fail the same build with CS1574.
    /// </summary>
    private void EmitDocComment(AstNode node)
    {
        foreach (var line in DocumentationXml(node.DocComment))
            AppendLine("/// " + line);
    }

    internal static IReadOnlyList<string> DocumentationXml(string? calorDoc)
    {
        if (string.IsNullOrWhiteSpace(calorDoc))
            return [];
        var summary = new List<string>();
        var sections = new List<(string Tag, string? Name, List<string> Text)>();
        List<string> current = summary;
        foreach (var raw in calorDoc.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            var tag = System.Text.RegularExpressions.Regex.Match(line, @"^@([A-Za-z]+)\b\s*(.*)$");
            if (!tag.Success)
            {
                current.Add(line);
                continue;
            }
            var (name, text) = (tag.Groups[1].Value, tag.Groups[2].Value);
            string? target = null;
            if (name is "param" or "typeparam" or "throws")
            {
                var dash = text.IndexOf(" — ", StringComparison.Ordinal);
                (target, text) = dash >= 0
                    ? (text[..dash].Trim(), text[(dash + 3)..].Trim())
                    : (text.Split(' ', 2)[0], text.Contains(' ') ? text.Split(' ', 2)[1] : "");
            }
            current = [text];
            sections.Add((name, target, current));
        }
        // Migrated docs keep the original's entities (`&amp;`, `&lt;`); escape only what is not one.
        static string Escape(string text) => System.Text.RegularExpressions.Regex
            .Replace(text, @"&(?!(?:[A-Za-z]+|#[0-9]+|#x[0-9A-Fa-f]+);)", "&amp;")
            .Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        static string Join(List<string> text) => Escape(string.Join(" ", text.Where(t => t.Length > 0)));
        var xml = new List<string>();
        if (summary.Count > 0)
            xml.Add($"<summary>{Join(summary)}</summary>");
        var remarks = new List<string>();
        foreach (var (tag, name, text) in sections)
        {
            switch (tag)
            {
                case "inheritdoc":
                    xml.Add("<inheritdoc/>");
                    break;
                case "param" or "typeparam" when !string.IsNullOrEmpty(name):
                    xml.Add($"<{tag} name=\"{Escape(name)}\">{Join(text)}</{tag}>");
                    break;
                case "returns" or "value" or "example":
                    xml.Add($"<{tag}>{Join(text)}</{tag}>");
                    break;
                case "remarks":
                    remarks.Add(Join(text));
                    break;
                case "throws":
                    remarks.Add(Escape($"Throws {name}: ") + Join(text));
                    break;
                case "see":
                    remarks.Add(Escape("See ") + Join(text) + ".");
                    break;
                default:
                    remarks.Add(Escape($"@{tag} ") + Join(text));
                    break;
            }
        }
        if (remarks.Count > 0)
            xml.Add($"<remarks>{string.Join(" ", remarks)}</remarks>");
        return xml;
    }

    public string Visit(CalorAttributeNode node)
    {
        var targetPrefix = node.Target != null ? $"{node.Target}: " : "";
        if (node.Arguments.Count == 0)
        {
            return $"[{targetPrefix}{node.Name}]";
        }

        var args = string.Join(", ", node.Arguments.Select(FormatCSharpAttributeArgument));
        return $"[{targetPrefix}{node.Name}({args})]";
    }

    private static string FormatCSharpAttributeArgument(CalorAttributeArgument arg)
    {
        var value = arg.GetFormattedValue();

        if (arg.IsNamed)
        {
            return $"{arg.Name} = {value}";
        }
        return value;
    }

    // Quantified Contracts

    public string Visit(QuantifierVariableNode node)
    {
        // Variable nodes are handled internally by quantifier translation
        return $"{SanitizeSingleIdentifier(node.Name)}: {MapTypeName(node.TypeName)}";
    }

    public string Visit(ForallExpressionNode node)
    {
        var previousTypes = _parameterTypes;
        _parameterTypes = new Dictionary<string, string>(_parameterTypes, StringComparer.Ordinal);
        foreach (var variable in node.BoundVariables)
            _parameterTypes[variable.Name] = MapTypeName(variable.TypeName);
        InvalidateScopeDeclarations(node);
        var previousShadowDepth = _postconditionResultShadowDepth;
        if (node.BoundVariables.Any(variable =>
                variable.Name.Equals("result", StringComparison.Ordinal)))
        {
            _postconditionResultShadowDepth++;
        }

        try
        {
            return EmitForallExpression(node);
        }
        finally
        {
            _postconditionResultShadowDepth = previousShadowDepth;
            _parameterTypes = previousTypes;
        }
    }

    private string EmitForallExpression(ForallExpressionNode node)
    {
        RequireNamespace("System.Linq");
        RequireNamespace("Calor.Runtime");
        if (TryLiteralBoolean(node.Body, GetQuantifierTypes(node.BoundVariables), out var constant))
            return constant ? "true" : "false";
        // Try to extract finite range from the pattern:
        // (forall ((i type)) (-> (&& (>= i 0) (< i n)) body))
        var range = TryExtractFiniteRange(node);
        if (range != null)
        {
            // Generate loop-based check - support multiple bound variables
            if (range.AllRanges.Count > 1)
            {
                // Generate nested Enumerable.Range().All() calls for multiple variables
                // e.g., Enumerable.Range(0, n).All(i => Enumerable.Range(0, m).All(j => body))
                var body = range.Body.Accept(this);
                var result = body;

                // Build from innermost to outermost
                for (int i = range.AllRanges.Count - 1; i >= 0; i--)
                {
                    var varRange = range.AllRanges[i];
                    var varName = SanitizeIdentifier(varRange.Name);
                    result = $"{EmitVariableRange(varRange)}.All({varName} => ({result}))";
                }
                return result;
            }
            else
            {
                // Single variable - original behavior
                var varName = SanitizeIdentifier(node.BoundVariables[0].Name);
                var body = range.Body.Accept(this);
                return $"{EmitVariableRange(range.AllRanges[0])}.All({varName} => ({body}))";
            }
        }

        // For infinite domains or unrecognized patterns, emit static-only verification
        // Supported pattern: (forall ((var type)) (-> (&& (>= var lower) (< var upper)) body))
        var boundVarsStr = string.Join(", ", node.BoundVariables.Select(bv => $"{bv.Name}: {bv.TypeName}"));
        var bodyStr = node.Body.Accept(this);
        var hint = node.Body is not ImplicationExpressionNode
            ? " [Hint: Use implication pattern (-> bounds body) for runtime checking]"
            : " [Hint: Could not extract finite bounds from antecedent]";
        return ReportUnsupportedQuantifier(node.Span, $"forall (({boundVarsStr})){hint}");
    }

    public string Visit(ExistsExpressionNode node)
    {
        var previousTypes = _parameterTypes;
        _parameterTypes = new Dictionary<string, string>(_parameterTypes, StringComparer.Ordinal);
        foreach (var variable in node.BoundVariables)
            _parameterTypes[variable.Name] = MapTypeName(variable.TypeName);
        InvalidateScopeDeclarations(node);
        var previousShadowDepth = _postconditionResultShadowDepth;
        if (node.BoundVariables.Any(variable =>
                variable.Name.Equals("result", StringComparison.Ordinal)))
        {
            _postconditionResultShadowDepth++;
        }

        try
        {
            return EmitExistsExpression(node);
        }
        finally
        {
            _postconditionResultShadowDepth = previousShadowDepth;
            _parameterTypes = previousTypes;
        }
    }

    private string EmitExistsExpression(ExistsExpressionNode node)
    {
        RequireNamespace("System.Linq");
        RequireNamespace("Calor.Runtime");
        if (TryLiteralBoolean(node.Body, GetQuantifierTypes(node.BoundVariables), out var constant))
            return constant ? "true" : "false";
        // Try to extract finite range from the pattern:
        // (exists ((i type)) (&& (>= i 0) (< i n) body))
        var range = TryExtractFiniteRangeForExists(node);
        if (range != null)
        {
            // Generate Any-based check - support multiple bound variables
            if (range.AllRanges.Count > 1)
            {
                // Generate nested Enumerable.Range().Any() calls for multiple variables
                // e.g., Enumerable.Range(0, n).Any(i => Enumerable.Range(0, m).Any(j => body))
                var body = range.Body.Accept(this);
                var result = body;

                // Build from innermost to outermost
                for (int i = range.AllRanges.Count - 1; i >= 0; i--)
                {
                    var varRange = range.AllRanges[i];
                    var varName = SanitizeIdentifier(varRange.Name);
                    result = $"{EmitVariableRange(varRange)}.Any({varName} => ({result}))";
                }
                return result;
            }
            else
            {
                // Single variable - original behavior
                var varName = SanitizeIdentifier(node.BoundVariables[0].Name);
                var body = range.Body.Accept(this);
                return $"{EmitVariableRange(range.AllRanges[0])}.Any({varName} => ({body}))";
            }
        }

        // For infinite domains or unrecognized patterns, emit static-only verification
        // Supported pattern: (exists ((var type)) (&& (>= var lower) (< var upper) body))
        var boundVarsStr = string.Join(", ", node.BoundVariables.Select(bv => $"{bv.Name}: {bv.TypeName}"));
        var hint = " [Hint: Use conjunction pattern (&& bounds body) for runtime checking]";
        return ReportUnsupportedQuantifier(node.Span, $"exists (({boundVarsStr})){hint}");
    }

    private string ReportUnsupportedQuantifier(TextSpan span, string description)
    {
        var message = $"Cannot preserve runtime evaluation of {description}. "
            + "Use stable primitive guards and bounds in a certified finite prefix.";
        if (_diagnostics == null)
            throw new InvalidOperationException(message);
        _diagnostics.Add(new Diagnostics.Diagnostic(
            Diagnostics.DiagnosticCode.QuantifierRuntimeLoweringUnsupported,
            message, span, Diagnostics.DiagnosticSeverity.Error));
        return "Calor.Runtime.ContractQuantifier.Unsupported()";
    }

    public string Visit(ImplicationExpressionNode node)
    {
        // p -> q is equivalent to !p || q
        var ante = node.Antecedent.Accept(this);
        var previousShadowDepth = _postconditionResultShadowDepth;
        if (ExpressionBindsPatternName(node.Antecedent, "result"))
        {
            _postconditionResultShadowDepth++;
        }

        try
        {
            var cons = node.Consequent.Accept(this);
            return $"(!({ante}) || ({cons}))";
        }
        finally
        {
            _postconditionResultShadowDepth = previousShadowDepth;
        }
    }

    private bool TryLiteralBoolean(ExpressionNode expression, IReadOnlyDictionary<string, string> types, out bool value)
    {
        value = false;
        if (GetBuiltinExpressionKind(expression, types) != PrimitiveExpressionKind.Boolean)
            return false;
        if (expression is BoolLiteralNode literal)
        {
            value = literal.Value;
            return true;
        }
        if (expression is UnaryOperationNode { Operator: UnaryOperator.Not } unary
            && TryLiteralBoolean(unary.Operand, types, out var operand))
        {
            value = !operand;
            return true;
        }
        if (expression is BinaryOperationNode { Operator: BinaryOperator.And or BinaryOperator.Or } binary
            && TryLiteralBoolean(binary.Left, types, out var left))
        {
            if (binary.Operator == BinaryOperator.And && !left
                || binary.Operator == BinaryOperator.Or && left)
            {
                value = left;
                return true;
            }
            return TryLiteralBoolean(binary.Right, types, out value);
        }
        if (expression is ImplicationExpressionNode implication
            && TryLiteralBoolean(implication.Antecedent, types, out var antecedent))
        {
            if (!antecedent)
            {
                value = true;
                return true;
            }
            return TryLiteralBoolean(implication.Consequent, types, out value);
        }
        return false;
    }

    // Native String Operations

    public string Visit(StringOperationNode node)
    {
        var args = node.Arguments.Select((argument, index) =>
            index == 0 ? EmitGroupedOperand(argument) : argument.Accept(this)).ToList();
        var compMode = node.ComparisonMode?.ToCSharpName();

        return node.Operation switch
        {
            // Instance methods - Query operations (with optional comparison mode)
            StringOp.Length => $"{args[0]}.Length",
            StringOp.Contains when compMode != null => $"{args[0]}.Contains({args[1]}, {compMode})",
            StringOp.Contains => $"{args[0]}.Contains({args[1]})",
            StringOp.StartsWith when compMode != null => $"{args[0]}.StartsWith({args[1]}, {compMode})",
            StringOp.StartsWith => $"{args[0]}.StartsWith({args[1]})",
            StringOp.EndsWith when compMode != null => $"{args[0]}.EndsWith({args[1]}, {compMode})",
            StringOp.EndsWith => $"{args[0]}.EndsWith({args[1]})",
            // #1608: every operand after the receiver is emitted (start index, count).
            StringOp.IndexOf when compMode != null => $"{args[0]}.IndexOf({string.Join(", ", args.Skip(1))}, {compMode})",
            StringOp.IndexOf => $"{args[0]}.IndexOf({string.Join(", ", args.Skip(1))})",
            StringOp.Equals when compMode != null => $"{args[0]}.Equals({args[1]}, {compMode})",
            StringOp.Equals => $"{args[0]}.Equals({args[1]})",

            // Instance methods - Transform operations
            StringOp.Substring => $"{args[0]}.Substring({args[1]}, {args[2]})",
            StringOp.SubstringFrom => $"{args[0]}.Substring({args[1]})",
            StringOp.Replace => $"{args[0]}.Replace({args[1]}, {args[2]})",
            StringOp.ToUpper => $"{args[0]}.ToUpper()",
            StringOp.ToLower => $"{args[0]}.ToLower()",
            StringOp.Trim => $"{args[0]}.Trim()",
            StringOp.TrimStart => $"{args[0]}.TrimStart()",
            StringOp.TrimEnd => $"{args[0]}.TrimEnd()",
            StringOp.PadLeft when args.Count == 2 => $"{args[0]}.PadLeft({args[1]})",
            StringOp.PadLeft => $"{args[0]}.PadLeft({args[1]}, {args[2]})",
            StringOp.PadRight when args.Count == 2 => $"{args[0]}.PadRight({args[1]})",
            StringOp.PadRight => $"{args[0]}.PadRight({args[1]}, {args[2]})",
            StringOp.Split => $"{args[0]}.Split({args[1]})",
            StringOp.ToString => $"{args[0]}.ToString()",

            // Static methods
            StringOp.Join => $"string.Join({args[0]}, {args[1]})",
            StringOp.Format => $"string.Format({string.Join(", ", args)})",
            StringOp.Concat => $"string.Concat({string.Join(", ", args)})",
            StringOp.IsNullOrEmpty => $"string.IsNullOrEmpty({args[0]})",
            StringOp.IsNullOrWhiteSpace => $"string.IsNullOrWhiteSpace({args[0]})",

            // Regex operations
            StringOp.RegexTest => $"System.Text.RegularExpressions.Regex.IsMatch({args[0]}, {args[1]})",
            StringOp.RegexMatch => $"System.Text.RegularExpressions.Regex.Match({args[0]}, {args[1]})",
            StringOp.RegexReplace => $"System.Text.RegularExpressions.Regex.Replace({args[0]}, {args[1]}, {args[2]})",
            StringOp.RegexSplit => $"System.Text.RegularExpressions.Regex.Split({args[0]}, {args[1]})",

            _ => throw new NotSupportedException($"Unknown string operation: {node.Operation}")
        };
    }

    // Native Char Operations

    public string Visit(CharOperationNode node)
    {
        if (node.Operation == CharOp.CharLiteral
            && node.Arguments is [StringLiteralNode { Value.Length: 1 } literal])
            return SymbolDisplay.FormatLiteral(literal.Value[0], quote: true);

        var args = node.Arguments.Select((argument, index) =>
            index == 0 ? EmitGroupedOperand(argument) : argument.Accept(this)).ToList();

        return node.Operation switch
        {
            // Literal
            CharOp.CharLiteral => throw new NotSupportedException("A char literal requires a single-character string payload."),

            // Extraction
            CharOp.CharAt => $"{args[0]}[{args[1]}]",
            CharOp.CharCode => $"(int){args[0]}",
            CharOp.CharFromCode => $"{_overflowContext}((char){(IsAtomicOperand(node.Arguments[0]) ? args[0] : $"({args[0]})")})",

            // Classification
            CharOp.IsLetter => $"char.IsLetter({args[0]})",
            CharOp.IsDigit => $"char.IsDigit({args[0]})",
            CharOp.IsWhiteSpace => $"char.IsWhiteSpace({args[0]})",
            CharOp.IsUpper => $"char.IsUpper({args[0]})",
            CharOp.IsLower => $"char.IsLower({args[0]})",

            // Transformation
            CharOp.ToUpperChar => $"char.ToUpper({args[0]})",
            CharOp.ToLowerChar => $"char.ToLower({args[0]})",

            _ => throw new NotSupportedException($"Unknown char operation: {node.Operation}")
        };
    }

    // Native Type Operations

    public string Visit(TypeOperationNode node)
    {
        var operand = node.Operand.Accept(this);
        if (!IsAtomicOperand(node.Operand) || operand.StartsWith('-'))
            operand = $"({operand})";
        var csharpType = MapTypeName(node.TargetType);
        return node.Operation switch
        {
            TypeOp.Cast => $"{_overflowContext}(({csharpType}){operand})",
            TypeOp.Is => $"{operand} is {csharpType}",
            TypeOp.As => $"{operand} as {csharpType}",
            _ => throw new NotSupportedException($"Unknown type operation: {node.Operation}")
        };
    }

    public string Visit(IsPatternNode node)
    {
        var operand = EmitGroupedOperand(node.Operand);
        var csharpType = node.VariableName != null && node.TargetType == "var"
            ? "var"
            : MapTypeName(node.TargetType);
        if (node.VariableName == null)
        {
            return $"{operand} is {csharpType}";
        }

        var patternName = SanitizeSingleIdentifier(node.VariableName);
        if (_guardScope is { } guard && ShadowsGuardName(guard.Loop, node.VariableName))
        {
            // A repeated guard can be nested inside the iterator's C# scope.
            patternName = ReserveGeneratedIdentifier("__calorInvariantPattern");
            guard.Patterns[node.VariableName] = patternName;
        }

        // v0.17 R4(c), round-4 finding — a pattern variable is a DECLARATION,
        // and it has to be registered like any other or the name-qualifying
        // paths cannot see that it shadows a module-level member. R4(c) made
        // `Visit(ReferenceNode)` qualify identifiers through
        // QualifyCrossModuleTarget, which skips locals "in scope" — a pattern
        // variable was never in `_declScopes`, so `§IF{i1} (is o i32 value)`
        // followed by a reference to `value` emitted the MODULE's `value`
        // instead. Loud (CS0428) when the two shapes differ; silently the wrong
        // call when both are delegate-shaped, which is exactly the outcome
        // #823's suppression exists to prevent.
        DeclareVarInScope(patternName);
        return $"{operand} is {csharpType} {patternName}";
    }

    // Native StringBuilder Operations

    public string Visit(StringBuilderOperationNode node)
    {
        var args = node.Arguments.Select(a => a.Accept(this)).ToList();

        return node.Operation switch
        {
            // Creation
            StringBuilderOp.New when args.Count == 0 => "new System.Text.StringBuilder()",
            // #1608: StringBuilder has (int), (string), (int, int), (string, int) and
            // (string, int, int, int) constructors; emit every operand, not only the first.
            StringBuilderOp.New => $"new System.Text.StringBuilder({string.Join(", ", args)})",

            // Modification
            StringBuilderOp.Append => $"{args[0]}.Append({args[1]})",
            StringBuilderOp.AppendLine => $"{args[0]}.AppendLine({args[1]})",
            StringBuilderOp.Insert => $"{args[0]}.Insert({args[1]}, {args[2]})",
            StringBuilderOp.Remove => $"{args[0]}.Remove({args[1]}, {args[2]})",
            StringBuilderOp.Clear => $"{args[0]}.Clear()",

            // Query
            StringBuilderOp.ToString => $"{args[0]}.ToString()",
            StringBuilderOp.Length => $"{args[0]}.Length",

            _ => throw new NotSupportedException($"Unknown StringBuilder operation: {node.Operation}")
        };
    }

    // Fallback nodes for unsupported C# constructs (from C# to Calor conversion)

    public string Visit(FallbackExpressionNode node)
    {
        // Emit the original C# code with a TODO comment
        return $"/* TODO: {node.FeatureName} */ {node.OriginalCSharp}";
    }

    public string Visit(ExpressionStatementNode node)
    {
        var expr = node.Expression.Accept(this);
        if (node.Expression is UnaryOperationNode
            {
                Operator: UnaryOperator.PreIncrement
                    or UnaryOperator.PreDecrement
                    or UnaryOperator.PostIncrement
                    or UnaryOperator.PostDecrement
            })
        {
            return $"_ = {expr};";
        }

        AppendLine($"{expr};");
        return "";
    }

    public string Visit(FallbackCommentNode node)
    {
        // Emit as a comment block
        var escapedCode = node.OriginalCSharp.Replace("*/", "* /");
        AppendLine($"/* TODO: Manual conversion needed [{node.FeatureName}]");
        AppendLine($"   C#: {escapedCode}");
        if (!string.IsNullOrEmpty(node.Suggestion))
        {
            AppendLine($"   Suggestion: {node.Suggestion}");
        }
        AppendLine("*/");
        return "";
    }

    public string Visit(TypeOfExpressionNode node)
    {
        return $"typeof({MapTypeName(node.TypeName)})";
    }

    public string Visit(NameOfExpressionNode node)
    {
        if (_guardScope is { } guard)
        {
            var name = node.Name.Split('.')[0];
            if (guard.Patterns.TryGetValue(name, out var local))
                return name == node.Name ? $"\"{EscapeString(name)}\""
                    : $"nameof({SanitizeQualifiedName(local + node.Name[name.Length..])})";
        }
        return $"nameof({SanitizeQualifiedName(node.Name)})";
    }

    public string Visit(ExpressionCallNode node)
    {
        if (_asyncTypeModule is not null && _boundSourceExtensionCallTargets is null
            && _asyncTypeModule.Classes.Any(cls => cls.Methods.Any(method =>
                method.Parameters.Any(parameter => parameter.Modifier.HasFlag(ParameterModifier.This)))))
        {
            var binder = new Binder(new Diagnostics.DiagnosticBag())
            {
                CrossModuleFunctionModules = CrossModuleFunctionModules,
                ResolveSourceCallConversions = AnnotateSource is null,
                ProjectionContractMode = ProjectionContractMode
            };
            binder.Bind(_asyncTypeModule);
            _boundSourceExtensionCallTargets = binder.SourceExtensionCallTargets;
            _boundCrossModuleCallTargets = binder.CrossModuleCallTargets;
        }
        if (_boundSourceExtensionCallTargets?.TryGetValue(node.Span, out var extension) == true
            && node.TargetExpression is FieldAccessNode extensionMember)
        {
            var extensionTarget = "global::" + SanitizeQualifiedName(extension.Name);
            if (node.TypeArguments is { Count: > 0 })
                extensionTarget += $"<{string.Join(", ", node.TypeArguments.Select(MapTypeName))}>";
            var receiver = extensionMember.Target.Accept(this);
            var arguments = EmitCallArguments(node.Arguments, node.ArgumentNames, node.ArgumentModifiers);
            return $"{extensionTarget}({receiver}{(arguments.Length == 0 ? "" : ", " + arguments)})";
        }
        var target = EmitGroupedOperand(node.TargetExpression);
        if (_asyncTypeModule is not null
            && Binder.DottedReferenceName(node.TargetExpression) is { } sourceTarget
            && CrossModuleFunctionModules?.ContainsKey(sourceTarget) == true)
        {
            if (_boundCrossModuleCallTargets is null)
            {
                var binder = new Binder(new Diagnostics.DiagnosticBag())
                {
                    CrossModuleFunctionModules = CrossModuleFunctionModules,
                    ResolveSourceCallConversions = AnnotateSource is null,
                    ProjectionContractMode = ProjectionContractMode
                };
                binder.Bind(_asyncTypeModule);
                _boundCrossModuleCallTargets = binder.CrossModuleCallTargets;
            }
            if (_boundCrossModuleCallTargets.TryGetValue(node.Span, out var boundTarget))
                target = QualifyCrossModuleTarget(boundTarget);
        }
        // A native member call (`items.Any(...)`) needs the same LINQ import as a dotted
        // call target; without it the emitted extension call fails with CS1061.
        if (node.TargetExpression is FieldAccessNode memberTarget)
            RegisterLinqMethodDependency(memberTarget.FieldName);
        if (node.TypeArguments is { Count: > 0 })
            target += $"<{string.Join(", ", node.TypeArguments.Select(MapTypeName))}>";
        var args = EmitCallArguments(node.Arguments, node.ArgumentNames, node.ArgumentModifiers);
        return $"{target}({args})";
    }

    public string Visit(RawCSharpNode node)
    {
        AppendRawCSharp(node.CSharpCode, node);
        return "";
    }

    public string Visit(CompilerDirectiveNode node)
    {
        AppendRawCSharp(node.Code);
        return "";
    }

    public string Visit(RawCSharpExpressionNode node)
    {
        return node.CSharpCode;
    }

    public string Visit(PreprocessorDirectiveNode node)
    {
        // #1678: `#if` opens no C# scope, so both branches declare into the enclosing block and
        // their locals stay visible after `#endif`. The branches are alternatives, though: what the
        // `#if` branch declares, or the refinement it installs on a variable, does not exist in the
        // `#else` branch, so the `#else` branch is emitted from the state before the block (a
        // `§B{~x}` there is a declaration, not a reassignment, and is not guarded by the other
        // branch's refinement). After `#endif` the two states are merged conservatively.
        var declared = _declScopes[^1];
        var beforeBranches = new HashSet<string>(declared, StringComparer.Ordinal);
        var refinementsBefore = SnapshotScopeFrames(_refinementDeclScopes);
        var indexedBefore = SnapshotScopeFrames(_indexedBoundScopes);
        AppendLine($"#if {node.Condition}");
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext, skipEmptyLine: true);
        }
        if (node.ElseBody != null && node.ElseBody.Count > 0)
        {
            var declaredByBody = new HashSet<string>(declared, StringComparer.Ordinal);
            var refinementsByBody = SnapshotScopeFrames(_refinementDeclScopes);
            var indexedByBody = SnapshotScopeFrames(_indexedBoundScopes);
            declared.Clear();
            declared.UnionWith(beforeBranches);
            RestoreScopeFrames(_refinementDeclScopes, refinementsBefore);
            RestoreScopeFrames(_indexedBoundScopes, indexedBefore);
            AppendLine("#else");
            foreach (var stmt in node.ElseBody)
            {
                EmitStatement(stmt, _emissionContext, skipEmptyLine: true);
            }
            declared.UnionWith(declaredByBody);
            MergeBranchScopeFrames(_refinementDeclScopes, refinementsByBody, node, SameRefinement);
            MergeBranchScopeFrames(_indexedBoundScopes, indexedByBody, node,
                (left, right) => string.Equals(left, right, StringComparison.Ordinal));
        }
        AppendLine("#endif");
        return "";
    }

    private static List<Dictionary<string, T>> SnapshotScopeFrames<T>(List<Dictionary<string, T>> frames) =>
        frames.Select(frame => new Dictionary<string, T>(frame, StringComparer.Ordinal)).ToList();

    private static void RestoreScopeFrames<T>(List<Dictionary<string, T>> frames, List<Dictionary<string, T>> snapshot)
    {
        for (var index = 0; index < frames.Count && index < snapshot.Count; index++)
        {
            frames[index].Clear();
            foreach (var (name, value) in snapshot[index])
                frames[index][name] = value;
        }
    }

    /// <summary>
    /// #1678: after <c>#endif</c> one variable stands for both branches. A write guard either
    /// branch installed is kept (a guard the active branch did not need can only make a write fail,
    /// never let a bad value through). Two different guards for one variable cannot both be kept,
    /// so that is an error.
    /// </summary>
    /// <summary>Two refinement constraints guard the same values (an inherited refinement's predicate
    /// is rebuilt per lookup, so the records are not reference-equal).</summary>
    private static bool SameRefinement(RefinementConstraint? left, RefinementConstraint? right) =>
        ReferenceEquals(left, right)
        || (left is not null && right is not null
            && string.Equals(left.TypeName, right.TypeName, StringComparison.Ordinal)
            && string.Equals(left.RefinementName, right.RefinementName, StringComparison.Ordinal)
            && left.HasInlineRefinement == right.HasInlineRefinement
            && string.Equals(left.Description, right.Description, StringComparison.Ordinal));

    private void MergeBranchScopeFrames<T>(
        List<Dictionary<string, T>> frames, List<Dictionary<string, T>> other, PreprocessorDirectiveNode node,
        Func<T, T, bool> same)
    {
        for (var index = 0; index < frames.Count && index < other.Count; index++)
        {
            foreach (var (name, value) in other[index])
            {
                if (!frames[index].TryGetValue(name, out var current) || current is null)
                {
                    frames[index][name] = value;
                }
                else if (value is not null && !same(current, value))
                {
                    EmissionDiagnostics.ReportError(node.Span, Diagnostics.DiagnosticCode.DuplicateDefinition,
                        $"Variable '{name}' has a different refinement in each branch of the pp {node.Condition} block; " +
                        "give it the same type in every branch");
                }
            }
        }
    }

    public string Visit(MemberPreprocessorBlockNode node)
    {
        EmitMemberPreprocessorBlock(node, isFirst: true);
        return "";
    }

    private void EmitMemberPreprocessorBlock(MemberPreprocessorBlockNode node, bool isFirst)
    {
        AppendLine(isFirst ? $"#if {node.Condition}" : $"#elif {node.Condition}");
        EmitMemberPreprocessorItems(node);

        if (node.ElseBranch != null)
        {
            if (!string.IsNullOrEmpty(node.ElseBranch.Condition))
            {
                EmitMemberPreprocessorBlock(node.ElseBranch, isFirst: false);
                return; // #endif already emitted by recursive call
            }
            else
            {
                AppendLine("#else");
                EmitMemberPreprocessorItems(node.ElseBranch);
            }
        }

        AppendLine("#endif");
    }

    private void EmitMemberPreprocessorItems(MemberPreprocessorBlockNode node)
    {
        foreach (var item in node.Items)
        {
            switch (item)
            {
                case ClassFieldNode field:
                    Visit(field);
                    break;
                case PropertyNode property:
                    Visit(property);
                    AppendLine();
                    break;
                case IndexerNode indexer:
                    Visit(indexer);
                    AppendLine();
                    break;
                case ConstructorNode constructor:
                    Visit(constructor);
                    AppendLine();
                    break;
                case MethodNode method:
                    Visit(method);
                    AppendLine();
                    break;
                case MethodSignatureNode method:
                    Visit(method);
                    break;
                case OperatorOverloadNode op:
                    Visit(op);
                    AppendLine();
                    break;
                case EventDefinitionNode evt:
                    Visit(evt);
                    break;
                case CSharpInteropBlockNode interop:
                    if (!_preambleDirectiveStarts.Contains(interop.Span.Start)
                        && !_compilationUnitInteropStarts.Contains(
                            interop.Span.Start))
                    {
                        Visit(interop);
                        AppendLine();
                    }
                    break;
                case CompilerDirectiveNode directive:
                    Visit(directive);
                    break;
                case MemberPreprocessorBlockNode nested:
                    Visit(nested);
                    break;
                case ClassDefinitionNode nestedClass:
                    Visit(nestedClass);
                    AppendLine();
                    break;
                case InterfaceDefinitionNode nestedInterface:
                    Visit(nestedInterface);
                    AppendLine();
                    break;
                case EnumDefinitionNode nestedEnum:
                    Visit(nestedEnum);
                    AppendLine();
                    break;
                case DelegateDefinitionNode nestedDelegate:
                    Visit(nestedDelegate);
                    AppendLine();
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported member preprocessor item: {item.GetType().Name}");
            }
        }
    }

    public string Visit(TypePreprocessorBlockNode node)
    {
        EmitTypePreprocessorBlock(node, isFirst: true);
        return "";
    }

    private void EmitTypePreprocessorBlock(TypePreprocessorBlockNode node, bool isFirst)
    {
        AppendLine(isFirst ? $"#if {node.Condition}" : $"#elif {node.Condition}");
        EmitTypePreprocessorDeclarations(node);

        if (node.ElseBranch != null)
        {
            if (!string.IsNullOrEmpty(node.ElseBranch.Condition))
            {
                EmitTypePreprocessorBlock(node.ElseBranch, isFirst: false);
                return; // #endif already emitted by recursive call
            }
            else
            {
                AppendLine("#else");
                EmitTypePreprocessorDeclarations(node.ElseBranch);
            }
        }

        AppendLine("#endif");
    }

    private void EmitTypePreprocessorDeclarations(TypePreprocessorBlockNode node)
    {
        foreach (var item in node.Items)
        {
            switch (item)
            {
                case UsingDirectiveNode:
                    break;
                case ClassDefinitionNode cls:
                    Visit(cls);
                    AppendLine();
                    break;
                case InterfaceDefinitionNode iface:
                    Visit(iface);
                    AppendLine();
                    break;
                case EnumDefinitionNode en:
                    Visit(en);
                    AppendLine();
                    break;
                case DelegateDefinitionNode del:
                    Visit(del);
                    AppendLine();
                    break;
                case TypePreprocessorBlockNode nested:
                    Visit(nested);
                    AppendLine();
                    break;
                case CSharpInteropBlockNode interop:
                    if (!_preambleDirectiveStarts.Contains(interop.Span.Start)
                        && !_compilationUnitInteropStarts.Contains(
                            interop.Span.Start))
                    {
                        Visit(interop);
                        AppendLine();
                    }
                    break;
                case CompilerDirectiveNode directive:
                    if (!_preambleDirectiveStarts.Contains(
                            directive.Span.Start)
                        && !_compilationUnitDirectiveStarts.Contains(
                            directive.Span.Start))
                    {
                        Visit(directive);
                    }
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported type preprocessor item: {item.GetType().Name}");
            }
        }
    }

    public string Visit(CSharpInteropBlockNode node)
    {
        AppendRawCSharp(node.CSharpCode, node);
        return "";
    }

    private void AppendRawCSharp(string code, AstNode? origin = null)
    {
        if (origin != null && AnnotateSource is { } annotate)
            code = annotate(origin, "\n" + code + "\n");
        _emissionContext.Writer.Append(code);
        if (code.Length == 0 || code[^1] is not '\r' and not '\n')
            _emissionContext.Writer.AppendLine();
    }

    private static string StripMatchingNamespace(string code, string namespaceName)
    {
        var lines = code.Split('\n');

        // Try file-scoped namespace: "namespace Foo;"
        var fileScopedPattern = $"namespace {namespaceName};";
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimEnd('\r').Trim() == fileScopedPattern)
            {
                var result = new List<string>(lines.Length);
                for (int j = 0; j < lines.Length; j++)
                {
                    if (j != i)
                        result.Add(lines[j]);
                }
                return string.Join("\n", result);
            }
        }

        // Try block-scoped namespace: "namespace Foo {" ... "}"
        var blockPattern = $"namespace {namespaceName}";
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimEnd('\r').Trim();
            // Match "namespace Foo {", "namespace Foo{", or "namespace Foo" (brace on next line)
            // Also handle trailing comments: "namespace Foo { // comment"
            if (!trimmed.StartsWith(blockPattern, StringComparison.Ordinal))
                continue;

            var afterPattern = trimmed.Substring(blockPattern.Length).TrimStart();
            bool hasBraceOnThisLine = afterPattern.StartsWith("{");
            if (afterPattern.Length > 0 && !hasBraceOnThisLine)
                continue; // Not a match — extra text that isn't a brace

            int openBraceLineIndex = hasBraceOnThisLine ? i : -1;
            if (openBraceLineIndex == -1)
            {
                for (int j = i + 1; j < lines.Length; j++)
                {
                    var nextTrimmed = lines[j].TrimEnd('\r').Trim();
                    if (nextTrimmed.StartsWith("{"))
                    {
                        openBraceLineIndex = j;
                        break;
                    }
                    if (!string.IsNullOrWhiteSpace(lines[j]))
                        break;
                }
            }
            if (openBraceLineIndex == -1)
                break;

            // Find the matching closing brace, skipping braces inside strings and comments
            int closeBraceLineIndex = -1;
            int braceDepth = 0;
            for (int j = openBraceLineIndex; j < lines.Length; j++)
            {
                CountBracesInLine(lines[j], ref braceDepth);
                if (braceDepth == 0)
                {
                    closeBraceLineIndex = j;
                    break;
                }
            }
            if (closeBraceLineIndex == -1)
                break;

            // Detect indentation level of inner content
            var indentSize = DetectIndentSize(lines, openBraceLineIndex + 1, closeBraceLineIndex);

            // Unwrap: keep inner content, dedented
            var result = new List<string>();
            for (int j = 0; j < i; j++)
                result.Add(lines[j]);
            for (int j = openBraceLineIndex + 1; j < closeBraceLineIndex; j++)
            {
                var line = lines[j].TrimEnd('\r');
                line = Dedent(line, indentSize);
                result.Add(line);
            }
            for (int j = closeBraceLineIndex + 1; j < lines.Length; j++)
                result.Add(lines[j]);
            return string.Join("\n", result);
        }

        return code;
    }

    /// <summary>
    /// Counts net braces in a line, skipping braces inside string literals, char literals,
    /// verbatim strings, and comments.
    /// </summary>
    private static void CountBracesInLine(string line, ref int depth)
    {
        bool inLineComment = false;
        bool inString = false;
        bool inVerbatimString = false;
        bool inChar = false;

        for (int i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (inLineComment)
                break; // rest of line is comment

            if (inVerbatimString)
            {
                if (ch == '"')
                {
                    // "" is an escaped quote inside verbatim string
                    if (i + 1 < line.Length && line[i + 1] == '"')
                        i++;
                    else
                        inVerbatimString = false;
                }
                continue;
            }

            if (inString)
            {
                if (ch == '\\') { i++; continue; } // skip escaped char
                if (ch == '"') inString = false;
                continue;
            }

            if (inChar)
            {
                if (ch == '\\') { i++; continue; }
                if (ch == '\'') inChar = false;
                continue;
            }

            // Check for comment start
            if (ch == '/' && i + 1 < line.Length)
            {
                if (line[i + 1] == '/')
                    break; // line comment — done with this line
                // Note: block comments (/* */) spanning multiple lines are rare in
                // namespace-level code and not handled here — acceptable limitation.
            }

            if (ch == '@' && i + 1 < line.Length && line[i + 1] == '"')
            {
                inVerbatimString = true;
                i++; // skip the '"'
                continue;
            }

            if (ch == '"') { inString = true; continue; }
            if (ch == '\'') { inChar = true; continue; }

            if (ch == '{') depth++;
            else if (ch == '}') depth--;
        }
    }

    /// <summary>
    /// Detects the indentation size of the first non-empty line in a range.
    /// </summary>
    private static int DetectIndentSize(string[] lines, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;

            int spaces = 0;
            foreach (var ch in line)
            {
                if (ch == ' ') spaces++;
                else if (ch == '\t') spaces += 4; // treat tab as 4 spaces
                else break;
            }
            if (spaces > 0)
                return spaces;
        }
        return 4; // default
    }

    /// <summary>
    /// Removes leading indentation from a line.
    /// </summary>
    private static string Dedent(string line, int spaces)
    {
        if (string.IsNullOrWhiteSpace(line))
            return line;

        int removed = 0;
        int charIndex = 0;
        while (charIndex < line.Length && removed < spaces)
        {
            if (line[charIndex] == ' ')
            {
                removed++;
                charIndex++;
            }
            else if (line[charIndex] == '\t')
            {
                removed += 4;
                charIndex++;
            }
            else
            {
                break;
            }
        }
        return line.Substring(charIndex);
    }

    public string Visit(StackAllocNode node)
    {
        var elementType = MapTypeName(node.ElementType);
        if (node.Size != null)
        {
            var size = node.Size.Accept(this);
            return $"stackalloc {elementType}[{size}]";
        }
        else if (node.Initializer.Count > 0)
        {
            var elements = string.Join(", ", node.Initializer.Select(e => e.Accept(this)));
            return $"stackalloc {elementType}[] {{ {elements} }}";
        }
        return $"stackalloc {elementType}[0]";
    }

    public string Visit(UnsafeBlockNode node)
    {
        AppendLine("unsafe");
        AppendLine("{");
        Indent();
        PushDeclScope();
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }
        PopDeclScope();
        Dedent();
        AppendLine("}");
        return "";
    }

    public string Visit(SyncBlockNode node)
    {
        var lockExpr = node.LockExpression.Accept(this);
        AppendLine($"lock ({lockExpr})");
        AppendLine("{");
        Indent();
        PushDeclScope();
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }
        PopDeclScope();
        Dedent();
        AppendLine("}");
        return "";
    }

    public string Visit(FixedStatementNode node)
    {
        var pointerType = MapTypeName(node.PointerType);
        var init = node.Initializer.Accept(this);
        AppendLine($"fixed ({pointerType} {node.PointerName} = {init})");
        AppendLine("{");
        Indent();
        foreach (var stmt in node.Body)
        {
            EmitStatement(stmt, _emissionContext);
        }
        Dedent();
        AppendLine("}");
        return "";
    }

    public string Visit(AddressOfNode node)
    {
        var operand = node.Operand.Accept(this);
        return $"&{operand}";
    }

    public string Visit(PointerDereferenceNode node)
    {
        var operand = node.Operand.Accept(this);
        return $"*{operand}";
    }

    public string Visit(SizeOfNode node)
    {
        var typeName = MapTypeName(node.TypeName);
        return $"sizeof({typeName})";
    }

    public string Visit(MultiDimArrayCreationNode node)
        => EmitMultiDimArrayCreation(node, expression => expression.Accept(this), MapTypeName(node.ElementType));

    internal static string EmitMultiDimArrayCreation(MultiDimArrayCreationNode node,
        Func<ExpressionNode, string> emitExpression, string mappedElementType)
    {
        var (elementType, elementRanks) = SplitArrayRanks(mappedElementType);

        if (node.InitializerNesting is { } nesting)
        {
            var position = 0;
            var rowIndex = 0;
            var initializer = EmitLevel(0);
            if (position != nesting.Count || rowIndex != node.Initializer.Count)
                throw new InvalidOperationException("Array initializer nesting does not match its rows.");
            var dimensions = node.DimensionSizes.Count > 0
                ? string.Join(", ", node.DimensionSizes.Select(emitExpression))
                : new string(',', node.Rank - 1);
            return $"new {elementType}[{dimensions}]{elementRanks} {initializer}";

            string EmitLevel(int level)
            {
                if (position >= nesting.Count || nesting[position] < 0)
                    throw new InvalidOperationException("Array initializer nesting is incomplete.");
                var count = nesting[position++];
                if (level == node.Rank - 1)
                {
                    if (rowIndex >= node.Initializer.Count || node.Initializer[rowIndex].Count != count)
                        throw new InvalidOperationException("Array initializer nesting does not match its row.");
                    return "{ " + string.Join(", ", node.Initializer[rowIndex++].Select(emitExpression)) + " }";
                }
                var children = new List<string>(count);
                for (var index = 0; index < count; index++)
                    children.Add(EmitLevel(level + 1));
                return "{ " + string.Join(", ", children) + " }";
            }
        }

        if (node.DimensionSizes.Count > 0 && node.Initializer.Count > 0)
        {
            // #1132: sized form with §ROW lines (rank 3+, or sizes written with the
            // initializer). Rows are the innermost vectors, row-major; regroup them into
            // nested braces by the outer sizes. C# rejects a shape mismatch (CS0847).
            var rows = node.Initializer.Select(row =>
                "{ " + string.Join(", ", row.Select(emitExpression)) + " }").ToList();
            for (var level = node.DimensionSizes.Count - 2; level > 0; level--)
            {
                if (node.DimensionSizes[level] is not IntLiteralNode { Value: > 0 and <= int.MaxValue } size
                    || rows.Count % size.Value != 0)
                    break;
                rows = rows.Chunk((int)size.Value).Select(group => "{ " + string.Join(", ", group) + " }").ToList();
            }
            var sizes = string.Join(", ", node.DimensionSizes.Select(emitExpression));
            return $"new {elementType}[{sizes}]{elementRanks} {{ {string.Join(", ", rows)} }}";
        }

        if (node.DimensionSizes.Count > 0)
        {
            var dims = string.Join(", ", node.DimensionSizes.Select(emitExpression));
            return $"new {elementType}[{dims}]{elementRanks}";
        }
        else if (node.Initializer.Count > 0)
        {
            var commas = new string(',', Math.Max(node.Rank - 1, 0));
            var rows = node.Initializer.Select(row =>
                "{ " + string.Join(", ", row.Select(emitExpression)) + " }");
            return $"new {elementType}[{commas}]{elementRanks} {{ {string.Join(", ", rows)} }}";
        }
        else
        {
            var zeros = string.Join(", ", Enumerable.Repeat("0", node.Rank));
            return $"new {elementType}[{zeros}]{elementRanks}";
        }
    }

    /// <summary>
    /// #1132: splits an array element type into its base and its own rank specifiers.
    /// In C# the created array's rank comes first: an int[] element sized 2 is
    /// `new int[2][]`, not `new int[][2]`; a 2-D array of int[] is `new int[,][]`.
    /// </summary>
    internal static (string Base, string Ranks) SplitArrayRanks(string elementType)
    {
        var match = System.Text.RegularExpressions.Regex.Match(elementType, @"^(.+?)((?:\[,*\])+)$");
        return match.Success ? (match.Groups[1].Value, match.Groups[2].Value) : (elementType, "");
    }

    public string Visit(MultiDimArrayAccessNode node)
    {
        var array = node.Array.Accept(this);
        var indices = string.Join(", ", node.Indices.Select(i => i.Accept(this)));
        return $"{array}[{indices}]";
    }

    /// <summary>
    /// Represents a single variable's finite range.
    /// </summary>
    private sealed class VariableRange
    {
        public string Name { get; }
        public string TypeName { get; }
        public string Start { get; }
        public string End { get; }
        public IReadOnlyList<string>? Constraints { get; }

        public VariableRange(string name, string start, string end, string typeName, IReadOnlyList<string>? constraints = null)
        {
            Name = name;
            TypeName = typeName;
            Start = start;
            End = end;
            Constraints = constraints;
        }
    }

    private string EmitVariableRange(VariableRange range)
    {
        var type = MapTypeName(range.TypeName);
        if (range.Constraints != null)
            return $"Calor.Runtime.ContractQuantifier.Range<{type}>(new[] {{ {string.Join(", ", range.Constraints)} }})";
        var typeArguments = type == "int" ? "" : $"<{type}>";
        return $"Calor.Runtime.ContractQuantifier.Range{typeArguments}({range.Start}, {range.End})";
    }

    /// <summary>
    /// Represents a finite range extracted from a quantifier expression.
    /// Supports single or multiple bound variables.
    /// </summary>
    private sealed class FiniteRange
    {
        public string Start { get; }
        public string End { get; }
        public ExpressionNode Body { get; }
        public IReadOnlyList<VariableRange> AllRanges { get; }

        public FiniteRange(string start, string end, ExpressionNode body)
            : this(start, end, body, Array.Empty<VariableRange>())
        {
        }

        public FiniteRange(string start, string end, ExpressionNode body, IReadOnlyList<VariableRange> allRanges)
        {
            Start = start;
            End = end;
            Body = body;
            AllRanges = allRanges;
        }
    }

    /// <summary>
    /// Attempts to extract finite ranges from a forall expression.
    /// Supports single and multiple bound variables.
    /// Pattern: (forall ((i type)) (-> (&& (>= i start) (< i end)) body))
    /// Pattern: (forall ((i type) (j type)) (-> (&& (>= i 0) (< i n) (>= j 0) (< j m)) body))
    /// </summary>
    private FiniteRange? TryExtractFiniteRange(ForallExpressionNode node)
    {
        return node.Body is ImplicationExpressionNode implication
            ? BuildCertifiedRanges(node.BoundVariables, implication.Antecedent, node.Body) : null;
    }

    /// <summary>
    /// Attempts to extract a finite range from an exists expression.
    /// Pattern: (exists ((i type)) (&& (>= i start) (< i end) body))
    /// Pattern: (exists ((i type) (j type)) (&& (>= i 0) (< i n) (>= j 0) (< j m) body))
    /// </summary>
    private FiniteRange? TryExtractFiniteRangeForExists(ExistsExpressionNode node)
        => BuildCertifiedRanges(node.BoundVariables, node.Body, node.Body);

    private FiniteRange? BuildCertifiedRanges(
        IReadOnlyList<QuantifierVariableNode> variables, ExpressionNode conjunction, ExpressionNode body)
    {
        if (variables.Count == 0 || variables.Any(variable => !IsIntegralType(MapTypeName(variable.TypeName))))
            return null;
        var conjuncts = new List<ExpressionNode>();
        FlattenConjunction(conjunction, conjuncts);
        var types = GetQuantifierTypes(variables);
        foreach (var variable in variables)
            types.Remove(variable.Name);
        var unstable = FindQuantifierMutations(body, types.Keys.Concat(variables.Select(variable => variable.Name)));
        unstable.UnionWith(_capturedParameterNames);
        var allTypes = new Dictionary<string, string>(types, StringComparer.Ordinal);
        foreach (var variable in variables)
            allTypes[variable.Name] = MapTypeName(variable.TypeName);
        if (GetBuiltinExpressionKind(body, allTypes) != PrimitiveExpressionKind.Boolean)
            return null;

        // Moving only total, stable constraints past other total scalar expressions is unobservable.
        var lower = new string?[variables.Count];
        var upper = new string?[variables.Count];
        foreach (var conjunct in conjuncts)
        {
            var acceptedBound = false;
            var available = new Dictionary<string, string>(types, StringComparer.Ordinal);
            for (var index = 0; index < variables.Count; index++)
            {
                var variable = variables[index];
                if (TryGetRangeConstraint(conjunct, variable.Name, out var endpoint, out _, out _)
                    && IsCertifiedScalar(endpoint, available, unstable, total: true, integral: true))
                {
                    ExtractBound((BinaryOperationNode)conjunct, variable.Name,
                        ref lower[index], ref upper[index], variable.TypeName);
                    acceptedBound = true;
                    break;
                }
                available[variable.Name] = MapTypeName(variable.TypeName);
            }
            if (!acceptedBound && !IsCertifiedScalar(conjunct, allTypes, unstable, total: true, integral: false))
                break;
            if (lower.All(value => value != null) && upper.All(value => value != null))
            {
                var direct = variables.Select((variable, index) =>
                    new VariableRange(variable.Name, lower[index]!, upper[index]!, variable.TypeName)).ToArray();
                return new FiniteRange(direct[0].Start, direct[0].End, body, direct);
            }
        }

        // Potentially throwing endpoints and scalar guards are evaluated in their original prefix order.
        var cursor = 0;
        var ordered = new List<VariableRange>();
        foreach (var variable in variables)
        {
            var constraints = new List<string>();
            var hasLower = false;
            var hasUpper = false;
            while (cursor < conjuncts.Count)
            {
                var conjunct = conjuncts[cursor];
                if (TryGetRangeConstraint(conjunct, variable.Name, out var endpoint, out var isLower, out var offset)
                    && IsCertifiedScalar(endpoint, types, unstable, total: false, integral: true))
                {
                    var factory = isLower ? "Lower" : "Upper";
                    var endpointText = EmitCertifiedConstraint(endpoint);
                    constraints.Add($"Calor.Runtime.ContractQuantifier.Constraint.{factory}(() => ({endpointText}), {offset.ToString().ToLowerInvariant()})");
                    hasLower |= isLower;
                    hasUpper |= !isLower;
                }
                else if (GetBuiltinExpressionKind(conjunct, types) == PrimitiveExpressionKind.Boolean
                    && IsCertifiedScalar(conjunct, types, unstable, total: false, integral: false))
                {
                    constraints.Add($"Calor.Runtime.ContractQuantifier.Constraint.Guard(() => ({EmitCertifiedConstraint(conjunct)}))");
                }
                else
                    break;
                cursor++;
            }
            if (!hasLower || !hasUpper)
                return null;
            ordered.Add(new VariableRange(variable.Name, "0", "0", variable.TypeName, constraints));
            types[variable.Name] = MapTypeName(variable.TypeName);
        }
        return new FiniteRange("0", "0", body, ordered);
    }

    private Dictionary<string, string> GetQuantifierTypes(IReadOnlyList<QuantifierVariableNode> variables)
    {
        var types = _contractExpressionDepth > 0 || _statementDepth > 0 || _lambdaDepth > 0
            ? new Dictionary<string, string>(_parameterTypes, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (_postconditionResultIdentifier != null && _postconditionResultShadowDepth == 0)
            types["result"] = _currentReturnValueType ?? "";
        foreach (var variable in variables)
            types[variable.Name] = MapTypeName(variable.TypeName);
        return types;
    }

    private string EmitCertifiedConstraint(ExpressionNode expression)
    {
        var syntax = SyntaxFactory.ParseExpression(expression.Accept(this));
        // Separate constraint lambdas do not share C# nullable flow facts. The suppression
        // changes no runtime behavior; ordered discovery still protects reachable dereferences.
        return Microsoft.CodeAnalysis.SyntaxNodeExtensions.ReplaceNodes(
            syntax,
            syntax.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
                .Where(member => member.Name.Identifier.ValueText == "Length"),
            (_, member) => member.WithExpression(SyntaxFactory.PostfixUnaryExpression(
                SyntaxKind.SuppressNullableWarningExpression,
                member.Expression))).ToFullString();
    }

    private static bool IsIntegralType(string? type) => type is
        "sbyte" or "byte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong";

    private bool IsCertifiedScalar(ExpressionNode expression, IReadOnlyDictionary<string, string> types,
        IReadOnlySet<string> unstable, bool total, bool integral)
    {
        if (expression is IntLiteralNode)
            return true;
        if (!integral && expression is BoolLiteralNode or StringLiteralNode or FloatLiteralNode or DecimalLiteralNode)
            return true;
        if (IsStableLengthAccess(expression, types, out var receiver))
            return !total && !unstable.Contains(receiver);
        if (expression is ReferenceNode reference)
            return !unstable.Contains(reference.Name) && (reference.IsNullLiteral && !integral
                || types.TryGetValue(reference.Name, out var type)
                    && (integral ? IsIntegralType(type) : GetPrimitiveExpressionKind(type) != PrimitiveExpressionKind.Unknown));
        if (expression is UnaryOperationNode unary)
        {
            if (unary.Operator is not (UnaryOperator.Not or UnaryOperator.Negate or UnaryOperator.BitwiseNot)
                || total && unary.Operator == UnaryOperator.Negate
                || integral && unary.Operator == UnaryOperator.Not)
                return false;
            return IsCertifiedScalar(unary.Operand, types, unstable, total, integral);
        }
        if (expression is not BinaryOperationNode binary)
            return false;
        if (integral && binary.Operator is not (BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
            or BinaryOperator.Divide or BinaryOperator.Modulo or BinaryOperator.BitwiseAnd or BinaryOperator.BitwiseOr
            or BinaryOperator.BitwiseXor or BinaryOperator.LeftShift or BinaryOperator.RightShift))
            return false;
        if (total && binary.Operator is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
            or BinaryOperator.Divide or BinaryOperator.Modulo or BinaryOperator.Power)
            return false;
        return GetBuiltinExpressionKind(binary, types) != PrimitiveExpressionKind.Unknown
            && IsCertifiedScalar(binary.Left, types, unstable, total, integral)
            && IsCertifiedScalar(binary.Right, types, unstable, total, integral);
    }

    private static bool TryGetRangeConstraint(ExpressionNode expression, string variable,
        out ExpressionNode endpoint, out bool lower, out bool offset)
    {
        endpoint = expression;
        lower = false;
        offset = false;
        if (expression is not BinaryOperationNode comparison
            || comparison.Operator is not (BinaryOperator.LessThan or BinaryOperator.LessOrEqual
                or BinaryOperator.GreaterThan or BinaryOperator.GreaterOrEqual))
            return false;
        var onLeft = comparison.Left is ReferenceNode left && left.Name == variable;
        var onRight = comparison.Right is ReferenceNode right && right.Name == variable;
        if (!onLeft && !onRight)
            return false;
        endpoint = onLeft ? comparison.Right : comparison.Left;
        lower = onLeft
            ? comparison.Operator is BinaryOperator.GreaterThan or BinaryOperator.GreaterOrEqual
            : comparison.Operator is BinaryOperator.LessThan or BinaryOperator.LessOrEqual;
        offset = lower
            ? comparison.Operator is BinaryOperator.GreaterThan or BinaryOperator.LessThan
            : comparison.Operator is BinaryOperator.GreaterOrEqual or BinaryOperator.LessOrEqual;
        return true;
    }

    private static HashSet<string> FindQuantifierMutations(ExpressionNode body, IEnumerable<string> names)
    {
        var mutations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in DescendantsAndSelf(body))
        {
            ExpressionNode? target = node switch
            {
                UnaryOperationNode { Operator: UnaryOperator.PreIncrement or UnaryOperator.PreDecrement
                    or UnaryOperator.PostIncrement or UnaryOperator.PostDecrement } unary => unary.Operand,
                AssignmentStatementNode assignment => assignment.Target,
                CompoundAssignmentStatementNode assignment => assignment.Target,
                _ => null
            };
            if (target != null)
                mutations.UnionWith(DescendantsAndSelf(target).OfType<ReferenceNode>().Select(reference => reference.Name));
            if (node is BindStatementNode { IsMutable: true } binding)
                mutations.Add(binding.Name);
            if (node is CallExpressionNode { ArgumentModifiers: { } modifiers } call)
            {
                for (var index = 0; index < Math.Min(modifiers.Count, call.Arguments.Count); index++)
                    if (modifiers[index] is "ref" or "out")
                        mutations.UnionWith(DescendantsAndSelf(call.Arguments[index]).OfType<ReferenceNode>().Select(reference => reference.Name));
            }
            if (node is CallStatementNode { ArgumentModifiers: { } statementModifiers } statementCall)
            {
                for (var index = 0; index < Math.Min(statementModifiers.Count, statementCall.Arguments.Count); index++)
                    if (statementModifiers[index] is "ref" or "out")
                        mutations.UnionWith(DescendantsAndSelf(statementCall.Arguments[index]).OfType<ReferenceNode>().Select(reference => reference.Name));
            }
            if (node is RawCSharpExpressionNode or RawCSharpNode)
                mutations.UnionWith(names);
        }
        return mutations;
    }

    /// <summary>
    /// Tries to extract bounds from a conjunction like (&& (>= i 0) (< i n))
    /// Handles arbitrarily nested ANDs.
    /// </summary>
    private bool TryExtractBounds(ExpressionNode expr, string varName, out string start, out string end, string typeName = "i32")
    {
        start = "0";
        end = "0";

        string? lowerBound = null;
        string? upperBound = null;

        // Recursively collect all bound expressions from the conjunction
        ExtractBoundsRecursive(expr, varName, ref lowerBound, ref upperBound, typeName);

        if (lowerBound != null && upperBound != null)
        {
            start = lowerBound;
            end = upperBound;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Recursively extracts bounds from nested AND expressions.
    /// </summary>
    private void ExtractBoundsRecursive(ExpressionNode expr, string varName, ref string? lowerBound, ref string? upperBound, string typeName)
    {
        if (expr is BinaryOperationNode binOp)
        {
            if (binOp.Operator == BinaryOperator.And)
            {
                // Recursively process both sides of AND
                ExtractBoundsRecursive(binOp.Left, varName, ref lowerBound, ref upperBound, typeName);
                ExtractBoundsRecursive(binOp.Right, varName, ref lowerBound, ref upperBound, typeName);
            }
            else
            {
                // Try to extract a bound from this comparison
                ExtractBound(binOp, varName, ref lowerBound, ref upperBound, typeName);
            }
        }
    }

    /// <summary>
    /// Tries to extract a single bound from a comparison expression like (>= i 0) or (< i n)
    /// </summary>
    private void ExtractBound(BinaryOperationNode cmp, string varName, ref string? lowerBound, ref string? upperBound, string typeName = "i32")
    {
        // Check if one operand is the variable
        bool isVarLeft = cmp.Left is ReferenceNode leftRef && leftRef.Name == varName;
        bool isVarRight = cmp.Right is ReferenceNode rightRef && rightRef.Name == varName;

        if (!isVarLeft && !isVarRight)
            return;

        var otherOperand = isVarLeft ? cmp.Right : cmp.Left;
        var otherStr = otherOperand.Accept(this);
        var mappedType = MapTypeName(typeName);
        var typeArguments = mappedType == "int" ? "" : $"<{mappedType}>";

        // Determine bound type based on operator and variable position
        switch (cmp.Operator)
        {
            case BinaryOperator.GreaterOrEqual when isVarLeft:
            case BinaryOperator.LessOrEqual when isVarRight:
                // i >= start => lower bound
                lowerBound ??= otherStr;
                break;
            case BinaryOperator.GreaterThan when isVarLeft:
            case BinaryOperator.LessThan when isVarRight:
                // i > start => lower bound is start + 1
                lowerBound ??= $"Calor.Runtime.ContractQuantifier.Successor{typeArguments}({otherStr})";
                break;
            case BinaryOperator.LessThan when isVarLeft:
            case BinaryOperator.GreaterThan when isVarRight:
                // i < end => upper bound
                upperBound ??= otherStr;
                break;
            case BinaryOperator.LessOrEqual when isVarLeft:
            case BinaryOperator.GreaterOrEqual when isVarRight:
                // i <= end => upper bound is end + 1
                upperBound ??= $"Calor.Runtime.ContractQuantifier.Successor{typeArguments}({otherStr})";
                break;
        }
    }

    /// <summary>
    /// Tries to extract bounds and body from an exists conjunction like (&& (&& (>= i 0) (< i n)) body)
    /// The body is the rightmost non-bound expression in the conjunction.
    /// </summary>
    private bool TryExtractBoundsAndBody(ExpressionNode expr, string varName, out string start, out string end, out ExpressionNode? body)
    {
        start = "0";
        end = "0";
        body = null;

        // Collect all conjuncts
        var conjuncts = new List<ExpressionNode>();
        FlattenConjunction(expr, conjuncts);

        if (conjuncts.Count < 3) // Need at least lower bound, upper bound, and body
            return false;

        string? lowerBound = null;
        string? upperBound = null;
        ExpressionNode? bodyExpr = null;

        // Try to extract bounds from each conjunct
        foreach (var conjunct in conjuncts)
        {
            if (conjunct is BinaryOperationNode cmp && cmp.Operator != BinaryOperator.And)
            {
                var prevLower = lowerBound;
                var prevUpper = upperBound;
                ExtractBound(cmp, varName, ref lowerBound, ref upperBound);

                // If this conjunct didn't contribute a new bound, it's the body
                if (prevLower == lowerBound && prevUpper == upperBound)
                {
                    bodyExpr = conjunct;
                }
            }
            else if (conjunct is not BinaryOperationNode)
            {
                // Non-binary expression - this is the body
                bodyExpr = conjunct;
            }
        }

        if (lowerBound != null && upperBound != null && bodyExpr != null)
        {
            start = lowerBound;
            end = upperBound;
            body = bodyExpr;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Flattens nested AND expressions into a list of conjuncts.
    /// </summary>
    private void FlattenConjunction(ExpressionNode expr, List<ExpressionNode> conjuncts)
    {
        if (expr is BinaryOperationNode binOp && binOp.Operator == BinaryOperator.And)
        {
            FlattenConjunction(binOp.Left, conjuncts);
            FlattenConjunction(binOp.Right, conjuncts);
        }
        else
        {
            conjuncts.Add(expr);
        }
    }

    // Dependent Types: Refinement Types and Proof Obligations

    public string Visit(RefinementTypeNode node)
    {
        // Refinement types are erased in C# emission — emit nothing
        return "";
    }

    public string Visit(IndexedTypeNode node)
    {
        // Indexed types are erased in C# emission — emit nothing
        return "";
    }

    public string Visit(SelfRefNode node)
    {
        // Self-reference placeholder; only reachable inside emitted runtime checks (M1+)
        return "__self__";
    }

    public string Visit(ProofObligationNode node)
    {
        var desc = node.Description != null ? $": {node.Description}" : "";

        // Consult obligation tracker for status if available
        if (_obligationTracker != null)
        {
            var matching = _obligationTracker.Obligations
                .FirstOrDefault(o => o.Kind == Verification.Obligations.ObligationKind.ProofObligation
                    && o.SourceProofId == node.Id);

            if (matching != null)
            {
                var action = _obligationPolicy.GetAction(matching);
                var requiresGuard = Verification.Obligations.ObligationPolicy.RequiresGuard(action);
                switch (matching.Status)
                {
                    // Elision is the default (v0.15, roadmap §4.5): a Discharged
                    // obligation drops its guard unless the caller opted out, in which
                    // case the verdict is diagnostic and the check stays.
                    case Verification.Obligations.ObligationStatus.Discharged
                        when ElideProvenGuards && !requiresGuard
                            && matching.Outcome is not { CanElideGuard: false }:
                        AppendLine($"// PROVEN: proof obligation [{node.Id}{desc}]");
                        return "";

                    case Verification.Obligations.ObligationStatus.Discharged:
                    case Verification.Obligations.ObligationStatus.Boundary:
                    case Verification.Obligations.ObligationStatus.Failed:
                    case Verification.Obligations.ObligationStatus.Timeout:
                    // #879 ride-along: Unsupported and Pending keep their runtime guards
                    // by design. Previously both fell through to the no-guard TODO
                    // comment — and Assumed's guard survived only because
                    // ToObligationStatus maps it onto Timeout. Pending-with-tracker is
                    // reachable (--verify-refinements with Z3 unavailable attaches the
                    // tracker without solving). An obligation not proven must keep its
                    // check (#779 posture: guards stay until verification proves); the
                    // no-guard TODO now means exactly "no tracker ran".
                    case Verification.Obligations.ObligationStatus.Unsupported:
                    case Verification.Obligations.ObligationStatus.Pending:
                        // Emit runtime guard
                        var condition = node.Condition.Accept(this);
                        AppendLine($"if (!({condition})) throw new InvalidOperationException(" +
                            $"\"Proof obligation [{node.Id}{desc}] violated\");");
                        return "";
                }
            }
        }

        // No tracker means no proof was established. Preserve executable protection.
        var fallbackCondition = node.Condition.Accept(this);
        AppendLine($"if (!({fallbackCondition})) throw new InvalidOperationException(" +
            $"\"Proof obligation [{node.Id}{desc}] violated\");");
        return "";
    }
}

/// <summary>
/// Result of validating generated C# with a full Roslyn compilation.
/// Splits pure syntax validity from semantic (compilation) validity so callers
/// can report <c>CSharpSyntaxSuccess</c> and <c>CSharpCompilationSuccess</c>
/// separately (#771).
/// </summary>
public sealed class GeneratedCSharpValidation
{
    public GeneratedCSharpValidation(
        IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> syntaxErrors,
        IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> compilationErrors)
    {
        SyntaxErrors = syntaxErrors;
        CompilationErrors = compilationErrors;
    }

    /// <summary>Parse-level error diagnostics (syntax only).</summary>
    public IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> SyntaxErrors { get; }

    /// <summary>
    /// Error diagnostics from the full semantic compilation (superset of syntax
    /// errors — a syntax-broken input is also compilation-broken).
    /// </summary>
    public IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> CompilationErrors { get; }

    /// <summary>True when the source parses with zero syntax errors.</summary>
    public bool SyntaxSuccess => SyntaxErrors.Count == 0;

    /// <summary>True when the source compiles with zero Roslyn errors.</summary>
    public bool CompilationSuccess => CompilationErrors.Count == 0;

    /// <summary>Compilation errors formatted as "CSxxxx: message (line N)".</summary>
    public IReadOnlyList<string> FormattedCompilationErrors => CompilationErrors
        .Select(FormatDiagnostic)
        .ToList();

    internal static string FormatDiagnostic(Microsoft.CodeAnalysis.Diagnostic d)
    {
        var line = d.Location.GetLineSpan().StartLinePosition.Line + 1;
        return $"{d.Id}: {d.GetMessage()} (line {line})";
    }
}

/// <summary>A generated C# source, its generated path, and its originating Calor path.</summary>
public sealed record GeneratedCSharpSource(string Text, string Path, string? SourcePath = null);
public sealed record GeneratedCSharpReference(
    string Path,
    IReadOnlyList<string> Aliases);

/// <summary>Project compilation inputs required to validate generated C# faithfully.</summary>
public sealed record GeneratedCSharpCompilationContext
{
    public IEnumerable<string>? ReferencePaths { get; init; }
    public IEnumerable<GeneratedCSharpReference>? References { get; init; }
    public IEnumerable<GeneratedCSharpSource>? AdditionalSources { get; init; }
    public bool AllowUnsafe { get; init; } = true;
    public Microsoft.CodeAnalysis.OutputKind OutputKind { get; init; } =
        Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary;
    public Microsoft.CodeAnalysis.CSharp.LanguageVersion LanguageVersion { get; init; } =
        Microsoft.CodeAnalysis.CSharp.LanguageVersion.Default;
    public Microsoft.CodeAnalysis.DocumentationMode DocumentationMode { get; init; } =
        Microsoft.CodeAnalysis.DocumentationMode.Parse;
    public Microsoft.CodeAnalysis.SourceCodeKind SourceCodeKind { get; init; } =
        Microsoft.CodeAnalysis.SourceCodeKind.Regular;
    public IEnumerable<KeyValuePair<string, string>>? Features { get; init; }
    public IEnumerable<string>? PreprocessorSymbols { get; init; }
    /// <summary>Import only System in the compilation context, without changing source text.</summary>
    public bool IncludeImplicitSystemUsing { get; init; }
    public bool IncludeImplicitGlobalUsings { get; init; }
    public IEnumerable<string>? AnalyzerPaths { get; init; }
    public IEnumerable<string>? AdditionalFilePaths { get; init; }
    public Microsoft.CodeAnalysis.NullableContextOptions NullableContextOptions { get; init; }
    public bool TreatWarningsAsErrors { get; init; }
    /// <summary>The project's evaluated <c>NoWarn</c> list, in <c>csc /nowarn</c> form.</summary>
    public string? NoWarn { get; init; }
    public string? AnalyzerConfigPath { get; init; }
    public Microsoft.CodeAnalysis.MetadataReferenceResolver? MetadataReferenceResolver { get; init; }
    public Microsoft.CodeAnalysis.SourceReferenceResolver? SourceReferenceResolver { get; init; }
}

/// <summary>
/// #1782: a whole-file preserved original compiles from a <c>*.g.cs</c> name, and Roslyn
/// starts a generated file in a disabled nullable context. Prefixing <c>#nullable restore</c>
/// returns it to the project's context, so the original compiles as its own <c>.cs</c> file
/// did. The <c>.calr</c> payload is never changed; only the compiled text gains the line.
/// </summary>
public static class PreservedSourceNullableContext
{
    public const string RestoreDirective = "#nullable restore";

    private static readonly string[] AutoGeneratedMarkers = ["<autogenerated", "<auto-generated"];
    private static readonly string[] GeneratedStemSuffixes = [".designer", ".generated", ".g", ".g.i"];

    /// <summary>
    /// True for the project values whose context differs from a generated file's default.
    /// Disable is the generated default already; with <c>warnings</c> annotations stay
    /// disabled, so the restored file reports CS8669 where its <c>.cs</c> original reported
    /// CS8632.
    /// </summary>
    public static bool Applies(Microsoft.CodeAnalysis.NullableContextOptions projectContext)
        => projectContext is Microsoft.CodeAnalysis.NullableContextOptions.Enable
            or Microsoft.CodeAnalysis.NullableContextOptions.Warnings
            or Microsoft.CodeAnalysis.NullableContextOptions.Annotations;

    /// <summary>
    /// Parse an MSBuild <c>Nullable</c> value the way csc does: case-insensitive
    /// <c>enable</c>, <c>disable</c>, <c>warnings</c> or <c>annotations</c>. An empty value
    /// is the SDK default, disable.
    /// </summary>
    public static bool TryParseProjectValue(
        string? value, out Microsoft.CodeAnalysis.NullableContextOptions projectContext)
    {
        projectContext = Microsoft.CodeAnalysis.NullableContextOptions.Disable;
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "disable":
                return true;
            case "enable":
                projectContext = Microsoft.CodeAnalysis.NullableContextOptions.Enable;
                return true;
            case "warnings":
                projectContext = Microsoft.CodeAnalysis.NullableContextOptions.Warnings;
                return true;
            case "annotations":
                projectContext = Microsoft.CodeAnalysis.NullableContextOptions.Annotations;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The text to compile for <paramref name="original"/>. An original that Roslyn already
    /// treated as generated, by its header comment or its file name, keeps the disabled
    /// context it had and is returned unchanged.
    /// </summary>
    public static string Restore(
        string original,
        Microsoft.CodeAnalysis.NullableContextOptions projectContext,
        string? originalPath = null)
    {
        if (!Applies(projectContext)
            || IsGeneratedFileName(originalPath)
            || BeginsWithAutoGeneratedComment(original))
        {
            return original;
        }
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return original.StartsWith('\uFEFF')
            ? "\uFEFF" + RestoreDirective + newline + original[1..]
            : RestoreDirective + newline + original;
    }

    // Mirrors Roslyn's GeneratedCodeUtilities: the stem of the original (or of the .calr
    // that carries it, whose stem is the same) ends with a generated-code suffix.
    private static bool IsGeneratedFileName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var fileName = Path.GetFileName(path);
        if (fileName.StartsWith("TemporaryGeneratedFile_", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.IsNullOrEmpty(Path.GetExtension(fileName)))
            return false;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return GeneratedStemSuffixes.Any(suffix =>
            stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    // Mirrors Roslyn's GeneratedCodeUtilities: a non-documentation comment in the leading
    // trivia of the first token names <auto-generated> or <autogenerated>.
    private static bool BeginsWithAutoGeneratedComment(string original)
    {
        var root = CSharpSyntaxTree.ParseText(original).GetRoot();
        return root.GetLeadingTrivia().Any(trivia =>
            (SyntaxKind)trivia.RawKind is SyntaxKind.SingleLineCommentTrivia
                or SyntaxKind.MultiLineCommentTrivia
            && AutoGeneratedMarkers.Any(marker =>
                trivia.ToString().Contains(marker, StringComparison.Ordinal)));
    }
}

/// <summary>
/// Shared Roslyn compilation helper for validating generated C# (#771/#761).
///
/// <para>Resolves the full trusted-platform-assembly reference set plus
/// <c>Calor.Runtime</c>. Generated C# is standalone by default, so implicit
/// global usings are disabled unless the invoking project explicitly opts in.
/// Test helpers must use this instead of hand-rolled minimal reference sets,
/// whose failures are unassertable (missing-reference noise drowns real emitter
/// defects).</para>
/// </summary>
/// <summary>Evidence of an error-free generated-output validation (#1836).</summary>
public sealed class GeneratedValidationBaseline
{
    public string Context { get; set; } = "";
    /// <summary>Tree path -> [text hash, declaration-skeleton hash].</summary>
    public Dictionary<string, string[]> Trees { get; set; } = [];

    /// <summary>
    /// The baseline stored in a warm-cache directory, or null. It is environment-specific
    /// (framework references), so it is kept beside the build state, not in it.
    /// </summary>
    internal static GeneratedValidationBaseline? Load(string? directory)
    {
        if (directory is null)
            return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<GeneratedValidationBaseline>(
                File.ReadAllText(Path.Combine(directory, "validation.json")));
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Stores <paramref name="baseline"/>, or deletes the stored one when null.</summary>
    internal static void Store(string? directory, GeneratedValidationBaseline? baseline)
    {
        if (directory is null)
            return;
        try
        {
            var path = Path.Combine(directory, "validation.json");
            if (baseline is null)
            {
                File.Delete(path);
                return;
            }
            Directory.CreateDirectory(directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(baseline));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static string Hash(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    /// <summary>Null when the context is one whose validation is never reused.</summary>
    internal static string? ContextHash(GeneratedCSharpCompilationContext context)
    {
        if (context.SourceCodeKind != Microsoft.CodeAnalysis.SourceCodeKind.Regular
            || context.TreatWarningsAsErrors
            || context.Features?.Any() == true
            || context.References?.Any() == true
            || context.MetadataReferenceResolver != null || context.SourceReferenceResolver != null
            || context.AnalyzerPaths?.Any(File.Exists) == true)
            return null;
        var builder = new System.Text.StringBuilder()
            .Append(typeof(GeneratedValidationBaseline).Assembly.ManifestModule.ModuleVersionId).Append('\n')
            .Append(Environment.Version).Append('\n')
            .Append(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()).Append('\n')
            .Append(context.AllowUnsafe).Append(context.OutputKind).Append(context.LanguageVersion)
            .Append(context.DocumentationMode).Append(context.NullableContextOptions)
            .Append(context.IncludeImplicitSystemUsing).Append(context.IncludeImplicitGlobalUsings).Append('\n')
            .AppendJoin(';', context.PreprocessorSymbols ?? []).Append('\n');
        foreach (var reference in context.ReferencePaths ?? [])
        {
            var file = new FileInfo(reference);
            builder.Append(Path.GetFullPath(reference)).Append('|')
                .Append(file.Exists ? file.Length : -1).Append('|')
                .Append(file.Exists ? file.LastWriteTimeUtc.Ticks : 0).Append('\n');
        }
        return Hash(builder.ToString());
    }

    /// <summary>Hash of a tree's tokens with every member body replaced by a marker.</summary>
    internal static string SkeletonHash(string text, GeneratedCSharpCompilationContext context)
    {
        var options = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(context.LanguageVersion,
            context.DocumentationMode, context.SourceCodeKind, context.PreprocessorSymbols ?? []);
        var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(text, options).GetRoot();
        var builder = new System.Text.StringBuilder();
        var pending = new Stack<Microsoft.CodeAnalysis.SyntaxNodeOrToken>();
        pending.Push(root);
        while (pending.TryPop(out var item))
        {
            if (item.IsToken)
            {
                builder.Append(item.AsToken().Text).Append('\u0001');
                continue;
            }
            var node = item.AsNode()!;
            if (IsMemberBody(node))
            {
                builder.Append("\u0002body\u0001");
                continue;
            }
            var children = node.ChildNodesAndTokens();
            for (var index = children.Count - 1; index >= 0; index--)
                pending.Push(children[index]);
        }
        return Hash(builder.ToString());

        static bool IsMemberBody(Microsoft.CodeAnalysis.SyntaxNode node) => node.Parent switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax member =>
                node == member.Body || node == member.ExpressionBody,
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax accessor =>
                node == accessor.Body || node == accessor.ExpressionBody,
            Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax property => node == property.ExpressionBody,
            Microsoft.CodeAnalysis.CSharp.Syntax.IndexerDeclarationSyntax indexer => node == indexer.ExpressionBody,
            _ => false
        };
    }
}

public static class GeneratedCSharpCompiler
{
    public const string SystemUsingPreamble = "global using System;\n";

    /// <summary>Resolve the same evaluated project inputs used by project migration.</summary>
    public static async Task<GeneratedCSharpCompilationContext> ResolveProjectContextAsync(
        string projectPath,
        bool includeImplicitSystemUsing = true,
        string configuration = "Debug",
        string? targetFramework = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = await Migration.Project.ProjectMigrator.ResolveProjectCompilationInputsAsync(
            projectPath, configuration, targetFramework, cancellationToken).ConfigureAwait(false);
        if (inputs.Count != 1)
            throw new InvalidOperationException("Select one target framework for C# project validation.");
        var input = inputs[0];
        return new GeneratedCSharpCompilationContext
        {
            IncludeImplicitSystemUsing = includeImplicitSystemUsing && input.IncludeImplicitSystemUsing,
            IncludeImplicitGlobalUsings = input.IncludeImplicitGlobalUsings,
            References = input.ReferencePaths.Select(path => new GeneratedCSharpReference(
                path, input.ReferenceAliases.TryGetValue(path, out var aliases) ? aliases : [])),
            AdditionalSources = input.SourcePaths.Select(path => new GeneratedCSharpSource(File.ReadAllText(path), path)),
            AllowUnsafe = input.AllowUnsafe,
            OutputKind = input.OutputKind,
            LanguageVersion = input.LanguageVersion,
            PreprocessorSymbols = input.PreprocessorSymbols,
            NullableContextOptions = input.NullableContextOptions,
            TreatWarningsAsErrors = input.TreatWarningsAsErrors,
            NoWarn = input.NoWarn,
            AnalyzerPaths = input.AnalyzerPaths,
            AdditionalFilePaths = input.AdditionalFilePaths,
            AnalyzerConfigPath = input.AnalyzerConfigPath
        };
    }

    /// <summary>
    /// Adds context imports as a separate tree. The low-level API defaults to
    /// standalone; project surfaces select System independently of SDK imports.
    /// </summary>
    public static IReadOnlyList<Microsoft.CodeAnalysis.SyntaxTree> AddImplicitUsings(
        IEnumerable<Microsoft.CodeAnalysis.SyntaxTree> sources,
        bool includeSystem,
        bool includeSdk = false)
    {
        var trees = sources.ToList();
        if ((includeSystem || includeSdk)
            && trees.FirstOrDefault()?.Options is Microsoft.CodeAnalysis.CSharp.CSharpParseOptions
                { Kind: Microsoft.CodeAnalysis.SourceCodeKind.Regular } parseOptions)
        {
            trees.Insert(0, Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                includeSdk ? GlobalUsingsPreamble : SystemUsingPreamble,
                parseOptions,
                path: "__CalorImplicitUsings.g.cs"));
        }
        return trees;
    }

    // Built once — enumerating the trusted-platform-assembly set is not free and
    // the reference set is constant for the process lifetime. Lazy<T> makes the
    // one-time build thread-safe under xUnit's parallel test classes.
    private static readonly Lazy<IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference>> _references =
        new(BuildReferences);

    /// <summary>The reference set: all TPA assemblies plus Calor.Runtime.</summary>
    public static IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference> References => _references.Value;

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "Assembly.Location is checked for empty string; the reference is skipped in single-file mode.")]
    private static IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference> BuildReferences()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        var references = tpa
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Microsoft.CodeAnalysis.MetadataReference)
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(p))
            .ToList();

        // Belt-and-suspenders: generated C# for contract-bearing programs
        // references Calor.Runtime; ensure it is present even if TPA omitted it.
        var runtime = typeof(Calor.Runtime.ContractKind).Assembly.Location;
        if (!string.IsNullOrEmpty(runtime) &&
            !references.Any(r => (r as Microsoft.CodeAnalysis.PortableExecutableReference)?.FilePath == runtime))
        {
            references.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(runtime));
        }

        return references;
    }

    /// <summary>
    /// Optional compatibility preamble for callers validating in a project that
    /// explicitly enables SDK implicit usings. Standalone validation does not
    /// include this preamble.
    /// </summary>
    public const string GlobalUsingsPreamble =
        "global using System;\n" +
        "global using System.Collections.Generic;\n" +
        "global using System.IO;\n" +
        "global using System.Linq;\n" +
        "global using System.Net.Http;\n" +
        "global using System.Threading;\n" +
        "global using System.Threading.Tasks;\n";

    /// <summary>
    /// Parses and compiles one or more generated C# sources together (so
    /// cross-file references resolve) and returns split syntax/compilation
    /// error diagnostics. Warnings are ignored.
    /// </summary>
    public static GeneratedCSharpValidation Validate(params string[] csharpSources)
        => Validate(
            csharpSources.Select((source, index) =>
                new GeneratedCSharpSource(source, $"generated-{index}.g.cs")));

    /// <summary>
    /// Parses and compiles generated sources together using the process framework
    /// references plus project references supplied by the invoking surface.
    /// </summary>
    public static GeneratedCSharpValidation Validate(
        IEnumerable<GeneratedCSharpSource> csharpSources,
        IEnumerable<string>? projectReferencePaths = null)
        => Validate(
            csharpSources,
            new GeneratedCSharpCompilationContext
            {
                ReferencePaths = projectReferencePaths
            });

    /// <summary>
    /// Parses and compiles generated sources with the invoking project's source,
    /// reference, language, and unsafe-code settings. Multiple script sources are
    /// validated independently because Roslyn script compilations accept one root
    /// syntax tree; dependencies remain available through <c>#load</c>.
    /// </summary>
    public static GeneratedCSharpValidation Validate(
        IEnumerable<GeneratedCSharpSource> csharpSources,
        GeneratedCSharpCompilationContext context)
        => ValidateCore(csharpSources, context, onlyTrees: null);

    /// <summary>
    /// <see cref="Validate(IEnumerable{GeneratedCSharpSource}, GeneratedCSharpCompilationContext)"/>
    /// that reuses the previous error-free validation (#1836). Returns exactly the errors a
    /// full validation returns; <paramref name="next"/> is the evidence to record (null when
    /// errors were found or the context cannot be reused).
    /// </summary>
    /// <remarks>
    /// Soundness. C# binds a tree against its own text and the declarations of the others:
    /// a member body never changes how another tree binds or which errors it has. The
    /// skeleton hash covers each tree's tokens with member bodies (method, accessor,
    /// constructor, operator and property expression bodies) replaced by a marker, so it
    /// keeps every declaration, initializer, constant, attribute and default value. When
    /// the context is unchanged, the set of trees is the same, the previous validation found
    /// no error, and every tree whose text changed has the same skeleton, then every error
    /// of a full validation lies in a changed tree; those are the changed trees' semantic
    /// model diagnostics. Not reused, so always validated in full: scripts, source
    /// generators or analyzers, parse features (interceptors), explicit metadata references
    /// or resolvers, and warnings treated as errors (unused-member warnings depend on other
    /// trees' bodies).
    /// </remarks>
    internal static GeneratedCSharpValidation Validate(
        IEnumerable<GeneratedCSharpSource> csharpSources,
        GeneratedCSharpCompilationContext context,
        GeneratedValidationBaseline? baseline,
        out GeneratedValidationBaseline? next)
    {
        var sources = csharpSources.ToList();
        var all = sources.Concat(context.AdditionalSources ?? []).ToList();
        var contextHash = GeneratedValidationBaseline.ContextHash(context);
        if (contextHash is null || all.Select(source => source.Path).Distinct(StringComparer.Ordinal).Count() != all.Count)
        {
            next = null;
            return ValidateCore(sources, context, onlyTrees: null);
        }
        var texts = all.ToDictionary(source => source.Path, source => GeneratedValidationBaseline.Hash(source.Text),
            StringComparer.Ordinal);
        HashSet<string>? only = null;
        var skeletons = new Dictionary<string, string>(StringComparer.Ordinal);
        if (baseline is not null && baseline.Context == contextHash && baseline.Trees.Count == all.Count
            && all.All(source => baseline.Trees.ContainsKey(source.Path)))
        {
            only = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in all)
            {
                if (baseline.Trees[source.Path][0] == texts[source.Path])
                {
                    skeletons[source.Path] = baseline.Trees[source.Path][1];
                    continue;
                }
                var skeleton = GeneratedValidationBaseline.SkeletonHash(source.Text, context);
                skeletons[source.Path] = skeleton;
                only.Add(source.Path);
                if (skeleton != baseline.Trees[source.Path][1])
                {
                    only = null;
                    break;
                }
            }
        }
        LastLimitedTreeCount = only?.Count;
        var result = ValidateCore(sources, context, only);
        if (!result.CompilationSuccess)
        {
            next = null;
            return result;
        }
        next = new GeneratedValidationBaseline
        {
            Context = contextHash,
            // A recorded skeleton is reused only for the same text under the same context.
            Trees = all.ToDictionary(source => source.Path, source => new[]
            {
                texts[source.Path],
                skeletons.TryGetValue(source.Path, out var known)
                    ? known
                    : baseline is not null && baseline.Context == contextHash
                        && baseline.Trees.TryGetValue(source.Path, out var recorded) && recorded[0] == texts[source.Path]
                        ? recorded[1]
                        : GeneratedValidationBaseline.SkeletonHash(source.Text, context)
            }, StringComparer.Ordinal)
        };
        return result;
    }

    /// <summary>Trees the last incremental validation on this thread was limited to; null when full (tests).</summary>
    [ThreadStatic] internal static int? LastLimitedTreeCount;

    private static GeneratedCSharpValidation ValidateCore(
        IEnumerable<GeneratedCSharpSource> csharpSources,
        GeneratedCSharpCompilationContext context,
        IReadOnlySet<string>? onlyTrees)
    {
        var requestedSources = csharpSources.ToList();
        var sourceList = requestedSources
            .Concat(context.AdditionalSources ?? [])
            .ToList();
        if (context.SourceCodeKind
                == Microsoft.CodeAnalysis.SourceCodeKind.Script
            && sourceList.Count > 1)
        {
            var validations = sourceList.Select(source => Validate(
                    [source],
                    context with { AdditionalSources = null }))
                .ToList();
            return new GeneratedCSharpValidation(
                validations.SelectMany(validation =>
                    validation.SyntaxErrors).ToList(),
                validations.SelectMany(validation =>
                    validation.CompilationErrors).ToList());
        }

        var parseOptions = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
            context.LanguageVersion,
            context.DocumentationMode,
            context.SourceCodeKind,
            preprocessorSymbols: context.PreprocessorSymbols ?? [])
            .WithFeatures(context.Features ?? []);

        var sourceTrees = sourceList
            .Select(source => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                source.Text, parseOptions, source.Path))
            .ToList();

        // Restricted validation (onlyTrees) reports the errors of the named trees only.
        var syntaxErrors = sourceTrees
            .Where(t => onlyTrees is null || onlyTrees.Contains(t.FilePath))
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToList();

        var trees = AddImplicitUsings(
            sourceTrees,
            context.IncludeImplicitSystemUsing,
            context.IncludeImplicitGlobalUsings);

        var baseDirectory = sourceList
            .Select(source => Path.GetDirectoryName(
                Path.GetFullPath(source.Path)))
            .FirstOrDefault(directory => !string.IsNullOrEmpty(directory))
            ?? Directory.GetCurrentDirectory();
        var metadataResolver = context.MetadataReferenceResolver
            ?? new FileMetadataReferenceResolver(baseDirectory);
        var sourceResolver = context.SourceReferenceResolver
            ?? new Microsoft.CodeAnalysis.SourceFileResolver(
                ImmutableArray<string>.Empty,
                baseDirectory);
        var compilationOptions =
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                context.OutputKind,
                checkOverflow: false,
                allowUnsafe: context.AllowUnsafe,
                nullableContextOptions: context.NullableContextOptions,
                generalDiagnosticOption: context.TreatWarningsAsErrors
                    ? Microsoft.CodeAnalysis.ReportDiagnostic.Error
                    : Microsoft.CodeAnalysis.ReportDiagnostic.Default,
                specificDiagnosticOptions: ParseNoWarn(context.NoWarn),
                metadataReferenceResolver: metadataResolver,
                sourceReferenceResolver: sourceResolver,
                usings: context.SourceCodeKind == Microsoft.CodeAnalysis.SourceCodeKind.Script
                    ? context.IncludeImplicitGlobalUsings
                        ? ["System", "System.Collections.Generic", "System.IO", "System.Linq",
                            "System.Net.Http", "System.Threading", "System.Threading.Tasks"]
                        : context.IncludeImplicitSystemUsing ? ["System"] : []
                    : []);
        Microsoft.CodeAnalysis.Compilation compilation =
            context.SourceCodeKind == Microsoft.CodeAnalysis.SourceCodeKind.Script
                ? Microsoft.CodeAnalysis.CSharp.CSharpCompilation
                    .CreateScriptCompilation(
                        "GeneratedCSharpValidation",
                        sourceTrees.FirstOrDefault(),
                        BuildProjectReferences(
                            context.ReferencePaths,
                            context.References),
                        compilationOptions)
                : Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                    "GeneratedCSharpValidation",
                    trees,
                    BuildProjectReferences(
                        context.ReferencePaths,
                        context.References),
                    compilationOptions);

        var generatorDiagnostics = RunSourceGenerators(
            ref compilation,
            parseOptions,
            context.AnalyzerPaths,
            context.AdditionalFilePaths,
            context.AnalyzerConfigPath);
        var diagnostics = onlyTrees is null
            ? compilation.GetDiagnostics()
            : [.. compilation.SyntaxTrees.Where(tree => onlyTrees.Contains(tree.FilePath))
                .SelectMany(tree => compilation.GetSemanticModel(tree).GetDiagnostics())];
        var compilationErrors = generatorDiagnostics
            .Concat(diagnostics)
            .Where(d =>
                d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error ||
                context.TreatWarningsAsErrors &&
                d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
            .ToList();

        return new GeneratedCSharpValidation(syntaxErrors, compilationErrors);
    }

    /// <summary>
    /// Reads a <c>NoWarn</c> list with the C# compiler's own command-line parser, so bare
    /// numbers, prefixed ids and <c>nullable</c> mean what they mean to <c>dotnet build</c>.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, Microsoft.CodeAnalysis.ReportDiagnostic>>? ParseNoWarn(
        string? noWarn)
    {
        var ids = (noWarn ?? string.Empty).Split(
            [';', ',', ' ', '\t', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries);
        return ids.Length == 0
            ? null
            : Microsoft.CodeAnalysis.CSharp.CSharpCommandLineParser.Default
                .Parse([$"/nowarn:{string.Join(',', ids)}"], baseDirectory: null, sdkDirectory: null)
                .CompilationOptions.SpecificDiagnosticOptions;
    }

    private static IReadOnlyList<Microsoft.CodeAnalysis.Diagnostic> RunSourceGenerators(
        ref Microsoft.CodeAnalysis.Compilation compilation,
        Microsoft.CodeAnalysis.CSharp.CSharpParseOptions parseOptions,
        IEnumerable<string>? analyzerPaths,
        IEnumerable<string>? additionalFilePaths,
        string? analyzerConfigPath)
    {
        var paths = (analyzerPaths ?? [])
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
            return [];

        var loader = new ValidationAnalyzerAssemblyLoader();
        foreach (var path in paths)
            loader.AddDependencyLocation(path);
        var generators = paths
            .Select(path => new Microsoft.CodeAnalysis.Diagnostics.AnalyzerFileReference(
                path, loader))
            .SelectMany(reference => reference.GetGenerators(
                Microsoft.CodeAnalysis.LanguageNames.CSharp))
            .ToList();
        if (generators.Count == 0)
            return [];

        var additionalTexts = (additionalFilePaths ?? [])
            .Where(File.Exists)
            .Select(path => (Microsoft.CodeAnalysis.AdditionalText)
                new FileAdditionalText(Path.GetFullPath(path)))
            .ToList();
        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(
            generators,
            additionalTexts,
            parseOptions,
            optionsProvider: CreateAnalyzerConfigOptionsProvider(analyzerConfigPath));
        driver.RunGeneratorsAndUpdateCompilation(
            compilation, out var updatedCompilation, out var diagnostics);
        compilation = updatedCompilation;
        return diagnostics;
    }

    private sealed class ValidationAnalyzerAssemblyLoader
        : Microsoft.CodeAnalysis.IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public System.Reflection.Assembly LoadFromPath(string fullPath)
            => System.Reflection.Assembly.LoadFrom(fullPath);
    }

    private sealed class FileAdditionalText(string path) : Microsoft.CodeAnalysis.AdditionalText
    {
        public override string Path { get; } = path;

        public override Microsoft.CodeAnalysis.Text.SourceText? GetText(
            CancellationToken cancellationToken = default)
            => Microsoft.CodeAnalysis.Text.SourceText.From(
                File.ReadAllText(Path), System.Text.Encoding.UTF8);
    }

    private sealed class FileMetadataReferenceResolver
        : Microsoft.CodeAnalysis.MetadataReferenceResolver
    {
        private readonly string _baseDirectory;

        public FileMetadataReferenceResolver(string baseDirectory)
        {
            _baseDirectory = baseDirectory;
        }

        public override bool ResolveMissingAssemblies => false;

        public override Microsoft.CodeAnalysis.PortableExecutableReference?
            ResolveMissingAssembly(
                Microsoft.CodeAnalysis.MetadataReference definition,
                Microsoft.CodeAnalysis.AssemblyIdentity referenceIdentity)
            => null;

        public override ImmutableArray<Microsoft.CodeAnalysis.PortableExecutableReference>
            ResolveReference(
                string reference,
                string? baseFilePath,
                Microsoft.CodeAnalysis.MetadataReferenceProperties properties)
        {
            var basePath = string.IsNullOrWhiteSpace(baseFilePath)
                ? _baseDirectory
                : Path.GetDirectoryName(Path.GetFullPath(baseFilePath))
                    ?? _baseDirectory;
            var candidates = Path.IsPathRooted(reference)
                ? [reference]
                : new[]
                {
                    Path.Combine(basePath, reference),
                    Path.Combine(_baseDirectory, reference)
                };
            var path = candidates.FirstOrDefault(File.Exists);
            return path == null
                ? []
                : [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(
                    Path.GetFullPath(path),
                    properties)];
        }

        public override bool Equals(object? other)
            => other is FileMetadataReferenceResolver resolver
                && string.Equals(
                    resolver._baseDirectory,
                    _baseDirectory,
                    StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => StringComparer.OrdinalIgnoreCase.GetHashCode(_baseDirectory);
    }

    private static Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
        CreateAnalyzerConfigOptionsProvider(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new ValidationAnalyzerConfigOptionsProvider(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), []);

        var globalValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sections = new List<AnalyzerConfigSection>();
        Dictionary<string, string>? currentValues = null;
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentValues = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);
                sections.Add(new AnalyzerConfigSection(
                    line[1..^1].Replace('\\', '/'), currentValues));
                continue;
            }

            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Equals(
                    "is_global", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            (currentValues ?? globalValues)[parts[0]] = parts[1];
        }
        return new ValidationAnalyzerConfigOptionsProvider(globalValues, sections);
    }

    private sealed class ValidationAnalyzerConfigOptionsProvider(
        IReadOnlyDictionary<string, string> globalValues,
        IReadOnlyList<AnalyzerConfigSection> sections)
        : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptionsProvider
    {
        private readonly Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions _global =
            new ValidationAnalyzerConfigOptions(globalValues);
        private static readonly Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions Empty =
            new ValidationAnalyzerConfigOptions(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GlobalOptions
            => _global;

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(
            Microsoft.CodeAnalysis.SyntaxTree tree)
            => GetPathOptions(tree.FilePath);

        public override Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetOptions(
            Microsoft.CodeAnalysis.AdditionalText textFile)
            => GetPathOptions(textFile.Path);

        private Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions GetPathOptions(
            string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return Empty;

            var normalizedPath = Path.GetFullPath(path).Replace('\\', '/');
            Dictionary<string, string>? values = null;
            foreach (var section in sections)
            {
                if (!Matches(section.Pattern, normalizedPath))
                    continue;
                values ??= new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var pair in section.Values)
                    values[pair.Key] = pair.Value;
            }
            return values == null ? Empty : new ValidationAnalyzerConfigOptions(values);
        }

        private static bool Matches(string pattern, string normalizedPath)
        {
            var normalizedPattern = pattern.Replace('\\', '/');
            if (string.Equals(
                    normalizedPattern, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    normalizedPattern, normalizedPath, ignoreCase: true) ||
                System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                    normalizedPattern, Path.GetFileName(normalizedPath), ignoreCase: true);
        }
    }

    private sealed record AnalyzerConfigSection(
        string Pattern,
        IReadOnlyDictionary<string, string> Values);

    private sealed class ValidationAnalyzerConfigOptions(
        IReadOnlyDictionary<string, string> values)
        : Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
            => values.TryGetValue(key, out value!);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "SingleFile",
        "IL3000",
        Justification = "Assembly.Location is checked for empty string; the embedded runtime is skipped in single-file mode.")]
    private static IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference> BuildProjectReferences(
        IEnumerable<string>? projectReferencePaths,
        IEnumerable<GeneratedCSharpReference>? configuredReferences = null)
    {
        var configured = (configuredReferences ?? [])
            .Where(reference =>
                !string.IsNullOrWhiteSpace(reference.Path)
                && File.Exists(reference.Path))
            .Select(reference => reference with
            {
                Path = Path.GetFullPath(reference.Path)
            })
            .ToList();
        var explicitPaths = (projectReferencePaths ?? [])
            .Concat(configured.Select(reference => reference.Path))
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (explicitPaths.Count == 0)
            return References;

        var explicitNames = explicitPaths
            .Select(TryGetAssemblyName)
            .Where(name => name != null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (explicitNames.Contains("System.Runtime"))
        {
            var projectReferences = explicitPaths
                .Select(path => CreateProjectReference(path, configured))
                .ToList();
            var calorRuntime = typeof(Calor.Runtime.ContractKind).Assembly.Location;
            if (!string.IsNullOrEmpty(calorRuntime) &&
                !explicitNames.Contains(
                    System.Reflection.AssemblyName.GetAssemblyName(calorRuntime).Name))
            {
                projectReferences.Add(
                    Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(calorRuntime));
            }
            return projectReferences;
        }

        var references = References
            .Where(reference =>
            {
                var path = (reference as Microsoft.CodeAnalysis.PortableExecutableReference)?.FilePath;
                var name = path == null ? null : TryGetAssemblyName(path);
                return name == null || !explicitNames.Contains(name);
            })
            .ToList();
        references.AddRange(explicitPaths.Select(path =>
            CreateProjectReference(path, configured)));
        return references;
    }

    private static Microsoft.CodeAnalysis.MetadataReference CreateProjectReference(
        string path,
        IReadOnlyList<GeneratedCSharpReference> configured)
    {
        var aliases = configured
            .FirstOrDefault(reference =>
                string.Equals(
                    reference.Path,
                    path,
                    StringComparison.OrdinalIgnoreCase))
            ?.Aliases ?? [];
        var properties = aliases.Count == 0
            ? Microsoft.CodeAnalysis.MetadataReferenceProperties.Assembly
            : Microsoft.CodeAnalysis.MetadataReferenceProperties.Assembly
                .WithAliases(aliases.ToImmutableArray());
        return Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(
            path,
            properties);
    }

    private static string? TryGetAssemblyName(string path)
    {
        try
        {
            return System.Reflection.AssemblyName.GetAssemblyName(path).Name;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
        catch (FileLoadException)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
