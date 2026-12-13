using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Calor.Compiler.Analysis;
using Calor.Compiler.Ast;
using Calor.Compiler.Binding;
using Calor.Compiler.CodeGen;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Incremental;
using Calor.Compiler.Migration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Calor.Compiler.Effects;

internal sealed class CrossModuleTypeRegistry : ISourceBindingContext
{
    private readonly Dictionary<string, List<TypeDefinitionNode>> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<AstNode, ModuleNode> _modules = new();
    private readonly List<UsingDirectiveNode> _globalUsings;
    private readonly IReadOnlyDictionary<string, string>? _sourceHashes;
    private readonly IReadOnlyDictionary<ModuleNode, string> _sourcePaths;
    private readonly Dictionary<ContractMode, IReadOnlyList<SourceProjection>> _projections = [];
    private readonly Dictionary<ContractMode, CallGraphAnalysis.SharedProjectionImage?> _sharedImages = [];
    private IReadOnlyDictionary<string, CrossModuleFunctionTarget>? _crossModuleFunctions;
    private bool _crossModuleFunctionsBuilt;
    private readonly Dictionary<ModuleNode, (Binder Binder, DiagnosticBag Diagnostics)> _declarationBinders = [];
    // #1511: the source files that declare a part of each partial class, before merging,
    // and every preserved C# payload, which may declare a part the AST cannot show.
    private readonly Dictionary<string, HashSet<string>> _partialDeclarers = new(StringComparer.Ordinal);
    private readonly List<(string File, string Code)> _interopPayloads = [];

    internal string Fingerprint { get; }
    internal bool HasTypes => _types.Count != 0;

    // Per companion: whether its current projection and previous output are provable
    // containers, and the names they declare. A function of the companion alone, so it
    // is collected once per build instead of once per file checked against it (#1836:
    // the per-file collection parsed every companion again, quadratic in project size).
    private readonly Dictionary<(string Path, ContractMode Mode, bool Shared), (bool Ok, HashSet<string> Names)>
        _companionNames = [];
    private IReadOnlyDictionary<string, string>? _companionNamesOutputs;

    // Source path -> DeclarationSurfaceHash, for sources whose text was supplied (#1836).
    private readonly Dictionary<string, string> _surfaces = new(BuildStateCache.GetPathComparer());

    private CrossModuleTypeRegistry(
        IReadOnlyList<ModuleNode> modules,
        IReadOnlyDictionary<string, string>? sourceHashes,
        IReadOnlyDictionary<ModuleNode, string>? sourcePaths = null)
    {
        _sourceHashes = sourceHashes;
        _sourcePaths = sourcePaths ?? new Dictionary<ModuleNode, string>();
        _globalUsings = modules.SelectMany(module => module.Usings)
            .Where(directive => directive.IsGlobal).ToList();
        foreach (var module in modules)
            CollectPartialDeclarers(module, module, _sourcePaths.TryGetValue(module, out var path)
                ? path : $"<module {System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(module)}>");
        foreach (var module in new PartialClassMerger().Merge(modules))
            Collect(module, module);

        var declarations = _types.Values.SelectMany(types => types)
            .Select(type => JsonSerializer.Serialize(new
            {
                Identity = Identity(type, _modules[type]),
                type.NamespaceScopeId,
                Parameters = Parameters(type).Select(parameter => parameter.Name),
                Bases = type is ClassDefinitionNode cls
                    ? new[] { cls.BaseClass }.Concat(cls.ImplementedInterfaces)
                    : ((InterfaceDefinitionNode)type).BaseInterfaces,
                Methods = type is ClassDefinitionNode owner
                    ? CallGraphAnalysis.EnumerateMethods(owner).Select(method =>
                        MethodContract(method.Name, method.Parameters, method.TypeParameters, method.Effects))
                    : ((InterfaceDefinitionNode)type).Methods.Select(method =>
                        MethodContract(method.Name, method.Parameters, method.TypeParameters, method.Effects)),
                Usings = _modules[type].Usings.Concat(_globalUsings).Select(directive => new
                {
                    directive.Namespace,
                    directive.Alias,
                    directive.IsStatic,
                    directive.IsGlobal,
                    directive.NamespaceScopeId
                }),
                Scopes = _modules[type].NamespaceScopes.Select(scope => new
                {
                    scope.Id,
                    scope.FullName,
                    scope.ParentScopeId
                })
            }))
            .OrderBy(declaration => declaration, StringComparer.Ordinal);
        Fingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join("\n", declarations)
                + "\n" + string.Join("\n", sourceHashes?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => pair.Key + "=" + pair.Value) ?? []))));
    }

    internal static CrossModuleTypeRegistry Build(
        IReadOnlyList<ModuleNode> modules,
        IReadOnlyDictionary<string, string>? sourceHashes = null) => new(modules, sourceHashes);

    internal static CrossModuleTypeRegistry Build(
        IReadOnlyList<(ModuleNode Module, string Path)> sources,
        IReadOnlyDictionary<string, string> sourceHashes,
        IReadOnlyList<string>? texts = null)
    {
        var registry = new CrossModuleTypeRegistry(
            sources.Select(source => source.Module).ToArray(), sourceHashes,
            sources.ToDictionary(source => source.Module, source => Path.GetFullPath(source.Path)));
        if (texts is not null)
        {
            // A function wrapper (`GlobalModule`, or `N.NModule`) that two modules emit
            // into is one partial class: a private function in it is visible to both.
            var wrappers = sources.Select(source => FunctionWrappers(source.Module)).ToArray();
            for (var index = 0; index < sources.Count; index++)
            {
                var own = wrappers[index];
                var shared = own is null || own.Count > 0 && wrappers.Where((_, other) => other != index)
                    .Any(others => others is null || others.Overlaps(own));
                registry._surfaces[Path.GetFullPath(sources[index].Path)] =
                    DeclarationSurfaceHash(sources[index].Module, texts[index], shared);
            }
        }
        return registry;
    }

    /// <summary>The <see cref="DeclarationSurfaceHash"/> of a source, or null when not computed.</summary>
    internal string? DeclarationSurface(string path) =>
        _surfaces.GetValueOrDefault(Path.GetFullPath(path));

    /// <summary>
    /// Every source parsed, every module native: the precondition shared by both reuse proofs.
    /// </summary>
    internal bool AllSourcesNative => _sourceHashes is not null
        && _sourceHashes.Count == _sourcePaths.Count
        && _sourcePaths.Keys.All(HasOnlyNativeNodes);

    // The emitted classes a module's top-level functions land in; null when one cannot be named.
    private static HashSet<string>? FunctionWrappers(ModuleNode module)
    {
        var wrappers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in module.Functions)
        {
            if (CrossModuleFunctionTarget.Create(module, function) is not { } target)
                return null;
            wrappers.Add(target.QualifiedClassName);
        }
        return wrappers;
    }

    /// <summary>
    /// The declaration-surface tier (#1836, step 2). Hash of the source text with the
    /// statement bodies of some callables cut out. Everything else stays in: module and
    /// namespace headers, usings, type headers and base lists, attributes, signatures with
    /// default values, parameter refinements, pre- and postconditions, declared effect
    /// rows, fields, constants and initializers, and the bodies of every callable not
    /// listed below. A body is cut only when no other file's compile can observe it:
    /// <list type="bullet">
    /// <item>The callable declares its own effect row. Callers in other files read that
    /// row, never one inferred from the body.</item>
    /// <item>It is private, so no other file can call it. A private body's inferred row
    /// is read only by the same file, which is recompiled because it was edited.</item>
    /// </list>
    /// Nothing is cut from a partial class, or from top-level functions whose wrapper class
    /// another module also emits into (<paramref name="sharesFunctionWrapper"/>): other files
    /// declare members of the same type, and per-type analyses (field initialization, private
    /// access) may read every part.
    /// A body holding preserved C# or a preprocessor node is never cut, so a change of
    /// provenance in either direction changes the surface.
    /// Internal or other callables without a declared row keep their bodies: their row is
    /// inferred from the body and is visible to other files. Static constructors keep
    /// theirs: reading a static member from another file runs them. Contract headers
    /// precede the first body statement, so a cut never removes one; a cut is the range
    /// from the first body statement to the end of the last, so a body that gains or loses
    /// statements or swallows a following declaration changes the remaining text.
    /// </summary>
    internal static string DeclarationSurfaceHash(ModuleNode module, string text, bool sharesFunctionWrapper)
    {
        var cuts = new List<(int Start, int End)>();
        foreach (var function in module.Functions)
            Cut(function.Body, !sharesFunctionWrapper
                && (function.Effects != null || function.Visibility == Visibility.Private));
        foreach (var child in RecursiveAstWalker.GetAllChildren(module))
            if (child is not FunctionNode)
                Walk(child, ownerPartial: false);
        cuts.Sort((left, right) => left.Start.CompareTo(right.Start));
        var surface = new StringBuilder(text.Length);
        var position = 0;
        foreach (var (start, end) in cuts)
        {
            if (start < position)
                continue;
            surface.Append(text, position, start - position).Append('\u0001');
            position = end;
        }
        surface.Append(text, position, text.Length - position);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(surface.ToString())));

        void Walk(AstNode node, bool ownerPartial)
        {
            switch (node)
            {
                case ClassDefinitionNode cls:
                    ownerPartial = cls.IsPartial;
                    break;
                case FunctionNode function:
                    Cut(function.Body, !ownerPartial
                        && (function.Effects != null || function.Visibility == Visibility.Private));
                    return;
                case MethodNode method:
                    Cut(method.Body, !ownerPartial
                        && (method.Effects != null || method.Visibility == Visibility.Private));
                    return;
                case ConstructorNode constructor:
                    Cut(constructor.Body, !ownerPartial && !constructor.IsStatic
                        && (constructor.Effects != null || constructor.Visibility == Visibility.Private));
                    return;
                case OperatorOverloadNode op:
                    Cut(op.Body, !ownerPartial && op.Effects != null);
                    return;
                case PropertyNode property:
                    foreach (var accessor in new[] { property.Getter, property.Setter, property.Initer })
                        if (accessor is not null)
                            Cut(accessor.Body, !ownerPartial && (accessor.Effects != null || property.Row != null
                                || property.Visibility == Visibility.Private
                                    && accessor.Visibility is null or Visibility.Private));
                    return;
                case StatementNode:
                    return;
            }
            foreach (var child in RecursiveAstWalker.GetAllChildren(node))
                Walk(child, ownerPartial);
        }

        void Cut(IReadOnlyList<StatementNode> body, bool unobservable)
        {
            // Preserved C# and preprocessor branches stay in the surface: the tier needs
            // every module native in the prior snapshot too, and the surface is the
            // only record of that snapshot.
            if (!unobservable || body.Count == 0 || !body.All(HasOnlyNativeNodes))
                return;
            int start = body[0].Span.Start, end = body[^1].Span.End;
            if (start <= 0 || end > text.Length || end <= start)
                return;
            cuts.Add((start, end));
        }
    }

    public IReadOnlyList<SourceProjection> CompanionSources(string? sourcePath, ContractMode mode)
    {
        if (!Contains(sourcePath))
            return [];
        return Projections(mode).Where(source =>
            !BuildStateCache.GetPathComparer().Equals(source.Path, Path.GetFullPath(sourcePath!))).ToArray();
    }

    public CallGraphAnalysis.SharedProjectionImage? SharedImage(string? sourcePath, ContractMode mode)
    {
        if (!Contains(sourcePath))
            return null;
        var projections = Projections(mode);
        lock (_sharedImages)
        {
            if (!_sharedImages.TryGetValue(mode, out var image))
                _sharedImages[mode] = image = CallGraphAnalysis.SharedProjectionImage.Create(
                    projections, mode, CrossModuleFunctions());
            return image;
        }
    }

    public CallGraphAnalysis.OperatorBindingsMemo OperatorBindingsMemo { get; } = new();

    private bool Contains(string? sourcePath) => sourcePath is not null
        && _sourcePaths.Values.Contains(Path.GetFullPath(sourcePath), BuildStateCache.GetPathComparer());

    // Qualify cross-module calls exactly as the driver's emission does. An
    // unqualified call into another module is CS0103 in its companion, and
    // any companion error voids every Roslyn proof in the file being bound.
    private IReadOnlyDictionary<string, CrossModuleFunctionTarget>? CrossModuleFunctions()
    {
        lock (_projections)
        {
            if (!_crossModuleFunctionsBuilt)
            {
                _crossModuleFunctions = _sourcePaths.Count > 1
                    ? CompilationDriver.BuildCrossModuleFunctionMap(_sourcePaths.Keys.ToList())
                    : null;
                _crossModuleFunctionsBuilt = true;
            }
            return _crossModuleFunctions;
        }
    }

    // Every module's plain projection for one contract mode, emitted once per registry.
    private IReadOnlyList<SourceProjection> Projections(ContractMode mode)
    {
        var crossModuleFunctions = CrossModuleFunctions();
        lock (_projections)
        {
            if (_projections.TryGetValue(mode, out var projections))
                return projections;
            // Each module's projection is a function of that module alone (the marker is
            // random either way), so the modules are emitted concurrently (#1738) and
            // kept in registry order. The first module in that order that fails fails
            // the whole set, with the error it raised, as the sequential loop did.
            var sources = _sourcePaths.ToArray();
            var results = CallGraphAnalysis.ForEachModule(sources, source =>
            {
                var (module, path) = source;
                var callables = new List<AstNode>();
                var marker = "calor-source-callable-" + Guid.NewGuid().ToString("N") + ":";
                var diagnostics = new DiagnosticBag();
                var emitter = new CSharpEmitter(mode, null, null, diagnostics: diagnostics)
                {
                    CrossModuleFunctionModules = crossModuleFunctions,
                    AnnotateSource = (_, text) => text,
                    CallableOrigin = declaration =>
                    {
                        var index = callables.Count;
                        callables.Add(declaration);
                        return $"/*{marker}{index}*/";
                    }
                };
                var text = emitter.Emit(module);
                if (diagnostics.HasErrors)
                    throw new InvalidOperationException(
                        $"Cannot project source '{path}': "
                        + string.Join("; ", diagnostics.Errors.Select(error => error.Message)));
                return new SourceProjection(module, path, text, marker, callables);
            });
            var emitted = new List<SourceProjection>(results.Length);
            foreach (var result in results)
                emitted.Add(result.Value);
            _projections[mode] = projections = emitted;
            return projections;
        }
    }

    public SourceCallable? FindCallable(AstNode declaration)
    {
        if (declaration is not MethodNode method)
            return null;
        var owner = _sourcePaths.Keys.SelectMany(CallGraphAnalysis.EnumerateClasses)
            .FirstOrDefault(candidate => CallGraphAnalysis.EnumerateMethods(candidate)
                .Any(member => ReferenceEquals(member, method)));
        if (owner is null)
            return null;
        var module = _sourcePaths.Keys.First(candidate =>
            CallGraphAnalysis.EnumerateClasses(candidate).Contains(owner));
        if (!_declarationBinders.TryGetValue(module, out var binding))
        {
            var diagnostics = new DiagnosticBag();
            var binder = new Binder(diagnostics, _sourcePaths[module])
            {
                ResolveSourceCallConversions = false
            };
            binder.Bind(module, null, declarationsOnly: true);
            _declarationBinders[module] = binding = (binder, diagnostics);
        }
        return binding.Diagnostics.HasErrors ? null
            : new(method, owner, binding.Binder.FunctionSymbols[method], binding.Binder.ClassSymbols[owner]);
    }

    internal bool CanReuseIndependentOutput(string sourcePath, string output,
        IReadOnlyDictionary<string, string> previousOutputs, ContractMode mode,
        IReadOnlySet<string>? previousNativeGlobalModules = null)
    {
        if (_sourceHashes is null || _sourceHashes.Count != _sourcePaths.Count
            || _sourcePaths.Count != previousOutputs.Count
            || _sourcePaths.Keys.Any(module => !HasOnlyNativeNodes(module))
            || !_sourcePaths.Values.Contains(Path.GetFullPath(sourcePath), BuildStateCache.GetPathComparer())
            || !_sourcePaths.Values.All(previousOutputs.ContainsKey))
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in CompanionSources(sourcePath, mode))
        {
            var shared = previousNativeGlobalModules?.Contains(source.Path) == true
                && IsNativeGlobalModule(source.Module);
            (bool Ok, HashSet<string> Names) companion;
            lock (_companionNames)
            {
                if (!ReferenceEquals(_companionNamesOutputs, previousOutputs))
                {
                    _companionNames.Clear();
                    _companionNamesOutputs = previousOutputs;
                }
                if (!_companionNames.TryGetValue((source.Path, mode, shared), out companion))
                {
                    var collected = new HashSet<string>(StringComparer.Ordinal);
                    companion = (CollectContainerNames(source.Source, collected, shared)
                        && CollectContainerNames(previousOutputs[source.Path], collected, shared), collected);
                    _companionNames[(source.Path, mode, shared)] = companion;
                }
            }
            if (!companion.Ok)
                return false;
            names.UnionWith(companion.Names);
        }
        var ownSharedModule = previousNativeGlobalModules?.Contains(sourcePath) == true
            && IsNativeGlobalModule(_sourcePaths.Single(source =>
                BuildStateCache.GetPathComparer().Equals(source.Value, Path.GetFullPath(sourcePath))).Key);
        var root = CSharpSyntaxTree.ParseText(output).GetRoot();
        // Inactive branches are disabled trivia, not syntax names.
        if (root.ContainsDiagnostics || HasUnprovenTrivia(root))
            return false;
        // Only a proven native function wrapper may share its owner. Its member
        // names and explicit GlobalModule references still participate in lookup.
        return !root.DescendantNodes().OfType<SimpleNameSyntax>()
                   .Any(name => names.Contains(name.Identifier.ValueText))
            && !root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
                   .Any(type => names.Contains(type.Identifier.ValueText)
                       && !(ownSharedModule && IsSharedContainer(type)))
            && !root.DescendantNodes().OfType<DelegateDeclarationSyntax>()
                   .Any(type => names.Contains(type.Identifier.ValueText));

        static bool HasUnprovenTrivia(SyntaxNode root) =>
            root.DescendantTrivia(descendIntoTrivia: true).Any(trivia =>
                trivia.IsKind(SyntaxKind.DisabledTextTrivia)
                || trivia.IsDirective && trivia.GetStructure() is not
                    (NullableDirectiveTriviaSyntax or LineDirectiveTriviaSyntax));

        static bool IsSharedContainer(BaseTypeDeclarationSyntax type) =>
            type is ClassDeclarationSyntax { Parent: CompilationUnitSyntax } cls
            && cls.Identifier.ValueText == "GlobalModule"
            && cls.Modifiers.Any(SyntaxKind.StaticKeyword)
            && cls.Modifiers.Any(SyntaxKind.PartialKeyword)
            && cls.TypeParameterList is null && cls.BaseList is null
            && cls.AttributeLists.Count == 0;

        // The wrapper the emitter writes for a namespaced module's top-level
        // functions: `namespace N.M { public static partial class MModule { ... } }`
        // (#1732). A companion declaring it is accepted like a non-partial static
        // class: its own name, its namespace's names and every member name go into
        // `names`, and its members must pass the same per-member rules.
        //
        // Why `partial` does not break the proof. A partial type gains members only
        // from other declarations of the SAME type: same namespace, same name.
        // - Other Calor outputs. If the output being reused declares or mentions
        //   that type, its simple name is in `names` (collected from the old AND new
        //   text of every companion), so the BaseTypeDeclaration and SimpleName
        //   checks below reject it. Only the shared GlobalModule may be exempt, and
        //   only with native provenance in both snapshots; a namespaced wrapper never
        //   is. So no reused output can share a partial wrapper with an edited
        //   module, and the test is by simple name, coarser than namespace + name.
        // - Hand-written C# partials in an MSBuild project. They cannot change Calor
        //   emission or Calor diagnostics: the per-file compile reads only Calor
        //   sources, the companion projections built here, options and referenced
        //   assemblies (all fingerprinted); CompileCalor passes project .cs files
        //   only to generated-output validation. That validation, and csc, run over
        //   every output, cached or fresh, plus the project sources on every build,
        //   so a conflict with a hand-written partial still fails the build that
        //   introduces it. This premise is not new: a single-file build has never
        //   keyed its cache on hand-written C#.
        // A user-declared `partial` module (any other class name) keeps the
        // conservative rejection, as do generic, based or attributed wrappers.
        static bool IsNamespacedModuleWrapper(ClassDeclarationSyntax type) =>
            type.Parent is BaseNamespaceDeclarationSyntax ns
            && type.Modifiers.Any(SyntaxKind.PartialKeyword)
            && type.Identifier.ValueText == RightmostName(ns.Name) + "Module";

        static string RightmostName(NameSyntax name) => name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            _ => ""
        };

        static bool CollectContainerNames(string source, HashSet<string> names, bool shared)
        {
            var root = CSharpSyntaxTree.ParseText(source,
                new CSharpParseOptions(LanguageVersion.Preview)).GetCompilationUnitRoot();
            if (root.ContainsDiagnostics || root.AttributeLists.Count != 0
                || root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                    .Any(directive => directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                || HasUnprovenTrivia(root))
                return false;
            return root.Members.All(Collect);

            bool Collect(MemberDeclarationSyntax member)
            {
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        foreach (var name in ns.Name.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
                            names.Add(name.Identifier.ValueText);
                        return ns.Members.All(Collect);
                    case ClassDeclarationSyntax type when type.Modifiers.Any(SyntaxKind.StaticKeyword)
                        && (!type.Modifiers.Any(SyntaxKind.PartialKeyword)
                            || shared && IsSharedContainer(type)
                            || IsNamespacedModuleWrapper(type))
                        && type.TypeParameterList is null && type.BaseList is null
                        && type.AttributeLists.Count == 0:
                        names.Add(type.Identifier.ValueText);
                        return type.Members.All(Collect);
                    case MethodDeclarationSyntax method when method.Modifiers.Any(SyntaxKind.StaticKeyword)
                        && method.AttributeLists.Count == 0
                        && !method.ParameterList.Parameters.Any(parameter =>
                            parameter.Modifiers.Any(SyntaxKind.ThisKeyword)):
                        names.Add(method.Identifier.ValueText);
                        return true;
                    default:
                        // Instance/partial types, initialization, constants,
                        // operators and implicit extension lookup retain the
                        // complete source fingerprint's conservative invalidation.
                        return false;
                }
            }
        }
    }

    internal static bool IsNativeGlobalModule(ModuleNode? module) =>
        module is { Functions.Count: > 0 }
        && module.Classes.Count == 0 && module.Interfaces.Count == 0
        && module.Enums.Count == 0 && module.EnumExtensions.Count == 0
        && module.Delegates.Count == 0 && module.RefinementTypes.Count == 0
        && module.IndexedTypes.Count == 0
        && module.Functions.All(function =>
            CrossModuleFunctionTarget.Create(module, function) is { NamespaceIdentity.Length: 0 })
        && HasOnlyNativeNodes(module);

    internal static bool HasOnlyNativeNodes(AstNode node) =>
        node is not (CSharpInteropBlockNode or RawCSharpNode or RawCSharpExpressionNode
            or CompilerDirectiveNode or PreprocessorDirectiveNode
            or TypePreprocessorBlockNode or MemberPreprocessorBlockNode)
        && RecursiveAstWalker.GetAllChildren(node).All(HasOnlyNativeNodes);

    internal bool MatchesSourceHash(string path, string hash) =>
        _sourceHashes == null
        || (_sourceHashes.TryGetValue(Path.GetFullPath(path), out var expected) && expected == hash);

    internal void EnsureSourceSnapshot(string path, byte[] bytes)
    {
        if (!MatchesSourceHash(path, BuildStateCache.ComputeContentHash(bytes)))
            throw new IOException(
                $"Source '{path}' changed after cross-module declaration collection. Retry compilation.");
    }

    internal void EnsureSourceSnapshots()
    {
        if (_sourceHashes is null)
            return;
        foreach (var path in _sourceHashes.Keys)
            EnsureSourceSnapshot(path, File.ReadAllBytes(path));
    }

    private static object MethodContract(
        string name,
        IReadOnlyList<ParameterNode> parameters,
        IReadOnlyList<TypeParameterNode> typeParameters,
        EffectsNode? effects) => new
        {
            Name = name,
            Parameters = parameters.Select(parameter => new { parameter.TypeName, parameter.Modifier }),
            TypeParameters = typeParameters.Select(parameter => parameter.Name),
            Effects = effects?.Effects.OrderBy(effect => effect.Key, StringComparer.Ordinal),
            Variables = effects?.EffectVariables,
            Ordinals = effects?.EffectVariableOrdinals
        };

    private void Collect(AstNode node, ModuleNode module)
    {
        if (node is ClassDefinitionNode or InterfaceDefinitionNode)
        {
            var type = (TypeDefinitionNode)node;
            _modules[type] = module;
            var identity = Identity(type, module);
            if (!_types.TryGetValue(identity, out var declarations))
                _types[identity] = declarations = [];
            declarations.Add(type);
        }
        foreach (var child in RecursiveAstWalker.GetAllChildren(node))
        {
            if (child is ClassDefinitionNode or InterfaceDefinitionNode
                or TypePreprocessorBlockNode or MemberPreprocessorBlockNode)
                Collect(child, module);
        }
    }

    private void CollectPartialDeclarers(AstNode node, ModuleNode module, string file)
    {
        if (node is ClassDefinitionNode { IsPartial: true } part)
        {
            var identity = Identity(part, module);
            if (!_partialDeclarers.TryGetValue(identity, out var files))
                _partialDeclarers[identity] = files = new HashSet<string>(BuildStateCache.GetPathComparer());
            files.Add(file);
        }
        if (node is CSharpInteropBlockNode interop)
            _interopPayloads.Add((file, interop.CSharpCode));
        foreach (var child in RecursiveAstWalker.GetAllChildren(node))
        {
            if (child is ModuleNode or ClassDefinitionNode or InterfaceDefinitionNode
                or TypePreprocessorBlockNode or MemberPreprocessorBlockNode or CSharpInteropBlockNode)
                CollectPartialDeclarers(child, module, file);
        }
    }

    /// <summary>
    /// #1511: a partial class is closed when its only declaring file in this pass is
    /// <paramref name="sourcePath"/> and no other file's preserved C# may declare a part of
    /// it. A part in hand-written C# outside the pass is not visible here, which matches
    /// what a single-module compile already assumes.
    /// </summary>
    public bool PartialTypeIsClosed(ClassDefinitionNode type, ModuleNode module, string? sourcePath)
    {
        if (!Contains(sourcePath)
            || !_partialDeclarers.TryGetValue(Identity(type, module), out var files)
            || !files.SetEquals([Path.GetFullPath(sourcePath!)]))
            return false;
        var comparer = BuildStateCache.GetPathComparer();
        var file = Path.GetFullPath(sourcePath!);
        var declaresPart = new System.Text.RegularExpressions.Regex(
            @"\bpartial\b[^;{}]*\b(class|struct|record|interface)\s+@?"
            + System.Text.RegularExpressions.Regex.Escape(type.Name) + @"\b");
        return !_interopPayloads.Any(payload =>
            !comparer.Equals(payload.File, file) && declaresPart.IsMatch(payload.Code));
    }

    internal static IReadOnlyList<TypeParameterNode> Parameters(TypeDefinitionNode type) => type switch
    {
        ClassDefinitionNode cls => cls.TypeParameters,
        InterfaceDefinitionNode iface => iface.TypeParameters,
        _ => throw new ArgumentException("Expected a class or interface", nameof(type))
    };

    internal string Identity(TypeDefinitionNode type, ModuleNode module)
    {
        module = _modules.GetValueOrDefault(type) ?? module;
        if (!string.IsNullOrEmpty(type.FullyQualifiedSymbolIdentity))
            return TypeIdentity.ToLookupName(type.FullyQualifiedSymbolIdentity).Replace('+', '.');
        var ns = type.NamespaceIdentity ?? (module.Name == "_global" ? "" : module.Name);
        return (ns.Length == 0 ? "" : ns + ".")
            + TypeIdentity.ToLookupName(type.Name, Parameters(type).Count);
    }

    internal ClassDefinitionNode CanonicalClass(ClassDefinitionNode cls, ModuleNode module) =>
        Unique(Identity(cls, module)) as ClassDefinitionNode ?? cls;

    internal sealed record ConstructedType(
        TypeDefinitionNode Declaration,
        IReadOnlyDictionary<string, string> Substitutions);

    internal ConstructedType Open(ClassDefinitionNode cls, ModuleNode module) => new(
        CanonicalClass(cls, module),
        cls.TypeParameters.Select((parameter, index) => (parameter.Name, Value: $"!class{index}"))
            .ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal));

    internal ConstructedType? Resolve(
        ConstructedType owner, string reference, ModuleNode module)
    {
        var bound = TypeIdentity.Substitute(reference, owner.Substitutions);
        var declaration = Resolve(owner.Declaration, bound, module, out var expanded, out _);
        bound = expanded;
        if (declaration == null)
            return null;

        IReadOnlyList<string> arguments = [];
        if (TypeIdentity.TrySplitGeneric(bound, out var genericName, out var parsedArguments))
        {
            // Nested constructed types need bindings for every containing type.
            if (genericName.Contains('<'))
                return null;
            arguments = parsedArguments;
        }
        else if (bound.Contains('<'))
        {
            return null;
        }

        var parameters = Parameters(declaration);
        if (parameters.Count != arguments.Count)
            return null;
        return new ConstructedType(declaration,
            parameters.Select((parameter, index) => (parameter.Name,
                    Value: BindParameterType(arguments[index], [], owner, module)))
                .ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal));
    }

    internal string BindParameterType(
        string typeName,
        IReadOnlyList<TypeParameterNode> methodParameters,
        ConstructedType owner,
        ModuleNode module)
    {
        var type = TypeIdentity.Substitute(
            TypeIdentity.CanonicalizeSignature(typeName,
                methodParameters.Select(parameter => parameter.Name).ToArray()),
            owner.Substitutions);
        return Qualify(type);

        string Qualify(string value)
        {
            if (value.StartsWith('!') || TypeIdentity.IsBuiltinCanonicalName(value))
                return value;
            if (value.StartsWith('[') && value.EndsWith(']'))
                return Qualify(value[1..^1]) + "[]";
            if (value.EndsWith('?'))
                return Qualify(value[..^1]) + "?";
            if (value.EndsWith('*'))
                return Qualify(value[..^1]) + "*";
            if (value.EndsWith(']') && value.LastIndexOf('[') is var bracket && bracket > 0
                && value[(bracket + 1)..^1].All(character => character == ','))
                return Qualify(value[..bracket]) + value[bracket..];
            if (TypeIdentity.TrySplitGeneric(value, out var name, out var arguments))
            {
                var target = Resolve(owner.Declaration, value, module);
                var qualified = target == null ? name : Identity(target, module);
                var arity = qualified.LastIndexOf('`');
                if (arity >= 0)
                    qualified = qualified[..arity];
                return qualified + "<" + string.Join(",", arguments.Select(Qualify)) + ">";
            }
            var declaration = Resolve(owner.Declaration, value, module);
            return declaration == null ? value : Identity(declaration, module);
        }
    }

    private TypeDefinitionNode? Unique(string identity) => Unique(identity, out _);

    private TypeDefinitionNode? Unique(string identity, out bool ambiguous)
    {
        _types.TryGetValue(identity, out var matches);
        ambiguous = matches is { Count: > 1 };
        return matches is { Count: 1 } ? matches[0] : null;
    }

    internal bool HasKnownInterfaceReference(
        ConstructedType owner, string reference, ModuleNode module)
    {
        var declaration = Resolve(owner.Declaration,
            TypeIdentity.Substitute(reference, owner.Substitutions),
            module, out _, out var ambiguous);
        return declaration is InterfaceDefinitionNode || ambiguous;
    }

    internal TypeDefinitionNode? Resolve(TypeDefinitionNode owner, string reference, ModuleNode fallbackModule)
        => Resolve(owner, reference, fallbackModule, out _, out _);

    private TypeDefinitionNode? Resolve(
        TypeDefinitionNode owner,
        string reference,
        ModuleNode fallbackModule,
        out string expandedReference,
        out bool ambiguous)
    {
        expandedReference = reference;
        ambiguous = false;
        var module = _modules.GetValueOrDefault(owner) ?? fallbackModule;
        var lookup = TypeIdentity.ToLookupName(reference).Replace('+', '.');
        if (reference.StartsWith("global::", StringComparison.Ordinal))
            return Unique(lookup, out ambiguous);

        var ns = owner.NamespaceIdentity ?? (module.Name == "_global" ? "" : module.Name);
        var identity = Identity(owner, module);
        var nestedSeparator = identity.LastIndexOf('.');
        for (var prefix = nestedSeparator < 0 ? "" : identity[..nestedSeparator];
             prefix.Length > ns.Length;
             prefix = prefix.Contains('.') ? prefix[..prefix.LastIndexOf('.')] : "")
        {
            var nested = prefix + "." + lookup;
            if (_types.ContainsKey(nested))
                return Unique(nested, out ambiguous);
        }

        var scopes = module.NamespaceScopes.ToDictionary(scope => scope.Id, StringComparer.Ordinal);
        var scopeId = owner.NamespaceScopeId;
        if (scopeId == null)
        {
            for (var prefix = ns; prefix.Length > 0;
                 prefix = prefix.Contains('.') ? prefix[..prefix.LastIndexOf('.')] : "")
            {
                var qualified = prefix + "." + lookup;
                if (_types.ContainsKey(qualified))
                    return Unique(qualified, out ambiguous);
            }
        }
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var directives = module.Usings.Where(directive =>
                !directive.IsGlobal && directive.NamespaceScopeId == scopeId).ToList();
            if (scopeId == null)
                directives.AddRange(_globalUsings);
            var firstSeparator = lookup.IndexOf('.');
            var first = firstSeparator < 0 ? lookup : lookup[..firstSeparator];
            var aliases = directives.Where(directive => directive.Alias == first).ToArray();
            if (aliases.Length > 0)
            {
                var targets = aliases.Select(directive =>
                    directive.Namespace + reference[first.Length..])
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (targets.Length != 1)
                {
                    ambiguous = true;
                    return null;
                }
                expandedReference = targets[0];
                return Unique(TypeIdentity.ToLookupName(expandedReference).Replace('+', '.'), out ambiguous);
            }

            var qualified = ns.Length == 0 ? lookup : ns + "." + lookup;
            if (_types.ContainsKey(qualified))
                return Unique(qualified, out ambiguous);

            var imports = directives.Where(directive => directive.Alias == null)
                .Select(directive => TypeIdentity.ToLookupName(directive.Namespace) + "." + lookup)
                .Where(_types.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
            if (imports.Length > 0)
            {
                if (imports.Length == 1)
                    return Unique(imports[0], out ambiguous);
                ambiguous = true;
                return null;
            }

            if (scopeId != null && visited.Add(scopeId) && scopes.TryGetValue(scopeId, out var scope))
            {
                scopeId = scope.ParentScopeId;
                var parentNamespace = scopeId != null && scopes.TryGetValue(scopeId, out var parent)
                    ? parent.FullName : "";
                for (var prefix = ns.Contains('.') ? ns[..ns.LastIndexOf('.')] : "";
                     prefix.Length > parentNamespace.Length;
                     prefix = prefix.Contains('.') ? prefix[..prefix.LastIndexOf('.')] : "")
                {
                    qualified = prefix + "." + lookup;
                    if (_types.ContainsKey(qualified))
                        return Unique(qualified, out ambiguous);
                }
                ns = parentNamespace;
                continue;
            }

            for (var prefix = ns.Contains('.') ? ns[..ns.LastIndexOf('.')] : "";
                 prefix.Length > 0;
                 prefix = prefix.Contains('.') ? prefix[..prefix.LastIndexOf('.')] : "")
            {
                qualified = prefix + "." + lookup;
                if (_types.ContainsKey(qualified))
                    return Unique(qualified, out ambiguous);
            }
            return Unique(lookup, out ambiguous);
        }
    }
}
