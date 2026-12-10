using System.Runtime.CompilerServices;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Parsing;
using Calor.Compiler.Verification.Z3;

namespace Calor.Compiler.Verification;

/// <summary>
/// Checks contract inheritance from interfaces to implementing classes.
/// Enforces LSP (Liskov Substitution Principle):
/// - Preconditions: implementer must be weaker or equal (cannot strengthen)
/// - Postconditions: implementer must be stronger or equal (cannot weaken)
/// </summary>
public sealed class ContractInheritanceChecker : IDisposable
{
    private readonly DiagnosticBag _diagnostics;
    private readonly Z3ImplicationProver? _z3Prover;
    private readonly bool _useZ3;
    private readonly uint _timeoutMs;
    private bool _z3UnavailableReported;
    // #1413: set when an implication check for the current method came back Assumed —
    // the method's inheritance is then neither a violation nor established-valid.
    private bool _implicationUnestablished;
    private bool _disposed;
    private readonly Dictionary<AstNode, string> _qualifiedNames = new();
    private readonly Dictionary<AstNode, string> _displayNames = new();
    private readonly Dictionary<AstNode, AstNode?> _enclosingDeclarations = new();
    private string _moduleNamespace = "";
    private readonly Dictionary<MethodNode, InheritedContractInfo> _runtimeContracts = new();

    public ContractInheritanceChecker(
        DiagnosticBag diagnostics,
        bool useZ3 = true,
        uint timeoutMs = VerificationOptions.DefaultTimeoutMs)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _useZ3 = useZ3 && Z3ContextFactory.IsAvailable;
        _timeoutMs = timeoutMs;

        if (_useZ3)
        {
            _z3Prover = CreateZ3Prover(_timeoutMs);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Z3ImplicationProver? CreateZ3Prover(uint timeoutMs)
    {
        Microsoft.Z3.Context? ctx = null;
        try
        {
            ctx = Z3ContextFactory.Create();
            return new Z3ImplicationProver(ctx, timeoutMs, ownsContext: true);
        }
        catch
        {
            ctx?.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Checks contract inheritance for all classes in a module.
    /// </summary>
    public ModuleInheritanceResult Check(ModuleNode module)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var results = new List<ClassInheritanceResult>();
        var inheritedContracts =
            new Dictionary<MethodContractKey, InheritedContractInfo>();

        _qualifiedNames.Clear();
        _runtimeContracts.Clear();
        _displayNames.Clear();
        _enclosingDeclarations.Clear();
        _moduleNamespace = module.NamespaceScopes.Count == 1
            ? module.NamespaceScopes[0].FullName
            : module.Name == "_global" ? "" : module.Name;
        if (_z3Prover != null)
            _z3Prover.CheckIntegerOverflow = module.ShouldCheckIntegerOverflow();
        var interfaces = new List<InterfaceDefinitionNode>();
        var classes = new List<ClassDefinitionNode>();
        void Collect(AstNode declaration, AstNode? enclosing)
        {
            if (declaration is ClassDefinitionNode or InterfaceDefinitionNode)
            {
                var name = DeclarationName(declaration);
                var arity = DeclarationParameters(declaration).Count;
                var identity = arity == 0 ? name : $"{name}`{arity}";
                _qualifiedNames[declaration] = enclosing == null
                    ? identity : $"{_qualifiedNames[enclosing]}.{identity}";
                _displayNames[declaration] = enclosing == null
                    ? name : $"{_displayNames[enclosing]}.{name}";
                _enclosingDeclarations[declaration] = enclosing;
                enclosing = declaration;
            }
            if (declaration is ClassDefinitionNode classNode)
            {
                classes.Add(classNode);
            }
            else if (declaration is InterfaceDefinitionNode interfaceNode)
            {
                interfaces.Add(interfaceNode);
                return;
            }
            foreach (var child in Analysis.RecursiveAstWalker.GetAllChildren(declaration))
            {
                if (child is ClassDefinitionNode or InterfaceDefinitionNode
                    or TypePreprocessorBlockNode or MemberPreprocessorBlockNode)
                    Collect(child, enclosing);
            }
        }
        Collect(module, null);

        foreach (var classNode in classes)
        {
            var classResult = CheckClass(
                classNode,
                interfaces,
                classes,
                inheritedContracts);
            results.Add(classResult);
        }

        return new ModuleInheritanceResult(results, inheritedContracts)
        {
            RuntimeContracts = new Dictionary<MethodNode, InheritedContractInfo>(_runtimeContracts)
        };
    }

    private sealed record ResolvedDeclaration(
        AstNode Declaration,
        IReadOnlyDictionary<string, string> Substitutions,
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>> TypeArguments);

    private static string DeclarationName(AstNode declaration) => declaration switch
    {
        ClassDefinitionNode cls => cls.Name,
        InterfaceDefinitionNode iface => iface.Name,
        _ => throw new ArgumentException("Expected a type declaration", nameof(declaration))
    };

    private static IReadOnlyList<TypeParameterNode> DeclarationParameters(AstNode declaration) => declaration switch
    {
        ClassDefinitionNode cls => cls.TypeParameters,
        InterfaceDefinitionNode iface => iface.TypeParameters,
        _ => throw new ArgumentException("Expected a type declaration", nameof(declaration))
    };

    private ResolvedDeclaration? ResolveDeclaration(
        string reference,
        AstNode owner,
        IReadOnlyDictionary<string, string>? substitutions = null,
        bool memberLookup = false,
        HashSet<AstNode>? resolvingBases = null,
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>>? typeArguments = null,
        bool argumentsAlreadyBound = false)
    {
        var globalReference = reference.StartsWith("global::", StringComparison.Ordinal);
        if (globalReference)
        {
            reference = reference["global::".Length..];
            if (_moduleNamespace.Length > 0)
            {
                if (!reference.StartsWith(_moduleNamespace + ".", StringComparison.Ordinal))
                    return null;
                reference = reference[(_moduleNamespace.Length + 1)..];
            }
        }
        typeArguments ??= new Dictionary<AstNode, IReadOnlyList<string>>();
        resolvingBases ??= new HashSet<AstNode>();
        var callerBindings = DeclarationSubstitutions(owner, typeArguments);
        if (substitutions != null)
        {
            foreach (var pair in substitutions)
                callerBindings[pair.Key] = pair.Value;
        }
        var argumentBindings = new TypeRebindings(callerBindings, name =>
        {
            var declaration = ResolveDeclaration(name, owner, callerBindings, memberLookup,
                resolvingBases, typeArguments, argumentsAlreadyBound: true);
            return declaration == null ? null : QualifiedTypeName(declaration);
        });
        // Every argument in the reference belongs to the caller's lexical scope,
        // not to a target type introduced by an earlier qualified segment.
        var segments = ParseQualifiedTypeReference(reference).Select(segment =>
            new TypeReference(segment.Name, segment.Arguments.Select(argument =>
                argumentsAlreadyBound ? argument : RewriteTypeName(argument, argumentBindings)).ToArray())).ToArray();
        // A base/interface list is outside its own type body. Explicit interface
        // members, in contrast, resolve names from inside that body.
        var scope = globalReference ? null : memberLookup ? owner : _enclosingDeclarations[owner];
        while (true)
        {
            var match = FindNestedDeclaration(scope, segments[0], typeArguments, resolvingBases);
            if (match != null)
            {
                foreach (var segment in segments.Skip(1))
                {
                    match = FindNestedDeclaration(match.Declaration, segment,
                        match.TypeArguments, resolvingBases);
                    if (match == null)
                        return null;
                }
                return match;
            }
            if (scope == null)
            {
                if (!globalReference)
                {
                    // Namespace names are relative to each enclosing namespace,
                    // after lexical type lookup has had its chance to shadow them.
                    for (var prefix = _moduleNamespace; ; )
                    {
                        var qualified = prefix.Length == 0 ? reference : prefix + "." + reference;
                        if (_moduleNamespace.Length > 0
                            && qualified.StartsWith(_moduleNamespace + ".", StringComparison.Ordinal))
                        {
                            var resolved = ResolveDeclaration("global::" + qualified, owner,
                                substitutions, memberLookup, resolvingBases, typeArguments,
                                argumentsAlreadyBound);
                            if (resolved != null)
                                return resolved;
                        }
                        if (prefix.Length == 0)
                            break;
                        var separator = prefix.LastIndexOf('.');
                        prefix = separator < 0 ? "" : prefix[..separator];
                    }
                }
                return null;
            }
            scope = _enclosingDeclarations[scope];
        }
    }

    private ResolvedDeclaration? FindNestedDeclaration(
        AstNode? scope,
        TypeReference reference,
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>> typeArguments,
        HashSet<AstNode> resolvingBases,
        bool inherited = false)
    {
        var declaration = _enclosingDeclarations.Keys.FirstOrDefault(candidate =>
            _enclosingDeclarations[candidate] == scope
            && DeclarationName(candidate).Equals(reference.Name, StringComparison.Ordinal)
            && DeclarationParameters(candidate).Count == reference.Arguments.Count
            && !(inherited && candidate is ClassDefinitionNode { Visibility: Visibility.Private }));
        if (declaration != null)
        {
            var arguments = new Dictionary<AstNode, IReadOnlyList<string>>(typeArguments)
            {
                [declaration] = reference.Arguments
            };
            return new ResolvedDeclaration(declaration,
                DeclarationSubstitutions(declaration, arguments), arguments);
        }
        if (scope is not ClassDefinitionNode { BaseClass: { } baseName } cls
            || !resolvingBases.Add(cls))
            return null;
        try
        {
            var baseType = ResolveDeclaration(baseName, cls,
                DeclarationSubstitutions(cls, typeArguments),
                resolvingBases: resolvingBases, typeArguments: typeArguments);
            return baseType?.Declaration is ClassDefinitionNode
                ? FindNestedDeclaration(baseType.Declaration, reference,
                    baseType.TypeArguments, resolvingBases, inherited: true)
                : null;
        }
        finally
        {
            resolvingBases.Remove(cls);
        }
    }

    private IEnumerable<AstNode> DeclarationChain(AstNode declaration)
    {
        var chain = new Stack<AstNode>();
        for (AstNode? current = declaration; current != null; current = _enclosingDeclarations[current])
            chain.Push(current);
        return chain;
    }

    private static IReadOnlyList<string> DeclarationArguments(
        AstNode declaration,
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>> typeArguments) =>
        typeArguments.TryGetValue(declaration, out var arguments)
            ? arguments : DeclarationParameters(declaration).Select(parameter => parameter.Name).ToArray();

    private Dictionary<string, string> DeclarationSubstitutions(
        AstNode declaration,
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>> typeArguments)
    {
        var substitutions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ancestor in DeclarationChain(declaration))
        {
            var parameters = DeclarationParameters(ancestor);
            var arguments = DeclarationArguments(ancestor, typeArguments);
            for (var index = 0; index < parameters.Count; index++)
                substitutions[parameters[index].Name] = arguments[index];
        }
        return substitutions;
    }

    private string ResolvedIdentity(ResolvedDeclaration declaration) =>
        string.Join(".", DeclarationChain(declaration.Declaration).Select(ancestor =>
            _qualifiedNames[ancestor] + "<" + string.Join(",",
                DeclarationArguments(ancestor, declaration.TypeArguments).Select(argument =>
                    TypeIdentity.CanonicalizeSignature(argument, Array.Empty<string>()))) + ">"));

    private string QualifiedTypeName(ResolvedDeclaration declaration)
    {
        var chain = DeclarationChain(declaration.Declaration).ToArray();
        var namespaceName = chain[0].NamespaceIdentity ?? _moduleNamespace;
        return "global::" + (namespaceName.Length == 0 ? "" : namespaceName + ".")
            + string.Join(".", chain.Select(ancestor =>
            {
                var arguments = DeclarationArguments(ancestor, declaration.TypeArguments);
                return DeclarationName(ancestor) + (arguments.Count == 0 ? ""
                    : "<" + string.Join(",", arguments) + ">");
            }));
    }

    private ClassInheritanceResult CheckClass(
        ClassDefinitionNode classNode,
        IReadOnlyList<InterfaceDefinitionNode> interfaces,
        IReadOnlyList<ClassDefinitionNode> classes,
        Dictionary<MethodContractKey, InheritedContractInfo> inheritedContracts)
    {
        var methodResults = new List<MethodInheritanceResult>();
        var interfaceMethods = CollectInterfaceMethods(classNode, interfaces);

        foreach (var interfaceSource in interfaceMethods)
        {
            if (!classNode.Methods.Any(method =>
                    InterfaceMethodMatches(method, interfaceSource, classNode, interfaces))
                && HasEntryOrPostconditions(interfaceSource.Method.Parameters,
                    interfaceSource.Method.Preconditions, interfaceSource.Method.Postconditions))
            {
                _diagnostics.ReportError(
                    classNode.Span,
                    DiagnosticCode.InterfaceMethodNotFound,
                    $"Class '{classNode.Name}' does not implement "
                    + $"'{interfaceSource.Interface.Name}."
                    + $"{interfaceSource.Method.Name}' which has contracts");
            }
        }

        foreach (var implementingMethod in classNode.Methods)
        {
            var sources = new List<ContractSource>();
            sources.AddRange(interfaceMethods
                .Where(source => InterfaceMethodMatches(
                    implementingMethod,
                    source,
                    classNode,
                    interfaces))
                .Select(pair => new ContractSource(
                    _displayNames[pair.Interface],
                    pair.Method.Name,
                    pair.Method.Id,
                    pair.Method.Parameters,
                    ContractVerifier.EffectivePreconditions(pair.Method.Parameters, pair.Method.Preconditions),
                    RefinedParameterIndexes(pair.Method.Parameters),
                    pair.Method.Postconditions,
                    pair.Method.TypeParameters
                        .Select(parameter => parameter.Name)
                        .ToArray(),
                    pair.TypeSubstitutions,
                    pair.Resolution)));
            sources.AddRange(CollectBaseMethods(
                classNode,
                implementingMethod,
                interfaces,
                classes));

            if (sources.Count == 0)
                continue;

            methodResults.Add(CheckMethodContracts(
                classNode,
                implementingMethod,
                sources,
                inheritedContracts));
        }

        return new ClassInheritanceResult(classNode.Id, _displayNames[classNode], methodResults);
    }

    private MethodInheritanceResult CheckMethodContracts(
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        IReadOnlyList<ContractSource> sources,
        Dictionary<MethodContractKey, InheritedContractInfo> inheritedContracts)
    {
        var violations = new List<ContractViolation>();
        var key = MethodContractKey.Create(_qualifiedNames[classNode], implementingMethod);
        var orderedSources = sources
            .Select(source => RebindSourceParameters(
                source,
                implementingMethod))
            .OrderBy(source => source.TypeName, StringComparer.Ordinal)
            .ThenBy(source => source.MethodName, StringComparer.Ordinal)
            .ThenBy(source => source.MethodId, StringComparer.Ordinal)
            .ToArray();

        if (!_useZ3 && !_z3UnavailableReported)
        {
            _z3UnavailableReported = true;
            _diagnostics.ReportInfo(
                classNode.Span,
                DiagnosticCode.Z3UnavailableForInheritance,
                "Z3 SMT solver unavailable, using heuristic checking only for contract inheritance");
        }

        var combinedInherited = orderedSources.Any(source => source.HasContracts)
            ? CreateInheritedContractInfo(implementingMethod, orderedSources)
            : null;
        _implicationUnestablished = false;
        if (combinedInherited != null)
        {
            AddInheritedConflictViolation(
                classNode,
                implementingMethod,
                combinedInherited,
                violations);
        }

        if (!HasEntryOrPostconditions(implementingMethod.Parameters,
                implementingMethod.Preconditions, implementingMethod.Postconditions))
        {
            if (!orderedSources.Any(source => source.HasContracts))
            {
                return new MethodInheritanceResult(
                    implementingMethod.Id,
                    implementingMethod.Name,
                    ContractInheritanceStatus.NoContracts,
                    violations);
            }

            var inherited = combinedInherited!;
            inheritedContracts[key] = inherited;
            _runtimeContracts[implementingMethod] = inherited;

            _diagnostics.ReportInfo(
                implementingMethod.Span,
                DiagnosticCode.InheritedContracts,
                $"Method '{_displayNames[classNode]}.{implementingMethod.Name}' inherits contracts from "
                + inherited.SourceDisplayName);

            return new MethodInheritanceResult(
                implementingMethod.Id,
                implementingMethod.Name,
                violations.Count > 0 ? ContractInheritanceStatus.Violation
                    : _implicationUnestablished ? ContractInheritanceStatus.Unestablished
                    : ContractInheritanceStatus.Inherited,
                violations);
        }

        var parameters = GetParameterList(implementingMethod.Parameters);
        var inlinePredicates = implementingMethod.Parameters
            .Select(parameter => parameter.InlineRefinement?.Predicate)
            .OfType<ExpressionNode>().ToArray();
        var preconditionSpan = implementingMethod.Preconditions.Count == 0 && inlinePredicates.Length == 1
            ? inlinePredicates[0].Span : implementingMethod.Span;
        var implementerPrecondition = Conjoin(
            ContractVerifier.EffectivePreconditions(implementingMethod.Parameters, implementingMethod.Preconditions)
                .Select(contract => contract.Condition),
            implementingMethod.Span);
        var implementerPostcondition = Conjoin(
            implementingMethod.Postconditions.Select(contract => contract.Condition),
            implementingMethod.Span);
        var outputType = implementingMethod.Output?.TypeName;

        foreach (var source in orderedSources)
        {
            var sourcePrecondition = Conjoin(
                source.Preconditions.Select(contract => contract.Condition),
                implementingMethod.Span);
            var preconditionViolation = CheckPreconditionImplication(
                parameters,
                sourcePrecondition,
                implementerPrecondition,
                classNode,
                implementingMethod,
                source.TypeName,
                source.MethodName,
                preconditionSpan);
            if (preconditionViolation != null)
                violations.Add(preconditionViolation);

            var guaranteedPostcondition = Conjoin(
                source.Postconditions.Select(contract => contract.Condition),
                implementingMethod.Span);
            var sourcePostcondition = QualifyPostcondition(
                sourcePrecondition,
                guaranteedPostcondition,
                implementingMethod.Span);
            var postconditionViolation = CheckPostconditionImplication(
                parameters,
                outputType,
                sourcePostcondition,
                guaranteedPostcondition,
                sourcePrecondition,
                implementerPostcondition,
                classNode,
                implementingMethod,
                source.TypeName,
                source.MethodName,
                implementingMethod.Span);
            if (postconditionViolation != null)
                violations.Add(postconditionViolation);
        }

        var status = violations.Count > 0
            ? ContractInheritanceStatus.Violation
            : _implicationUnestablished
                ? ContractInheritanceStatus.Unestablished
                : ContractInheritanceStatus.Valid;
        if (status == ContractInheritanceStatus.Valid)
        {
            _diagnostics.ReportInfo(
                implementingMethod.Span,
                DiagnosticCode.ContractInheritanceValid,
                $"Contract inheritance valid for "
                + $"'{classNode.Name}.{implementingMethod.Name}'");
        }

        return new MethodInheritanceResult(
            implementingMethod.Id,
            implementingMethod.Name,
            status,
            violations);
    }

    private IReadOnlyList<InterfaceMethodSource> CollectInterfaceMethods(
        ClassDefinitionNode classNode,
        IReadOnlyList<InterfaceDefinitionNode> interfaces,
        IReadOnlyDictionary<string, string>? initialSubstitutions = null,
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>>? initialTypeArguments = null)
    {
        var result = new List<InterfaceMethodSource>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<AstNode>();

        void Visit(
            string interfaceReference,
            IReadOnlyDictionary<string, string> outerSubstitutions,
            AstNode owner,
            IReadOnlyDictionary<AstNode, IReadOnlyList<string>>? outerTypeArguments)
        {
            var resolved = ResolveDeclaration(interfaceReference, owner, outerSubstitutions,
                typeArguments: outerTypeArguments);
            if (resolved?.Declaration is not InterfaceDefinitionNode interfaceNode)
            {
                return;
            }
            if (!visited.Add(ResolvedIdentity(resolved)) || !active.Add(interfaceNode))
                return;
            var substitutions = resolved.Substitutions;

            foreach (var baseInterface in interfaceNode.BaseInterfaces
                         .OrderBy(name => name, StringComparer.Ordinal))
            {
                Visit(baseInterface, substitutions, interfaceNode, resolved.TypeArguments);
            }
            foreach (var method in interfaceNode.Methods
                         .OrderBy(method => method.Name, StringComparer.Ordinal)
                         .ThenBy(method => method.Id, StringComparer.Ordinal))
            {
                result.Add(new InterfaceMethodSource(
                    interfaceNode,
                    method,
                    substitutions,
                    resolved));
            }
            active.Remove(interfaceNode);
        }

        foreach (var interfaceName in classNode.ImplementedInterfaces
                     .OrderBy(name => name, StringComparer.Ordinal))
        {
            Visit(
                interfaceName,
                initialSubstitutions ?? new Dictionary<string, string>(StringComparer.Ordinal),
                classNode,
                initialTypeArguments);
        }
        return result;
    }

    private IEnumerable<ContractSource> CollectBaseMethods(
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        IReadOnlyList<InterfaceDefinitionNode> interfaces,
        IReadOnlyList<ClassDefinitionNode> classes)
    {
        var visited = new HashSet<AstNode>();
        var baseClassReference = classNode.BaseClass;
        AstNode owner = classNode;
        var substitutions =
            new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyDictionary<AstNode, IReadOnlyList<string>>? typeArguments = null;
        while (baseClassReference != null)
        {
            var resolved = ResolveDeclaration(baseClassReference, owner, substitutions,
                typeArguments: typeArguments);
            if (resolved?.Declaration is not ClassDefinitionNode baseClass)
                yield break;
            if (!visited.Add(baseClass))
                yield break;
            substitutions = new Dictionary<string, string>(resolved.Substitutions, StringComparer.Ordinal);
            typeArguments = resolved.TypeArguments;
            var baseMethod = baseClass.Methods.FirstOrDefault(method =>
                MethodsMatch(implementingMethod, method, classNode, resolved));
            if (baseMethod != null)
            {
                if (HasEntryOrPostconditions(baseMethod.Parameters,
                        baseMethod.Preconditions, baseMethod.Postconditions))
                {
                    yield return new ContractSource(
                        _displayNames[baseClass],
                        baseMethod.Name,
                        baseMethod.Id,
                        baseMethod.Parameters,
                        ContractVerifier.EffectivePreconditions(baseMethod.Parameters, baseMethod.Preconditions),
                        RefinedParameterIndexes(baseMethod.Parameters),
                        baseMethod.Postconditions,
                        baseMethod.TypeParameters
                            .Select(parameter => parameter.Name)
                            .ToArray(),
                        new Dictionary<string, string>(
                            substitutions,
                            StringComparer.Ordinal),
                        resolved);
                }
                else
                {
                    foreach (var pair in CollectInterfaceMethods(
                                 baseClass,
                                 interfaces,
                                 substitutions,
                                 typeArguments)
                                 .Where(pair => MethodsMatch(
                                     implementingMethod,
                                     pair.Method,
                                     classNode,
                                     pair.Resolution)))
                    {
                        yield return new ContractSource(
                            _displayNames[pair.Interface],
                            pair.Method.Name,
                            pair.Method.Id,
                            pair.Method.Parameters,
                            ContractVerifier.EffectivePreconditions(pair.Method.Parameters, pair.Method.Preconditions),
                            RefinedParameterIndexes(pair.Method.Parameters),
                            pair.Method.Postconditions,
                            pair.Method.TypeParameters
                                .Select(parameter => parameter.Name)
                                .ToArray(),
                            pair.TypeSubstitutions,
                            pair.Resolution);
                    }
                }
            }
            baseClassReference = baseClass.BaseClass;
            owner = baseClass;
        }
    }

    private ContractSource RebindSourceParameters(
        ContractSource source,
        MethodNode implementation)
    {
        var implementationParameters = implementation.Parameters;
        var replacements = source.Parameters
            .Zip(
                implementationParameters,
                (sourceParameter, implementationParameter) =>
                    KeyValuePair.Create(
                        sourceParameter.Name,
                        implementationParameter.Name))
            .Where(pair =>
                !pair.Key.Equals(pair.Value, StringComparison.Ordinal))
            .ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.Ordinal);
        var typeReplacements = new Dictionary<string, string>(
            source.TypeSubstitutions,
            StringComparer.Ordinal);
        foreach (var pair in source.MethodTypeParameters
                     .Zip(
                         implementation.TypeParameters,
                         (sourceParameter, implementationParameter) =>
                             KeyValuePair.Create(
                                 sourceParameter,
                                 implementationParameter.Name)))
        {
            typeReplacements[pair.Key] = pair.Value;
        }
        var typeBindings = new TypeRebindings(typeReplacements, name =>
        {
            var declaration = ResolveDeclaration(name, source.Resolution.Declaration,
                source.TypeSubstitutions, memberLookup: true,
                typeArguments: source.Resolution.TypeArguments, argumentsAlreadyBound: true);
            return declaration == null ? null : QualifiedTypeName(declaration);
        }, source.Parameters.Select(parameter => parameter.Name)
            .Append("result").Append("this").ToHashSet(StringComparer.Ordinal),
            SourceValueBindings(source.Resolution).ToDictionary(pair => pair.Key, pair => pair.Value,
                StringComparer.Ordinal));

        return source with
        {
            Parameters = implementationParameters,
            Preconditions = source.Preconditions
                .Select(contract => new RequiresNode(
                    contract.Span,
                    RewriteReferences(
                        AvoidPatternCapture(
                            contract.Condition,
                            replacements),
                        replacements,
                        typeBindings),
                    contract.Message,
                    contract.Attributes))
                .ToArray(),
            Postconditions = source.Postconditions
                .Select(contract => new EnsuresNode(
                    contract.Span,
                    RewriteReferences(
                        AvoidPatternCapture(
                            contract.Condition,
                            replacements),
                        replacements,
                        typeBindings),
                    contract.Message,
                    contract.Attributes))
                .ToArray()
        };
    }

    private static bool HasEntryOrPostconditions(
        IReadOnlyList<ParameterNode> parameters,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions)
        => postconditions.Count > 0
            || ContractVerifier.EffectivePreconditions(parameters, preconditions).Count > 0;

    private IEnumerable<KeyValuePair<string, string>> SourceValueBindings(ResolvedDeclaration source)
    {
        var hiddenNames = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<AstNode>();
        for (var scope = source; ;)
        {
            foreach (var name in FromType(scope, inherited: false))
                yield return name;
            if (_enclosingDeclarations[scope.Declaration] is not { } enclosing)
                break;
            scope = new ResolvedDeclaration(enclosing,
                DeclarationSubstitutions(enclosing, scope.TypeArguments), scope.TypeArguments);
        }

        IEnumerable<KeyValuePair<string, string>> FromType(ResolvedDeclaration scope, bool inherited)
        {
            if (!visited.Add(scope.Declaration))
                yield break;
            if (!inherited)
                foreach (var parameter in DeclarationParameters(scope.Declaration))
                    hiddenNames.Add(parameter.Name);
            IEnumerable<AstNode> members = scope.Declaration switch
            {
                ClassDefinitionNode cls => cls.Fields.Cast<AstNode>().Concat(cls.Properties)
                    .Concat(cls.Methods).Concat(cls.Events).Concat(cls.PreprocessorBlocks),
                InterfaceDefinitionNode iface => iface.Properties.Cast<AstNode>()
                    .Concat(iface.Methods).Concat(iface.PreprocessorBlocks),
                _ => []
            };
            foreach (var member in ExpandContainers(members))
            {
                var visibility = member switch
                {
                    ClassFieldNode field => field.Visibility,
                    PropertyNode property => property.Visibility,
                    MethodNode method => method.Visibility,
                    EventDefinitionNode evt => evt.Visibility,
                    _ => Visibility.Public
                };
                if (inherited && visibility == Visibility.Private)
                    continue;
                var name = member switch
                {
                    ClassFieldNode field => field.Name,
                    PropertyNode property => property.Name,
                    MethodNode method => method.Name,
                    MethodSignatureNode method => method.Name,
                    EventDefinitionNode evt => evt.Name,
                    _ => null
                };
                if (name != null && hiddenNames.Add(name))
                {
                    var isStatic = member switch
                    {
                        ClassFieldNode field => field.IsStatic || field.Modifiers.HasFlag(MethodModifiers.Const),
                        PropertyNode property => property.IsStatic,
                        MethodNode method => method.Modifiers.HasFlag(MethodModifiers.Static),
                        _ => false
                    };
                    yield return KeyValuePair.Create(name, isStatic
                        ? Migration.TypeMapper.CalorToCSharp(QualifiedTypeName(scope)) + "." + name
                        : name);
                }
            }
            // Nearer types also shadow farther values. Do not flatten enclosing
            // or base scopes into one undifferentiated set of protected names.
            foreach (var declaration in _enclosingDeclarations.Keys.Where(declaration =>
                         _enclosingDeclarations[declaration] == scope.Declaration
                         && DeclarationParameters(declaration).Count == 0
                         && !(inherited && declaration is ClassDefinitionNode { Visibility: Visibility.Private })))
                hiddenNames.Add(DeclarationName(declaration));
            var bases = scope.Declaration switch
            {
                ClassDefinitionNode { BaseClass: { } baseName } => [baseName],
                InterfaceDefinitionNode iface => iface.BaseInterfaces,
                _ => (IReadOnlyList<string>)[]
            };
            foreach (var baseName in bases)
            {
                var parent = ResolveDeclaration(baseName, scope.Declaration, scope.Substitutions,
                    typeArguments: scope.TypeArguments);
                if (parent != null)
                    foreach (var name in FromType(parent, inherited: true))
                        yield return name;
            }
        }

        static IEnumerable<AstNode> ExpandContainers(IEnumerable<AstNode> members)
        {
            foreach (var member in members)
            {
                if (member is MemberPreprocessorBlockNode)
                {
                    foreach (var child in ExpandContainers(
                                 Calor.Compiler.Analysis.RecursiveAstWalker.GetAllChildren(member)))
                        yield return child;
                }
                else
                    yield return member;
            }
        }
    }

    private static ExpressionNode RewriteReferences(
        ExpressionNode expression,
        IReadOnlyDictionary<string, string> replacements,
        TypeRebindings? typeReplacements = null)
    {
        if (expression is ReferenceNode reference)
        {
            if (reference.IsNullLiteral)
                return reference;
            var rewritten = RewriteValueReference(reference.Name, replacements, typeReplacements);
            return rewritten.Equals(reference.Name, StringComparison.Ordinal)
                ? reference
                : new ReferenceNode(reference.Span, rewritten, isVerbatim: true);
        }
        if (expression is BinaryOperationNode binary)
        {
            return new BinaryOperationNode(
                binary.Span,
                binary.Operator,
                RewriteReferences(binary.Left, replacements, typeReplacements),
                RewriteReferences(binary.Right, replacements, WithBoundValues(typeReplacements,
                    EnumerateDescendantsAndSelf(binary.Left).OfType<IsPatternNode>()
                        .Select(pattern => pattern.VariableName).OfType<string>())));
        }
        if (expression is UnaryOperationNode unary)
        {
            return new UnaryOperationNode(
                unary.Span,
                unary.Operator,
                RewriteReferences(unary.Operand, replacements, typeReplacements));
        }
        if (expression is ConditionalExpressionNode conditional)
        {
            var branchBindings = WithBoundValues(typeReplacements,
                EnumerateDescendantsAndSelf(conditional.Condition).OfType<IsPatternNode>()
                    .Select(pattern => pattern.VariableName).OfType<string>());
            return new ConditionalExpressionNode(
                conditional.Span,
                RewriteReferences(conditional.Condition, replacements, typeReplacements),
                RewriteReferences(conditional.WhenTrue, replacements, branchBindings),
                RewriteReferences(conditional.WhenFalse, replacements, branchBindings));
        }
        if (expression is ArrayAccessNode arrayAccess)
        {
            return new ArrayAccessNode(
                arrayAccess.Span,
                RewriteReferences(arrayAccess.Array, replacements, typeReplacements),
                RewriteReferences(arrayAccess.Index, replacements, typeReplacements));
        }
        if (expression is ArrayLengthNode arrayLength)
        {
            return new ArrayLengthNode(
                arrayLength.Span,
                RewriteReferences(arrayLength.Array, replacements, typeReplacements));
        }
        if (expression is FieldAccessNode fieldAccess)
        {
            return new FieldAccessNode(
                fieldAccess.Span,
                RewriteReferences(fieldAccess.Target, replacements, typeReplacements),
                fieldAccess.FieldName,
                fieldAccess.FieldNameSpan);
        }
        if (expression is StringOperationNode stringOperation)
        {
            return new StringOperationNode(
                stringOperation.Span,
                stringOperation.Operation,
                stringOperation.Arguments
                    .Select(argument => RewriteReferences(
                        argument,
                        replacements,
                        typeReplacements))
                    .ToArray(),
                stringOperation.ComparisonMode);
        }
        if (expression is ImplicationExpressionNode implication)
        {
            return new ImplicationExpressionNode(
                implication.Span,
                RewriteReferences(implication.Antecedent, replacements, typeReplacements),
                RewriteReferences(implication.Consequent, replacements,
                    WithBoundValues(typeReplacements,
                        EnumerateDescendantsAndSelf(implication.Antecedent).OfType<IsPatternNode>()
                            .Select(pattern => pattern.VariableName).OfType<string>())));
        }
        if (expression is NullCoalesceNode coalesce)
        {
            return new NullCoalesceNode(
                coalesce.Span,
                RewriteReferences(coalesce.Left, replacements, typeReplacements),
                RewriteReferences(coalesce.Right, replacements, typeReplacements));
        }
        if (expression is NullConditionalNode conditionalAccess)
        {
            return new NullConditionalNode(
                conditionalAccess.Span,
                RewriteReferences(
                    conditionalAccess.Target,
                    replacements,
                    typeReplacements),
                conditionalAccess.MemberName);
        }
        if (expression is RangeExpressionNode range)
        {
            return new RangeExpressionNode(
                range.Span,
                range.Start == null
                    ? null
                    : RewriteReferences(range.Start, replacements, typeReplacements),
                range.End == null
                    ? null
                    : RewriteReferences(range.End, replacements, typeReplacements));
        }
        if (expression is IndexFromEndNode indexFromEnd)
        {
            return new IndexFromEndNode(
                indexFromEnd.Span,
                RewriteReferences(
                    indexFromEnd.Offset,
                    replacements,
                    typeReplacements));
        }
        if (expression is TypeOperationNode typeOperation)
        {
            return new TypeOperationNode(
                typeOperation.Span,
                typeOperation.Operation,
                RewriteReferences(
                    typeOperation.Operand,
                    replacements,
                    typeReplacements),
                RewriteTypeName(typeOperation.TargetType, typeReplacements),
                typeOperation.TargetTypeSpan);
        }
        if (expression is IsPatternNode isPattern)
        {
            return new IsPatternNode(
                isPattern.Span,
                RewriteReferences(
                    isPattern.Operand,
                    replacements,
                    typeReplacements),
                RewriteTypeName(isPattern.TargetType, typeReplacements),
                isPattern.VariableName == null
                    ? null
                    : RewriteReferenceName(
                        isPattern.VariableName,
                        replacements),
                isPattern.TargetTypeSpan);
        }
        if (expression is InterpolatedStringNode interpolated)
        {
            return new InterpolatedStringNode(
                interpolated.Span,
                interpolated.Parts.Select(part =>
                    part is InterpolatedStringExpressionNode expressionPart
                        ? new InterpolatedStringExpressionNode(
                            expressionPart.Span,
                            RewriteReferences(
                                expressionPart.Expression,
                                replacements,
                                typeReplacements),
                            expressionPart.FormatSpecifier,
                            expressionPart.AlignmentClause,
                            expressionPart.Intent,
                            expressionPart.SourceText)
                        : part).ToArray())
            {
                IsMultiline = interpolated.IsMultiline,
                IsUtf8 = interpolated.IsUtf8
            };
        }
        if (expression is TypeOfExpressionNode typeOf)
        {
            return new TypeOfExpressionNode(
                typeOf.Span,
                RewriteTypeName(typeOf.TypeName, typeReplacements),
                typeOf.TypeNameSpan);
        }
        if (expression is SizeOfNode sizeOf)
        {
            return new SizeOfNode(
                sizeOf.Span,
                RewriteTypeName(sizeOf.TypeName, typeReplacements),
                sizeOf.TypeNameSpan);
        }
        if (expression is NameOfExpressionNode nameOf)
        {
            return new NameOfExpressionNode(
                nameOf.Span,
                RewriteValueReference(nameOf.Name, replacements, typeReplacements));
        }
        if (expression is AwaitExpressionNode awaitExpression)
        {
            return new AwaitExpressionNode(
                awaitExpression.Span,
                RewriteReferences(
                    awaitExpression.Awaited,
                    replacements,
                    typeReplacements),
                awaitExpression.ConfigureAwait);
        }
        if (expression is ThrowExpressionNode throwExpression)
        {
            return new ThrowExpressionNode(
                throwExpression.Span,
                RewriteReferences(
                    throwExpression.Exception,
                    replacements,
                    typeReplacements));
        }
        if (expression is AddressOfNode addressOf)
        {
            return new AddressOfNode(
                addressOf.Span,
                RewriteReferences(addressOf.Operand, replacements, typeReplacements));
        }
        if (expression is PointerDereferenceNode dereference)
        {
            return new PointerDereferenceNode(
                dereference.Span,
                RewriteReferences(dereference.Operand, replacements, typeReplacements));
        }
        if (expression is CollectionContainsNode contains)
        {
            return new CollectionContainsNode(
                contains.Span,
                RewriteReferenceName(contains.CollectionName, replacements),
                RewriteReferences(
                    contains.KeyOrValue,
                    replacements,
                    typeReplacements),
                contains.Mode);
        }
        if (expression is CollectionCountNode count)
        {
            return new CollectionCountNode(
                count.Span,
                RewriteReferences(count.Collection, replacements, typeReplacements));
        }
        if (expression is CharOperationNode charOperation)
        {
            return new CharOperationNode(
                charOperation.Span,
                charOperation.Operation,
                charOperation.Arguments
                    .Select(argument => RewriteReferences(
                        argument,
                        replacements,
                        typeReplacements))
                    .ToArray());
        }
        if (expression is StringBuilderOperationNode stringBuilder)
        {
            return new StringBuilderOperationNode(
                stringBuilder.Span,
                stringBuilder.Operation,
                stringBuilder.Arguments
                    .Select(argument => RewriteReferences(
                        argument,
                        replacements,
                        typeReplacements))
                    .ToArray());
        }
        if (expression is CallExpressionNode call)
        {
            return new CallExpressionNode(
                call.Span,
                RewriteValueReference(call.Target, replacements, typeReplacements),
                call.Arguments
                    .Select(argument => RewriteReferences(
                        argument,
                        replacements,
                        typeReplacements))
                    .ToArray(),
                call.ArgumentNames,
                call.ArgumentModifiers,
                call.TypeArguments?
                    .Select(typeArgument => RewriteTypeName(
                        typeArgument,
                        typeReplacements))
                    .ToArray(),
                call.CalleeSpan,
                call.ReceiverSpan);
        }
        if (expression is NewExpressionNode newExpression)
        {
            return new NewExpressionNode(
                newExpression.Span,
                RewriteTypeName(newExpression.TypeName, typeReplacements),
                newExpression.TypeArguments
                    .Select(typeArgument => RewriteTypeName(
                        typeArgument,
                        typeReplacements))
                    .ToArray(),
                newExpression.Arguments
                    .Select(argument => RewriteReferences(
                        argument,
                        replacements,
                        typeReplacements))
                    .ToArray(),
                newExpression.Initializers
                    .Select(initializer => new ObjectInitializerAssignment(
                        initializer.PropertyName,
                        RewriteReferences(
                            initializer.Value,
                            replacements,
                            typeReplacements)))
                    .ToArray(),
                newExpression.TypeNameSpan,
                argumentNames: newExpression.ArgumentNames,
                collectionInitializers: newExpression.CollectionInitializers
                    .Select(entry => (CallExpressionNode)RewriteReferences(
                        entry, replacements, typeReplacements))
                    .ToArray());
        }
        if (expression is AnonymousObjectCreationNode anonymousObject)
        {
            return new AnonymousObjectCreationNode(
                anonymousObject.Span,
                anonymousObject.Initializers
                    .Select(initializer => new ObjectInitializerAssignment(
                        initializer.PropertyName,
                        RewriteReferences(
                            initializer.Value,
                            replacements,
                            typeReplacements)))
                    .ToArray());
        }
        if (expression is ExpressionCallNode expressionCall)
        {
            return new ExpressionCallNode(
                expressionCall.Span,
                RewriteReferences(
                    expressionCall.TargetExpression,
                    replacements,
                    typeReplacements),
                expressionCall.Arguments
                    .Select(argument => RewriteReferences(
                        argument,
                        replacements,
                        typeReplacements))
                    .ToArray(),
                expressionCall.ArgumentNames,
                expressionCall.ArgumentModifiers,
                expressionCall.TypeArguments?.Select(type => RewriteTypeName(type, typeReplacements)).ToArray());
        }
        if (expression is ForallExpressionNode forall)
        {
            var (boundVariables, body) = AvoidReplacementCapture(
                forall.BoundVariables,
                forall.Body,
                replacements);
            var nested = replacements
                .Where(pair => !boundVariables.Any(variable =>
                    variable.Name.Equals(pair.Key, StringComparison.Ordinal)))
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal);
            return new ForallExpressionNode(
                forall.Span,
                RewriteQuantifierTypes(boundVariables, typeReplacements),
                RewriteReferences(body, nested, WithBoundValues(typeReplacements,
                    boundVariables.Select(variable => variable.Name))));
        }
        if (expression is ExistsExpressionNode exists)
        {
            var (boundVariables, body) = AvoidReplacementCapture(
                exists.BoundVariables,
                exists.Body,
                replacements);
            var nested = replacements
                .Where(pair => !boundVariables.Any(variable =>
                    variable.Name.Equals(pair.Key, StringComparison.Ordinal)))
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal);
            return new ExistsExpressionNode(
                exists.Span,
                RewriteQuantifierTypes(boundVariables, typeReplacements),
                RewriteReferences(body, nested, WithBoundValues(typeReplacements,
                    boundVariables.Select(variable => variable.Name))));
        }
        return expression;
    }

    private static string RewriteReferenceName(
        string name,
        IReadOnlyDictionary<string, string> replacements)
    {
        foreach (var (oldName, newName) in replacements)
        {
            if (name.Equals(oldName, StringComparison.Ordinal))
                return newName;
            if (name.StartsWith(oldName + ".", StringComparison.Ordinal))
                return newName + name[oldName.Length..];
        }
        return name;
    }

    private static string RewriteValueReference(
        string name,
        IReadOnlyDictionary<string, string> replacements,
        TypeRebindings? typeBindings)
    {
        var root = name.Split('.')[0];
        if (replacements.ContainsKey(root) || typeBindings?.Values?.Contains(root) == true)
            return RewriteReferenceName(name, replacements);
        if (typeBindings == null)
            return name;
        if (typeBindings.ValueReplacements?.TryGetValue(root, out var value) == true)
            return value + name[root.Length..];
        for (var end = name.Length; end > 0; end = name.LastIndexOf('.', end - 1))
        {
            var prefix = name[..end];
            var rewritten = RewriteTypeName(prefix, typeBindings);
            if (!rewritten.Equals(prefix, StringComparison.Ordinal))
                return rewritten + name[end..];
        }
        return name;
    }

    private static TypeRebindings? WithBoundValues(TypeRebindings? bindings, IEnumerable<string> names) =>
        bindings == null ? null : bindings with
        {
            Values = (bindings.Values ?? Enumerable.Empty<string>())
                .Concat(names).ToHashSet(StringComparer.Ordinal)
        };

    private static ExpressionNode AvoidPatternCapture(
        ExpressionNode expression,
        IReadOnlyDictionary<string, string> replacements)
    {
        var replacementTargets = replacements.Values
            .ToHashSet(StringComparer.Ordinal);
        var patternNames = EnumerateDescendantsAndSelf(expression)
            .OfType<IsPatternNode>()
            .Select(pattern => pattern.VariableName)
            .OfType<string>()
            .Where(replacementTargets.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (patternNames.Length == 0)
            return expression;

        var usedNames = replacements.Keys
            .Concat(replacements.Values)
            .Concat(patternNames)
            .ToHashSet(StringComparer.Ordinal);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var patternName in patternNames)
        {
            var suffix = 0;
            string freshName;
            do
            {
                freshName = $"__contract_{patternName}_{suffix++}";
            }
            while (!usedNames.Add(freshName));
            renames.Add(patternName, freshName);
        }
        return RewriteReferences(expression, renames);
    }

    private static IEnumerable<AstNode> EnumerateDescendantsAndSelf(
        AstNode node)
    {
        yield return node;
        foreach (var child in Calor.Compiler.Analysis.RecursiveAstWalker
                     .GetAllChildren(node))
        {
            foreach (var descendant in EnumerateDescendantsAndSelf(child))
                yield return descendant;
        }
    }

    private sealed record TypeRebindings(
        IReadOnlyDictionary<string, string> Parameters,
        Func<string, string?> Qualify,
        IReadOnlySet<string>? Values = null,
        IReadOnlyDictionary<string, string>? ValueReplacements = null);

    private static string RewriteTypeName(string typeName, TypeRebindings? replacements)
    {
        if (replacements == null)
            return typeName;
        if (replacements.Parameters.TryGetValue(typeName, out var parameter))
            return parameter;
        if (Migration.TypeMapper.IsPrimitiveType(typeName))
            return typeName;
        if (Migration.TypeMapper.ExtractBracketValue(typeName, "ARRAY[element=") is { } element)
            return RewriteTypeName(element, replacements) + "[]";
        if (Migration.TypeMapper.ExtractBracketValue(typeName, "NULLABLE[inner=") is { } inner)
            return "NULLABLE[inner=" + RewriteTypeName(inner, replacements) + "]";
        if (typeName.StartsWith('[') && typeName.EndsWith(']'))
            return RewriteTypeName(typeName[1..^1], replacements) + "[]";
        if (typeName.StartsWith('?'))
            return "?" + RewriteTypeName(typeName[1..], replacements);
        if (typeName.StartsWith('(') && typeName.EndsWith(')'))
            return Migration.TypeMapper.MapTupleType(typeName, elementType =>
                RewriteTypeName(elementType, replacements));
        if (typeName.EndsWith('?') || typeName.EndsWith('*'))
            return RewriteTypeName(typeName[..^1], replacements) + typeName[^1];
        if (typeName.EndsWith(']') && typeName.LastIndexOf('[') is var arrayStart && arrayStart >= 0
            && typeName[(arrayStart + 1)..^1].All(character => character == ','))
            return RewriteTypeName(typeName[..arrayStart], replacements) + typeName[arrayStart..];
        var rewritten = string.Join(".", ParseQualifiedTypeReference(typeName).Select(reference =>
            reference.Arguments.Count == 0 ? reference.Name : reference.Name + "<"
                + string.Join(",", reference.Arguments.Select(argument =>
                    RewriteTypeName(argument, replacements))) + ">"));
        return replacements.Qualify(rewritten) ?? rewritten;
    }

    private static IReadOnlyList<QuantifierVariableNode> RewriteQuantifierTypes(
        IReadOnlyList<QuantifierVariableNode> variables,
        TypeRebindings? replacements) =>
        replacements == null
            ? variables
            : variables.Select(variable => new QuantifierVariableNode(
                variable.Span,
                variable.Name,
                RewriteTypeName(variable.TypeName, replacements),
                variable.IdentifierSpan,
                variable.TypeNameSpan)).ToArray();

    private static (
        IReadOnlyList<QuantifierVariableNode> Variables,
        ExpressionNode Body) AvoidReplacementCapture(
            IReadOnlyList<QuantifierVariableNode> variables,
            ExpressionNode body,
            IReadOnlyDictionary<string, string> replacements)
    {
        var replacementTargets = replacements.Values
            .ToHashSet(StringComparer.Ordinal);
        var usedNames = replacements.Keys
            .Concat(replacements.Values)
            .Concat(variables.Select(variable => variable.Name))
            .ToHashSet(StringComparer.Ordinal);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var rewrittenVariables = variables
            .Select(variable =>
            {
                if (!replacementTargets.Contains(variable.Name))
                    return variable;
                var suffix = 0;
                string freshName;
                do
                {
                    freshName = $"__contract_{variable.Name}_{suffix++}";
                }
                while (!usedNames.Add(freshName));
                renames.Add(variable.Name, freshName);
                return new QuantifierVariableNode(
                    variable.Span,
                    freshName,
                    variable.TypeName,
                    variable.IdentifierSpan,
                    variable.TypeNameSpan);
            })
            .ToArray();
        return renames.Count == 0
            ? (variables, body)
            : (rewrittenVariables, RewriteReferences(body, renames));
    }

    private InheritedContractInfo CreateInheritedContractInfo(
        MethodNode implementingMethod,
        IReadOnlyList<ContractSource> sources)
    {
        var sourcePreconditions = sources
            .Select(source => Conjoin(
                source.Preconditions.Select(contract => contract.Condition),
                implementingMethod.Span))
            .ToArray();
        var effectivePrecondition = Disjoin(
            sourcePreconditions,
            implementingMethod.Span);
        var preconditions = effectivePrecondition is BoolLiteralNode { Value: true }
            ? Array.Empty<RequiresNode>()
            : new[]
            {
                new RequiresNode(
                    implementingMethod.Span,
                    effectivePrecondition,
                    null,
                    new AttributeCollection())
            };
        var postconditions = sources
            .Where(source => source.Postconditions.Count > 0)
            .Select(source =>
            {
                var sourcePrecondition = Conjoin(
                    source.Preconditions.Select(contract => contract.Condition),
                    implementingMethod.Span);
                var sourcePostcondition = Conjoin(
                    source.Postconditions.Select(contract => contract.Condition),
                    implementingMethod.Span);
                return new EnsuresNode(
                    implementingMethod.Span,
                    QualifyPostcondition(
                        sourcePrecondition,
                        sourcePostcondition,
                        implementingMethod.Span),
                    null,
                    new AttributeCollection());
            })
            .ToArray();
        var (refinementGuards, explicitPreconditions) = SplitInheritedPreconditions(
            implementingMethod,
            sources,
            preconditions);
        return new InheritedContractInfo(
            sources.Select(source => new InheritedContractSource(
                source.TypeName,
                source.MethodName,
                source.MethodId)).ToArray(),
            preconditions,
            postconditions,
            refinementGuards,
            explicitPreconditions);
    }

    /// <summary>
    /// #1735: splits the effective inherited precondition into what code generation checks
    /// as a parameter refinement (an <c>ArgumentOutOfRangeException</c> guard in every
    /// contract mode, like a refinement written on the implementation) and what it checks as
    /// an explicit precondition. One source gives one guard per refined parameter plus its
    /// explicit preconditions. Several sources weaken by disjunction, so the guard is the
    /// disjunction of each source's refinements (only when every source refines something)
    /// and, if any source also has explicit preconditions, the whole effective precondition
    /// is checked as a precondition after it. Conditions reuse the rebound source nodes.
    /// </summary>
    private static (IReadOnlyList<InheritedRefinementGuard> Guards, IReadOnlyList<RequiresNode> Explicit)
        SplitInheritedPreconditions(
            MethodNode implementingMethod,
            IReadOnlyList<ContractSource> sources,
            IReadOnlyList<RequiresNode> effectivePreconditions)
    {
        string ParameterName(int index) => implementingMethod.Parameters[index].Name;
        string SourceName(ContractSource source) => $"{source.TypeName}.{source.MethodName}";

        if (sources.Count == 1)
        {
            var source = sources[0];
            var refinementCount = source.RefinedParameterIndexes.Count;
            var guards = source.Preconditions
                .Take(refinementCount)
                .Select((contract, position) =>
                {
                    var parameterName = ParameterName(source.RefinedParameterIndexes[position]);
                    return new InheritedRefinementGuard(
                        contract.Condition,
                        [parameterName],
                        $"inline refinement for parameter '{parameterName}' inherited from {SourceName(source)}");
                })
                .ToArray();
            return (guards, source.Preconditions.Skip(refinementCount).ToArray());
        }

        var hasExplicit = sources.Any(source =>
            source.Preconditions.Count > source.RefinedParameterIndexes.Count);
        IReadOnlyList<RequiresNode> explicitPreconditions = hasExplicit
            ? effectivePreconditions
            : Array.Empty<RequiresNode>();
        if (sources.Any(source => source.RefinedParameterIndexes.Count == 0))
            return (Array.Empty<InheritedRefinementGuard>(), explicitPreconditions);

        var disjunction = Disjoin(
            sources.Select(source => Conjoin(
                source.Preconditions
                    .Take(source.RefinedParameterIndexes.Count)
                    .Select(contract => contract.Condition),
                implementingMethod.Span)),
            implementingMethod.Span);
        var parameterNames = sources
            .SelectMany(source => source.RefinedParameterIndexes)
            .Distinct()
            .Order()
            .Select(ParameterName)
            .ToArray();
        var description = "inline refinements inherited from "
            + string.Join(", ", sources.Select(SourceName));
        return ([new InheritedRefinementGuard(disjunction, parameterNames, description)],
            explicitPreconditions);
    }

    private void AddInheritedConflictViolation(
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        InheritedContractInfo inherited,
        List<ContractViolation> violations)
    {
        if (_z3Prover == null || inherited.Postconditions.Count < 2)
            return;

        var combined = Conjoin(
            inherited.Postconditions.Select(contract => contract.Condition),
            implementingMethod.Span);
        var impossible = _z3Prover.CheckPostconditionStrengthening(
            GetParameterList(implementingMethod.Parameters),
            implementingMethod.Output?.TypeName,
            new BoolLiteralNode(implementingMethod.Span, false),
            combined);
        if (impossible.Outcome?.Status == ProofStatus.Assumed)
        {
            // #1413: contradictory only in the solver's non-null model (null may satisfy both).
            _implicationUnestablished = true;
            _diagnostics.ReportWarning(implementingMethod.Span, DiagnosticCode.ImplicationAssumed,
                $"Inherited contracts for '{classNode.Name}.{implementingMethod.Name}' are contradictory only under "
                + $"an assumption [{string.Join("; ", impossible.Outcome.Assumptions)}]; not reported as incompatible.");
            return;
        }
        if (impossible.Status is ImplicationStatus.Unknown or ImplicationStatus.Unsupported)
        {
            // #1413 review round 3: a refusal is reported, and compatibility is not claimed.
            _implicationUnestablished = true;
            _diagnostics.ReportWarning(implementingMethod.Span, DiagnosticCode.ImplicationUnknown,
                $"Could not establish whether the inherited contracts for '{classNode.Name}.{implementingMethod.Name}' "
                + $"are compatible: {impossible.Outcome?.Reason}");
            return;
        }
        if (impossible.Status != ImplicationStatus.Proven)
            return;

        var violation = new ContractViolation(
            ContractViolationType.IncompatibleInheritedContracts,
            inherited.SourceDisplayName,
            implementingMethod.Name,
            "Inherited postconditions are mutually incompatible");
        violations.Add(violation);
        _diagnostics.ReportError(
            implementingMethod.Span,
            DiagnosticCode.IncompatibleInheritedContracts,
            $"Inherited contracts for '{classNode.Name}.{implementingMethod.Name}' "
            + $"are incompatible: {inherited.SourceDisplayName}");
    }

    private static ExpressionNode Conjoin(
        IEnumerable<ExpressionNode> expressions,
        TextSpan span) =>
        Combine(expressions, BinaryOperator.And, true, span);

    private static ExpressionNode Disjoin(
        IEnumerable<ExpressionNode> expressions,
        TextSpan span) =>
        Combine(expressions, BinaryOperator.Or, false, span);

    private static ExpressionNode QualifyPostcondition(
        ExpressionNode precondition,
        ExpressionNode postcondition,
        TextSpan span) =>
        precondition is BoolLiteralNode { Value: true }
            || postcondition is BoolLiteralNode { Value: true }
            ? postcondition
            : new ImplicationExpressionNode(
                span,
                precondition,
                postcondition);

    private static ExpressionNode Combine(
        IEnumerable<ExpressionNode> expressions,
        BinaryOperator operation,
        bool identity,
        TextSpan span)
    {
        using var enumerator = expressions.GetEnumerator();
        if (!enumerator.MoveNext())
            return new BoolLiteralNode(span, identity);

        var combined = enumerator.Current;
        while (enumerator.MoveNext())
        {
            combined = new BinaryOperationNode(
                span,
                operation,
                combined,
                enumerator.Current);
        }
        return combined;
    }

    /// <summary>
    /// The parameter index of each refinement projection that
    /// <see cref="RefinementPreconditions.Effective"/> puts before the explicit preconditions.
    /// </summary>
    private static int[] RefinedParameterIndexes(IReadOnlyList<ParameterNode> parameters) =>
        parameters
            .Select((parameter, index) => (parameter, index))
            .Where(pair => !pair.parameter.Modifier.HasFlag(ParameterModifier.Out)
                && pair.parameter.InlineRefinement != null)
            .Select(pair => pair.index)
            .ToArray();

    /// <param name="RefinedParameterIndexes">
    /// One parameter index per leading entry of <paramref name="Preconditions"/> that is a
    /// projected parameter refinement; the remaining entries are explicit preconditions.
    /// </param>
    private sealed record ContractSource(
        string TypeName,
        string MethodName,
        string MethodId,
        IReadOnlyList<ParameterNode> Parameters,
        IReadOnlyList<RequiresNode> Preconditions,
        IReadOnlyList<int> RefinedParameterIndexes,
        IReadOnlyList<EnsuresNode> Postconditions,
        IReadOnlyList<string> MethodTypeParameters,
        IReadOnlyDictionary<string, string> TypeSubstitutions,
        ResolvedDeclaration Resolution)
    {
        public bool HasContracts =>
            Preconditions.Count > 0 || Postconditions.Count > 0;
    }

    private sealed record InterfaceMethodSource(
        InterfaceDefinitionNode Interface,
        MethodSignatureNode Method,
        IReadOnlyDictionary<string, string> TypeSubstitutions,
        ResolvedDeclaration Resolution);

    private sealed record TypeReference(
        string Name,
        IReadOnlyList<string> Arguments);

    private static IReadOnlyList<(string Name, string Type)> GetParameterList(IReadOnlyList<ParameterNode> parameters)
    {
        return parameters.Select(p => (p.Name, p.TypeName)).ToList();
    }

    /// <summary>
    /// Checks if interface precondition implies implementer precondition.
    /// Returns a violation if the implication fails (implementer is stronger).
    /// </summary>
    private ContractViolation? CheckPreconditionImplication(
        IReadOnlyList<(string Name, string Type)> parameters,
        ExpressionNode interfacePrecondition,
        ExpressionNode implementerPrecondition,
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        string sourceTypeName,
        string sourceMethodName,
        TextSpan implSpan)
    {
        if (AreIdentical(interfacePrecondition, implementerPrecondition))
            return null;

        // Try Z3 first if available
        if (_z3Prover != null)
        {
            var z3Result = _z3Prover.CheckPreconditionWeakening(
                parameters,
                interfacePrecondition,
                implementerPrecondition);

            switch (z3Result.Status)
            {
                case ImplicationStatus.Proven:
                    // Implication proven - no violation
                    _diagnostics.ReportInfo(
                        implSpan,
                        DiagnosticCode.ImplicationProvenByZ3,
                        $"Precondition weakening proven by Z3 for '{classNode.Name}.{implementingMethod.Name}'");
                    return null;

                case ImplicationStatus.Disproven:
                    // Implication disproven - this is a violation
                    var violation = new ContractViolation(
                        ContractViolationType.StrongerPrecondition,
                        sourceTypeName,
                        sourceMethodName,
                        $"Precondition is stronger than interface contract (LSP violation). {z3Result.CounterexampleDescription}");

                    _diagnostics.ReportError(
                        implSpan,
                        DiagnosticCode.StrongerPrecondition,
                        $"LSP violation: Precondition in '{classNode.Name}.{implementingMethod.Name}' is stronger than '{sourceTypeName}.{sourceMethodName}'. {z3Result.CounterexampleDescription}");
                    return violation;

                case ImplicationStatus.Unknown when z3Result.Outcome?.Status == ProofStatus.Assumed:
                    // #1413: the solver's proof rests on a named assumption (a contract that
                    // can throw, or a null the solver cannot represent). Report it as Assumed
                    // and claim nothing: no "proven", no syntactic heuristic, no "valid".
                    ReportImplicationAssumed(implSpan, "Precondition weakening",
                        classNode, implementingMethod, z3Result.Outcome);
                    return null;

                case ImplicationStatus.Unknown:
                    // Could not determine - fall back to heuristics
                    _diagnostics.ReportWarning(
                        implSpan,
                        DiagnosticCode.ImplicationUnknown,
                        $"Could not determine if precondition weakening is valid for '{classNode.Name}.{implementingMethod.Name}', using heuristics");
                    break;

                case ImplicationStatus.Unsupported:
                    // #1413: a refusal is reported; the heuristic that follows establishes nothing.
                    _diagnostics.ReportWarning(
                        implSpan,
                        DiagnosticCode.ImplicationUnknown,
                        $"Could not establish precondition weakening for '{classNode.Name}.{implementingMethod.Name}': {z3Result.Outcome?.Reason}");
                    break;
            }
        }

        // Fall back to heuristic checking
        var heuristicViolation = CheckPreconditionHeuristic(
            interfacePrecondition,
            implementerPrecondition,
            classNode,
            implementingMethod,
            sourceTypeName,
            sourceMethodName,
            implSpan);
        // #1413: a syntactic heuristic establishes nothing. After the solver declined, a
        // heuristic acceptance must not turn into a "contract inheritance valid" claim.
        if (heuristicViolation == null)
            _implicationUnestablished = true;
        return heuristicViolation;
    }

    /// <summary>
    /// Checks if implementer postcondition implies interface postcondition.
    /// Returns a violation if the implication fails (implementer is weaker).
    /// </summary>
    private ContractViolation? CheckPostconditionImplication(
        IReadOnlyList<(string Name, string Type)> parameters,
        string? outputType,
        ExpressionNode interfacePostcondition,
        ExpressionNode interfaceGuarantee,
        ExpressionNode interfacePrecondition,
        ExpressionNode implementerPostcondition,
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        string sourceTypeName,
        string sourceMethodName,
        TextSpan implSpan)
    {
        if (AreIdentical(interfaceGuarantee, implementerPostcondition))
            return null;

        // Try Z3 first if available
        if (_z3Prover != null)
        {
            var z3Result = _z3Prover.CheckPostconditionStrengthening(
                parameters,
                outputType,
                interfaceGuarantee,
                implementerPostcondition,
                interfacePrecondition);

            switch (z3Result.Status)
            {
                case ImplicationStatus.Proven:
                    // Implication proven - no violation
                    _diagnostics.ReportInfo(
                        implSpan,
                        DiagnosticCode.ImplicationProvenByZ3,
                        $"Postcondition strengthening proven by Z3 for '{classNode.Name}.{implementingMethod.Name}'");
                    return null;

                case ImplicationStatus.Disproven:
                    // Implication disproven - this is a violation
                    var violation = new ContractViolation(
                        ContractViolationType.WeakerPostcondition,
                        sourceTypeName,
                        sourceMethodName,
                        $"Postcondition is weaker than interface contract (LSP violation). {z3Result.CounterexampleDescription}");

                    _diagnostics.ReportError(
                        implSpan,
                        DiagnosticCode.WeakerPostcondition,
                        $"LSP violation: Postcondition in '{classNode.Name}.{implementingMethod.Name}' is weaker than '{sourceTypeName}.{sourceMethodName}'. {z3Result.CounterexampleDescription}");
                    return violation;

                case ImplicationStatus.Unknown when z3Result.Outcome?.Status == ProofStatus.Assumed:
                    ReportImplicationAssumed(implSpan, "Postcondition strengthening",
                        classNode, implementingMethod, z3Result.Outcome);
                    return null;

                case ImplicationStatus.Unknown:
                    // Could not determine - fall back to heuristics
                    _diagnostics.ReportWarning(
                        implSpan,
                        DiagnosticCode.ImplicationUnknown,
                        $"Could not determine if postcondition strengthening is valid for '{classNode.Name}.{implementingMethod.Name}', using heuristics");
                    break;

                case ImplicationStatus.Unsupported:
                    // #1413: a refusal is reported; the heuristic that follows establishes nothing.
                    _diagnostics.ReportWarning(
                        implSpan,
                        DiagnosticCode.ImplicationUnknown,
                        $"Could not establish postcondition strengthening for '{classNode.Name}.{implementingMethod.Name}': {z3Result.Outcome?.Reason}");
                    break;
            }
        }

        // Fall back to heuristic checking
        var heuristicViolation = CheckPostconditionHeuristic(
            interfacePostcondition,
            implementerPostcondition,
            classNode,
            implementingMethod,
            sourceTypeName,
            sourceMethodName,
            implSpan);
        if (heuristicViolation == null)
            _implicationUnestablished = true;
        return heuristicViolation;
    }

    private void ReportImplicationAssumed(
        TextSpan implSpan,
        string check,
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        ProofOutcome outcome)
    {
        _implicationUnestablished = true;
        _diagnostics.ReportWarning(
            implSpan,
            DiagnosticCode.ImplicationAssumed,
            $"{check} for '{classNode.Name}.{implementingMethod.Name}' is Assumed, not proven "
            + $"[{string.Join("; ", outcome.Assumptions)}]: {outcome.Reason}");
    }

    /// <summary>
    /// Heuristic check for precondition weakening.
    /// </summary>
    private ContractViolation? CheckPreconditionHeuristic(
        ExpressionNode interfacePrecondition,
        ExpressionNode implementerPrecondition,
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        string sourceTypeName,
        string sourceMethodName,
        TextSpan implSpan)
    {
        // Check if implementer precondition is weaker or equal (valid)
        if (IsWeakerOrEqual(implementerPrecondition, interfacePrecondition))
        {
            return null;
        }

        // Check if implementer precondition is strictly stronger (violation)
        if (IsStronger(implementerPrecondition, interfacePrecondition))
        {
            var violation = new ContractViolation(
                ContractViolationType.StrongerPrecondition,
                sourceTypeName,
                sourceMethodName,
                "Precondition is stronger than interface contract (LSP violation)");

            _diagnostics.ReportError(
                implSpan,
                DiagnosticCode.StrongerPrecondition,
                $"LSP violation: Precondition in '{classNode.Name}.{implementingMethod.Name}' is stronger than '{sourceTypeName}.{sourceMethodName}'");
            return violation;
        }

        var unknownViolation = new ContractViolation(
            ContractViolationType.StrongerPrecondition,
            sourceTypeName,
            sourceMethodName,
            "Precondition weakening could not be proven");
        _diagnostics.ReportError(
            implSpan,
            DiagnosticCode.StrongerPrecondition,
            $"LSP violation: Could not prove that precondition in "
            + $"'{classNode.Name}.{implementingMethod.Name}' is no stronger than "
            + $"'{sourceTypeName}.{sourceMethodName}'");
        return unknownViolation;
    }

    /// <summary>
    /// Heuristic check for postcondition strengthening.
    /// </summary>
    private ContractViolation? CheckPostconditionHeuristic(
        ExpressionNode interfacePostcondition,
        ExpressionNode implementerPostcondition,
        ClassDefinitionNode classNode,
        MethodNode implementingMethod,
        string sourceTypeName,
        string sourceMethodName,
        TextSpan implSpan)
    {
        // Check if implementer postcondition is stronger or equal (valid)
        if (IsStrongerOrEqual(implementerPostcondition, interfacePostcondition))
        {
            return null;
        }
        if (interfacePostcondition is ImplicationExpressionNode implication
            && IsStrongerOrEqual(
                implementerPostcondition,
                implication.Consequent))
        {
            return null;
        }

        // Check if implementer postcondition is strictly weaker (violation)
        if (IsWeaker(implementerPostcondition, interfacePostcondition))
        {
            var violation = new ContractViolation(
                ContractViolationType.WeakerPostcondition,
                sourceTypeName,
                sourceMethodName,
                "Postcondition is weaker than interface contract (LSP violation)");

            _diagnostics.ReportError(
                implSpan,
                DiagnosticCode.WeakerPostcondition,
                $"LSP violation: Postcondition in '{classNode.Name}.{implementingMethod.Name}' is weaker than '{sourceTypeName}.{sourceMethodName}'");
            return violation;
        }

        var unknownViolation = new ContractViolation(
            ContractViolationType.WeakerPostcondition,
            sourceTypeName,
            sourceMethodName,
            "Postcondition strengthening could not be proven");
        _diagnostics.ReportError(
            implSpan,
            DiagnosticCode.WeakerPostcondition,
            $"LSP violation: Could not prove that postcondition in "
            + $"'{classNode.Name}.{implementingMethod.Name}' is no weaker than "
            + $"'{sourceTypeName}.{sourceMethodName}'");
        return unknownViolation;
    }

    private TypeRebindings SignatureBindings(
        AstNode owner,
        IReadOnlyList<TypeParameterNode> methodParameters,
        ResolvedDeclaration? context = null)
    {
        var typeArguments = context?.TypeArguments
            ?? new Dictionary<AstNode, IReadOnlyList<string>>();
        var replacements = DeclarationSubstitutions(owner, typeArguments);
        for (var index = 0; index < methodParameters.Count; index++)
            replacements[methodParameters[index].Name] = $"!{index}";
        return new TypeRebindings(replacements, name =>
        {
            var resolved = ResolveDeclaration(name, owner, replacements,
                memberLookup: true, typeArguments: typeArguments, argumentsAlreadyBound: true);
            return resolved == null ? null : QualifiedTypeName(resolved);
        });
    }

    private bool ParametersMatch(
        IReadOnlyList<ParameterNode> impl,
        IReadOnlyList<ParameterNode> contract,
        IReadOnlyList<TypeParameterNode> implementationTypeParameters,
        IReadOnlyList<TypeParameterNode> contractTypeParameters,
        AstNode implementationOwner,
        ResolvedDeclaration contractDeclaration)
    {
        if (impl.Count != contract.Count)
            return false;

        var implementationBindings = SignatureBindings(implementationOwner, implementationTypeParameters);
        var contractBindings = SignatureBindings(
            contractDeclaration.Declaration, contractTypeParameters, contractDeclaration);
        for (int i = 0; i < impl.Count; i++)
        {
            var implementationSignature = TypeIdentity.CanonicalizeSignature(
                RewriteTypeName(impl[i].TypeName, implementationBindings),
                Array.Empty<string>());
            var contractSignature = TypeIdentity.CanonicalizeSignature(
                RewriteTypeName(contract[i].TypeName, contractBindings),
                Array.Empty<string>());
            if (impl[i].Modifier != contract[i].Modifier
                || !implementationSignature.Equals(
                    contractSignature,
                    StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private bool MethodsMatch(
        MethodNode implementation,
        MethodSignatureNode contract,
        AstNode implementationOwner,
        ResolvedDeclaration contractDeclaration) =>
        implementation.Name.Equals(contract.Name, StringComparison.Ordinal)
        && implementation.TypeParameters.Count == contract.TypeParameters.Count
        && ParametersMatch(
            implementation.Parameters,
            contract.Parameters,
            implementation.TypeParameters,
            contract.TypeParameters,
            implementationOwner,
            contractDeclaration);

    private bool InterfaceMethodMatches(
        MethodNode implementation,
        InterfaceMethodSource source,
        ClassDefinitionNode owner,
        IReadOnlyList<InterfaceDefinitionNode> interfaces)
    {
        var name = implementation.Name;
        var separator = name.LastIndexOf('.');
        if (separator >= 0)
        {
            var resolved = ResolveDeclaration(name[..separator], owner, memberLookup: true);
            if (resolved?.Declaration != source.Interface)
                return false;
            if (ResolvedIdentity(resolved) != ResolvedIdentity(source.Resolution))
                return false;
            name = name[(separator + 1)..];
        }
        return name.Equals(source.Method.Name, StringComparison.Ordinal)
        && implementation.TypeParameters.Count
            == source.Method.TypeParameters.Count
        && ParametersMatch(
            implementation.Parameters,
            source.Method.Parameters,
            implementation.TypeParameters,
            source.Method.TypeParameters,
            owner,
            source.Resolution);
    }

    private bool MethodsMatch(
        MethodNode implementation,
        MethodNode contract,
        AstNode implementationOwner,
        ResolvedDeclaration contractDeclaration) =>
        implementation.Name.Equals(contract.Name, StringComparison.Ordinal)
        && implementation.TypeParameters.Count == contract.TypeParameters.Count
        && ParametersMatch(
            implementation.Parameters,
            contract.Parameters,
            implementation.TypeParameters,
            contract.TypeParameters,
            implementationOwner,
            contractDeclaration);

    private static string SubstituteTypeName(
        string typeName,
        IReadOnlyDictionary<string, string> substitutions)
    {
        if (substitutions.TryGetValue(typeName, out var replacement))
            return replacement;

        return string.Join(".", ParseQualifiedTypeReference(typeName).Select(reference =>
            reference.Arguments.Count == 0 ? reference.Name : reference.Name
                + "<" + string.Join(",", reference.Arguments.Select(argument =>
                    SubstituteTypeName(argument, substitutions))) + ">"));
    }

    private static IReadOnlyList<TypeReference> ParseQualifiedTypeReference(string typeName)
    {
        var segments = new List<TypeReference>();
        var start = 0;
        var depth = 0;
        for (var index = 0; index < typeName.Length; index++)
        {
            if (typeName[index] == '<')
                depth++;
            else if (typeName[index] == '>')
                depth--;
            else if (typeName[index] == '.' && depth == 0)
            {
                segments.Add(ParseTypeReference(typeName[start..index].Trim()));
                start = index + 1;
            }
        }
        segments.Add(ParseTypeReference(typeName[start..].Trim()));
        return segments;
    }

    private static TypeReference ParseTypeReference(string typeName)
    {
        var genericStart = typeName.IndexOf('<');
        if (genericStart < 0 || !typeName.EndsWith('>'))
            return new TypeReference(typeName, Array.Empty<string>());

        var arguments = new List<string>();
        var argumentStart = genericStart + 1;
        var depth = 0;
        for (var index = argumentStart; index < typeName.Length - 1; index++)
        {
            switch (typeName[index])
            {
                case '<':
                case '(':
                case '[':
                    depth++;
                    break;
                case '>':
                case ')':
                case ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    arguments.Add(typeName[argumentStart..index].Trim());
                    argumentStart = index + 1;
                    break;
            }
        }
        arguments.Add(typeName[argumentStart..^1].Trim());
        return new TypeReference(
            typeName[..genericStart],
            arguments);
    }

    /// <summary>
    /// #1413 review round 3: identical contracts imply each other whatever they evaluate to (if A
    /// completes true, so does A), so identity is decided before the solver, whose definedness
    /// query may decline a partial contract. Compares every non-span property; unknown values
    /// compare by Equals, so an uncertain match is "not identical".
    /// </summary>
    internal static bool AreIdentical(object? left, object? right)
    {
        if (left is null || right is null)
            return left is null && right is null;
        var type = left.GetType();
        if (left is not string && left is System.Collections.IEnumerable leftItems
            && right is not string && right is System.Collections.IEnumerable rightItems)
        {
            var leftList = leftItems.Cast<object?>().ToList();
            var rightList = rightItems.Cast<object?>().ToList();
            return leftList.Count == rightList.Count && leftList.Zip(rightList).All(pair => AreIdentical(pair.First, pair.Second));
        }
        if (type != right.GetType())
            return false;
        if (left is string || type.IsPrimitive || type.IsEnum || left is decimal)
            return left.Equals(right);
        if (left is not AstNode)
            return left.Equals(right);
        return type.GetProperties()
            .Where(property => property.GetIndexParameters().Length == 0 && property.PropertyType != typeof(TextSpan))
            .All(property => AreIdentical(property.GetValue(left), property.GetValue(right)));
    }

    /// <summary>
    /// Checks if condition1 is structurally equal to condition2.
    /// </summary>
    private static bool AreStructurallyEqual(ExpressionNode expr1, ExpressionNode expr2)
    {
        if (expr1.GetType() != expr2.GetType())
            return false;

        return (expr1, expr2) switch
        {
            (BinaryOperationNode b1, BinaryOperationNode b2) =>
                b1.Operator == b2.Operator &&
                AreStructurallyEqual(b1.Left, b2.Left) &&
                AreStructurallyEqual(b1.Right, b2.Right),

            (ReferenceNode r1, ReferenceNode r2) =>
                r1.Name.Equals(r2.Name, StringComparison.Ordinal),

            (IntLiteralNode i1, IntLiteralNode i2) =>
                i1.Value == i2.Value,

            (FloatLiteralNode f1, FloatLiteralNode f2) =>
                Math.Abs(f1.Value - f2.Value) < 0.0001,

            (BoolLiteralNode b1, BoolLiteralNode b2) =>
                b1.Value == b2.Value,

            (StringLiteralNode s1, StringLiteralNode s2) =>
                s1.Value.Equals(s2.Value, StringComparison.Ordinal),


            _ => false
        };
    }

    /// <summary>
    /// Checks if condition1 is weaker than or equal to condition2.
    /// Without Z3, we use structural equality and simple heuristics.
    /// </summary>
    private static bool IsWeakerOrEqual(ExpressionNode condition1, ExpressionNode condition2)
    {
        // Structural equality means equal strength
        if (AreStructurallyEqual(condition1, condition2))
            return true;

        // Heuristics for common weakening patterns
        // (> x 0) weaker than (>= x 0) is FALSE - we want the opposite
        // (>= x 0) is weaker than (> x 0) because it allows more values
        if (condition1 is BinaryOperationNode b1 && condition2 is BinaryOperationNode b2)
        {
            // Check if same operands but weaker operator
            if (AreStructurallyEqual(b1.Left, b2.Left) && AreStructurallyEqual(b1.Right, b2.Right))
            {
                return IsWeakerOperator(b1.Operator, b2.Operator);
            }
        }

        // Without full SMT solving, we conservatively return false
        // (i.e., assume not weaker unless we can prove it)
        return false;
    }

    /// <summary>
    /// Checks if condition1 is stronger than or equal to condition2.
    /// </summary>
    private static bool IsStrongerOrEqual(ExpressionNode condition1, ExpressionNode condition2)
    {
        if (AreStructurallyEqual(condition1, condition2))
            return true;

        if (condition1 is BinaryOperationNode b1 && condition2 is BinaryOperationNode b2)
        {
            if (AreStructurallyEqual(b1.Left, b2.Left) && AreStructurallyEqual(b1.Right, b2.Right))
            {
                return IsStrongerOperator(b1.Operator, b2.Operator);
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if condition1 is strictly stronger than condition2.
    /// </summary>
    private static bool IsStronger(ExpressionNode condition1, ExpressionNode condition2)
    {
        if (AreStructurallyEqual(condition1, condition2))
            return false; // Equal, not stronger

        if (condition1 is BinaryOperationNode b1 && condition2 is BinaryOperationNode b2)
        {
            if (AreStructurallyEqual(b1.Left, b2.Left) && AreStructurallyEqual(b1.Right, b2.Right))
            {
                return IsStrongerOperator(b1.Operator, b2.Operator);
            }
        }

        // Without SMT, we can't determine - conservatively return false
        return false;
    }

    /// <summary>
    /// Checks if condition1 is strictly weaker than condition2.
    /// </summary>
    private static bool IsWeaker(ExpressionNode condition1, ExpressionNode condition2)
    {
        if (AreStructurallyEqual(condition1, condition2))
            return false; // Equal, not weaker

        if (condition1 is BinaryOperationNode b1 && condition2 is BinaryOperationNode b2)
        {
            if (AreStructurallyEqual(b1.Left, b2.Left) && AreStructurallyEqual(b1.Right, b2.Right))
            {
                return IsWeakerOperator(b1.Operator, b2.Operator);
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if op1 is a weaker comparison operator than op2.
    /// Weaker means it allows more values to pass.
    /// </summary>
    private static bool IsWeakerOperator(BinaryOperator op1, BinaryOperator op2)
    {
        // >= is weaker than > (allows equal values)
        // <= is weaker than < (allows equal values)
        // != is weaker than == (allows more values)
        return (op1, op2) switch
        {
            (BinaryOperator.GreaterOrEqual, BinaryOperator.GreaterThan) => true,
            (BinaryOperator.LessOrEqual, BinaryOperator.LessThan) => true,
            _ => false
        };
    }

    /// <summary>
    /// Checks if op1 is a stronger comparison operator than op2.
    /// Stronger means it allows fewer values to pass.
    /// </summary>
    private static bool IsStrongerOperator(BinaryOperator op1, BinaryOperator op2)
    {
        return (op1, op2) switch
        {
            (BinaryOperator.GreaterThan, BinaryOperator.GreaterOrEqual) => true,
            (BinaryOperator.LessThan, BinaryOperator.LessOrEqual) => true,
            _ => false
        };
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _z3Prover?.Dispose();
            _disposed = true;
        }
    }
}

/// <summary>
/// Status of contract inheritance checking for a method.
/// </summary>
public enum ContractInheritanceStatus
{
    /// <summary>
    /// No contracts involved.
    /// </summary>
    NoContracts,

    /// <summary>
    /// Contracts inherited from interface (method has no explicit contracts).
    /// </summary>
    Inherited,

    /// <summary>
    /// Contract inheritance is valid (LSP compliant).
    /// </summary>
    Valid,

    /// <summary>
    /// Contract inheritance violates LSP.
    /// </summary>
    Violation,

    /// <summary>
    /// #1413: no violation was found, but an implication check is only Assumed (it rests
    /// on a contract that can throw, or a null the solver cannot represent), so
    /// compatibility is not established. Nothing is claimed.
    /// </summary>
    Unestablished
}

/// <summary>
/// Type of contract violation.
/// </summary>
public enum ContractViolationType
{
    /// <summary>
    /// Implementer has a stronger precondition than the interface.
    /// </summary>
    StrongerPrecondition,

    /// <summary>
    /// Implementer has a weaker postcondition than the interface.
    /// </summary>
    WeakerPostcondition,

    /// <summary>
    /// Multiple inherited guarantees cannot all hold.
    /// </summary>
    IncompatibleInheritedContracts
}

/// <summary>
/// Represents a contract violation.
/// </summary>
public sealed class ContractViolation
{
    public ContractViolationType Type { get; }
    public string InterfaceName { get; }
    public string MethodName { get; }
    public string Description { get; }

    public ContractViolation(
        ContractViolationType type,
        string interfaceName,
        string methodName,
        string description)
    {
        Type = type;
        InterfaceName = interfaceName;
        MethodName = methodName;
        Description = description;
    }
}

/// <summary>
/// Information about contracts inherited from an interface.
/// </summary>
public sealed class InheritedContractInfo
{
    public IReadOnlyList<InheritedContractSource> Sources { get; }
    public string InterfaceName => Sources[0].TypeName;
    public string MethodName => Sources[0].MethodName;
    public string SourceDisplayName => string.Join(
        ", ",
        Sources.Select(source => $"{source.TypeName}.{source.MethodName}"));
    /// <summary>
    /// The effective inherited precondition (the disjunction over sources), as binding and
    /// verification see it.
    /// </summary>
    public IReadOnlyList<RequiresNode> Preconditions { get; }
    public IReadOnlyList<EnsuresNode> Postconditions { get; }

    /// <summary>
    /// #1735: the part of <see cref="Preconditions"/> that comes from parameter refinements.
    /// Code generation checks it like a refinement written on the implementation.
    /// </summary>
    public IReadOnlyList<InheritedRefinementGuard> RefinementGuards { get; }

    /// <summary>The part of <see cref="Preconditions"/> checked as explicit preconditions.</summary>
    public IReadOnlyList<RequiresNode> ExplicitPreconditions { get; }

    public InheritedContractInfo(
        IReadOnlyList<InheritedContractSource> sources,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions)
        : this(sources, preconditions, postconditions, Array.Empty<InheritedRefinementGuard>(), preconditions)
    {
    }

    public InheritedContractInfo(
        IReadOnlyList<InheritedContractSource> sources,
        IReadOnlyList<RequiresNode> preconditions,
        IReadOnlyList<EnsuresNode> postconditions,
        IReadOnlyList<InheritedRefinementGuard> refinementGuards,
        IReadOnlyList<RequiresNode> explicitPreconditions)
    {
        if (sources == null || sources.Count == 0)
            throw new ArgumentException(
                "At least one inherited contract source is required",
                nameof(sources));
        Sources = sources;
        Preconditions = preconditions;
        Postconditions = postconditions;
        RefinementGuards = refinementGuards;
        ExplicitPreconditions = explicitPreconditions;
    }
}

/// <summary>
/// An inherited parameter refinement, rebound to the implementation's parameter names.
/// </summary>
/// <param name="Condition">The refinement predicate with <c>#</c> replaced by the parameter.</param>
/// <param name="ParameterNames">The implementation parameters the condition constrains.</param>
/// <param name="Description">Names the refinement and where it is inherited from.</param>
public sealed record InheritedRefinementGuard(
    ExpressionNode Condition,
    IReadOnlyList<string> ParameterNames,
    string Description);

public sealed record InheritedContractSource(
    string TypeName,
    string MethodName,
    string MethodId);

public sealed record MethodContractKey(
    string ClassName,
    string MethodName,
    int GenericArity,
    string ParameterSignature)
{
    public static MethodContractKey Create(
        string className,
        MethodNode method) =>
        new(
            className,
            method.Name,
            method.TypeParameters.Count,
            string.Join(
                "\u001f",
                method.Parameters.Select(parameter =>
                    $"{(int)parameter.Modifier}:{parameter.TypeName}")));
}

/// <summary>
/// Result of checking method contract inheritance.
/// </summary>
public sealed class MethodInheritanceResult
{
    public string MethodId { get; }
    public string MethodName { get; }
    public ContractInheritanceStatus Status { get; }
    public IReadOnlyList<ContractViolation> Violations { get; }

    public MethodInheritanceResult(
        string methodId,
        string methodName,
        ContractInheritanceStatus status,
        IReadOnlyList<ContractViolation> violations)
    {
        MethodId = methodId;
        MethodName = methodName;
        Status = status;
        Violations = violations;
    }
}

/// <summary>
/// Result of checking class contract inheritance.
/// </summary>
public sealed class ClassInheritanceResult
{
    public string ClassId { get; }
    public string ClassName { get; }
    public IReadOnlyList<MethodInheritanceResult> Methods { get; }

    public ClassInheritanceResult(
        string classId,
        string className,
        IReadOnlyList<MethodInheritanceResult> methods)
    {
        ClassId = classId;
        ClassName = className;
        Methods = methods;
    }

    public bool HasViolations => Methods.Any(m => m.Status == ContractInheritanceStatus.Violation);
}

/// <summary>
/// Result of checking module contract inheritance.
/// </summary>
public sealed class ModuleInheritanceResult
{
    internal IReadOnlyDictionary<MethodNode, InheritedContractInfo> RuntimeContracts { get; init; } =
        new Dictionary<MethodNode, InheritedContractInfo>();
    public IReadOnlyList<ClassInheritanceResult> Classes { get; }

    /// <summary>
    /// Mapping of resolved class method signatures to inherited contracts.
    /// Used by the emitter to emit inherited contract checks.
    /// </summary>
    public IReadOnlyDictionary<MethodContractKey, InheritedContractInfo> InheritedContracts { get; }

    public ModuleInheritanceResult(
        IReadOnlyList<ClassInheritanceResult> classes,
        IReadOnlyDictionary<MethodContractKey, InheritedContractInfo> inheritedContracts)
    {
        Classes = classes;
        InheritedContracts = inheritedContracts;
    }

    public bool HasViolations => Classes.Any(c => c.HasViolations);

    /// <summary>
    /// Gets inherited contracts for a specific method, if any.
    /// </summary>
    public InheritedContractInfo? GetInheritedContracts(string className, string methodName)
    {
        var matches = InheritedContracts
            .Where(pair =>
                pair.Key.ClassName.Equals(className, StringComparison.Ordinal)
                && pair.Key.MethodName.Equals(methodName, StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public InheritedContractInfo? GetInheritedContracts(
        string className,
        MethodNode method) =>
        InheritedContracts.TryGetValue(
            MethodContractKey.Create(className, method),
            out var info)
            ? info
            : null;
}
